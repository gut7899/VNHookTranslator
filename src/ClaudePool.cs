using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace VNHook
{
    /// <summary>
    /// One long-running "claude -p --input-format stream-json" process. Starting the CLI costs
    /// 1-2 seconds, so keeping a few of these warm makes each line come back in about one API round trip.
    /// </summary>
    sealed class ClaudeWorker : IDisposable
    {
        static readonly Encoding Utf8NoBom = new UTF8Encoding(false);

        readonly Process p;
        readonly BlockingCollection<string> lines = new BlockingCollection<string>();
        readonly StringBuilder stderr = new StringBuilder();
        public readonly string Signature;
        public int Turns;
        bool broken;

        public ClaudeWorker(string exe, List<string> args, string cwd, string signature)
        {
            Signature = signature;
            p = new Process { StartInfo = ClaudeCli.MakeStartInfo(exe, args, cwd) };
            p.Start();
            ChildProcessJob.Add(p);
            new Thread(() =>
            {
                try { string l; while ((l = p.StandardOutput.ReadLine()) != null) lines.Add(l); }
                catch { }
                finally { lines.CompleteAdding(); }
            }) { IsBackground = true, Name = "claude stdout" }.Start();
            new Thread(() =>
            {
                try { string l; while ((l = p.StandardError.ReadLine()) != null) lock (stderr) if (stderr.Length < 8000) stderr.AppendLine(l); }
                catch { }
            }) { IsBackground = true, Name = "claude stderr" }.Start();
        }

        public string Stderr { get { lock (stderr) return stderr.ToString(); } }

        public bool Alive
        {
            get { try { return !broken && !p.HasExited; } catch { return false; } }
        }

        public ClaudeResult Ask(string prompt, int timeoutMs)
        {
            var sw = Stopwatch.StartNew();
            Turns++;
            string msg = "{\"type\":\"user\",\"message\":{\"role\":\"user\",\"content\":" + Json.Serialize(prompt, false) + "}}\n";
            try
            {
                var b = Utf8NoBom.GetBytes(msg);
                p.StandardInput.BaseStream.Write(b, 0, b.Length);
                p.StandardInput.BaseStream.Flush();
            }
            catch (Exception ex)
            {
                broken = true;
                return new ClaudeResult { Error = "Claude CLI stopped: " + (ClaudeCli.FirstLine(Stderr) ?? ex.Message), Seconds = sw.Elapsed.TotalSeconds };
            }

            var got = new StringBuilder();
            while (true)
            {
                int left = timeoutMs - (int)sw.ElapsedMilliseconds;
                string line;
                if (left <= 0 || !lines.TryTake(out line, left))
                {
                    broken = true;
                    string why = lines.IsCompleted
                        ? "Claude CLI stopped: " + (ClaudeCli.FirstLine(Stderr) ?? "no answer")
                        : "Timed out after " + (timeoutMs / 1000) + " s";
                    return new ClaudeResult { Error = why, Seconds = sw.Elapsed.TotalSeconds };
                }
                got.AppendLine(line);
                if (IsResult(line)) break;
            }
            var res = ClaudeCli.ParseStream(got.ToString());
            res.Seconds = sw.Elapsed.TotalSeconds;
            return res;
        }

        static bool IsResult(string line)
        {
            if (line.IndexOf("\"result\"", StringComparison.Ordinal) < 0) return false;
            try { return Json.ParseObject(line).Str("type") == "result"; }
            catch { return false; }
        }

        public void Dispose()
        {
            broken = true;
            try { p.StandardInput.Close(); } catch { }
            try { if (!p.WaitForExit(1500)) p.Kill(); } catch { }
            try { p.Dispose(); } catch { }
        }
    }

    /// <summary>Hands out warm Claude workers; recycles each one after a number of lines so its conversation stays short.</summary>
    static class ClaudePool
    {
        const int MaxTurnsPerWorker = 20;
        static readonly object gate = new object();
        static readonly List<ClaudeWorker> idle = new List<ClaudeWorker>();

        static string Signature(string exe, string model, string effort, string sysFile) =>
            exe + "|" + model + "|" + effort + "|" + sysFile + "|" + ClaudeCli.UnsupportedKey;

        static ClaudeWorker Spawn(string exe, string model, string effort, string sysFile, string cwd)
        {
            var args = ClaudeCli.BuildArgs(model, effort, sysFile, streamInput: true);
            return new ClaudeWorker(exe, args, cwd, Signature(exe, model, effort, sysFile));
        }

        static ClaudeWorker Take(string sig)
        {
            var stale = new List<ClaudeWorker>();
            ClaudeWorker found = null;
            lock (gate)
            {
                // Workers for another prompt (the Learning page's word meanings next to the translations) stay warm,
                // as long as there aren't too many idle ones; Prewarm clears them out when the settings change.
                int others = 0;
                for (int i = idle.Count - 1; i >= 0; i--)
                {
                    var w = idle[i];
                    if (!w.Alive || (w.Signature != sig && ++others > 2)) { stale.Add(w); idle.RemoveAt(i); continue; }
                    if (w.Signature != sig) continue;
                    if (found == null) { found = w; idle.RemoveAt(i); }
                }
            }
            foreach (var w in stale) w.Dispose();
            return found;
        }

        public static ClaudeResult Ask(string exe, string model, string effort, string sysFile, string prompt, string cwd, int timeoutMs)
        {
            ClaudeResult res = null;
            for (int attempt = 0; attempt < 3; attempt++)
            {
                string sig = Signature(exe, model, effort, sysFile);
                ClaudeWorker w;
                try { w = Take(sig) ?? Spawn(exe, model, effort, sysFile, cwd); }
                catch (Exception ex) { return new ClaudeResult { Error = "Could not start Claude CLI: " + ex.Message }; }

                res = w.Ask(prompt, timeoutMs);
                if (w.Alive)
                {
                    if (w.Turns >= MaxTurnsPerWorker)
                    {
                        w.Dispose();
                        Prewarm(exe, model, effort, sysFile, cwd);
                    }
                    else lock (gate) idle.Add(w);
                    return res;
                }

                // The process died. An older CLI may have rejected a flag: drop it and retry.
                string err = w.Stderr;
                w.Dispose();
                if (ClaudeCli.MarkUnsupported(err)) continue;
                if (res.Ok) return res;
                if (attempt == 0 && res.Error.StartsWith("Claude CLI stopped", StringComparison.Ordinal)) continue; // one retry on a fresh process
                return res;
            }
            return res ?? new ClaudeResult { Error = "Claude CLI could not be started" };
        }

        /// <summary>Makes sure one idle worker with the current settings is running (spawning takes ~1-2 s, so do it early).</summary>
        public static void Prewarm(string exe, string model, string effort, string sysFile, string cwd)
        {
            string sig = Signature(exe, model, effort, sysFile);
            var stale = new List<ClaudeWorker>();
            bool need;
            lock (gate)
            {
                foreach (var w in idle.ToList())
                    if (!w.Alive || w.Signature != sig) { stale.Add(w); idle.Remove(w); }
                need = idle.Count == 0;
            }
            foreach (var w in stale) w.Dispose();
            if (!need) return;
            try
            {
                var fresh = Spawn(exe, model, effort, sysFile, cwd);
                lock (gate) idle.Add(fresh);
            }
            catch { }
        }

        public static void Shutdown()
        {
            List<ClaudeWorker> all;
            lock (gate) { all = idle.ToList(); idle.Clear(); }
            foreach (var w in all) w.Dispose();
        }
    }

    /// <summary>Puts child processes in a Windows job so they are killed when this app exits, even if it crashes.</summary>
    static class ChildProcessJob
    {
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        static extern IntPtr CreateJobObject(IntPtr attributes, string name);

        [DllImport("kernel32.dll")]
        static extern bool SetInformationJobObject(IntPtr job, int infoClass, ref ExtendedLimits info, uint length);

        [DllImport("kernel32.dll")]
        static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);

        [StructLayout(LayoutKind.Sequential)]
        struct BasicLimits
        {
            public long PerProcessUserTimeLimit, PerJobUserTimeLimit;
            public uint LimitFlags;
            public UIntPtr MinimumWorkingSetSize, MaximumWorkingSetSize;
            public uint ActiveProcessLimit;
            public UIntPtr Affinity;
            public uint PriorityClass, SchedulingClass;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct IoCounters { public ulong a, b, c, d, e, f; }

        [StructLayout(LayoutKind.Sequential)]
        struct ExtendedLimits
        {
            public BasicLimits Basic;
            public IoCounters Io;
            public UIntPtr ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
        }

        static readonly IntPtr job = Create();

        static IntPtr Create()
        {
            try
            {
                IntPtr h = CreateJobObject(IntPtr.Zero, null);
                var info = new ExtendedLimits();
                info.Basic.LimitFlags = 0x2000; // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
                SetInformationJobObject(h, 9, ref info, (uint)Marshal.SizeOf(typeof(ExtendedLimits)));
                return h;
            }
            catch { return IntPtr.Zero; }
        }

        public static void Add(Process p)
        {
            if (job == IntPtr.Zero) return;
            try { AssignProcessToJobObject(job, p.Handle); } catch { }
        }
    }
}
