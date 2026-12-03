using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace VNHook
{
    public sealed class ClaudeResult
    {
        public bool Ok;
        public string Text = "";
        public string Error = "";
        public string Model = "";
        public double Seconds;
        public double? FiveHourUsed;   // 0..1
        public double? WeekUsed;       // 0..1
        public DateTime? FiveHourResets, WeekResets;
        public string LimitStatus;     // "allowed", "allowed_warning", "rejected"
    }

    /// <summary>
    /// Talks to Claude through the Claude Code CLI ("claude -p"), so requests use whatever account
    /// the CLI is logged into (your Claude subscription) instead of an API key.
    /// </summary>
    public static class ClaudeCli
    {
        static readonly Encoding Utf8NoBom = new UTF8Encoding(false);

        // Variables that would make the child think it runs inside another Claude Code session,
        // or make it bill an API key instead of the Claude login.
        static readonly string[] StripEnv =
        {
            "CLAUDECODE", "CLAUDE_CODE_ENTRYPOINT", "CLAUDE_CODE_SESSION_ID", "CLAUDE_CODE_CHILD_SESSION",
            "CLAUDE_CODE_CHILD_NOTES_DIR", "CLAUDE_CODE_MESSAGING_SOCKET", "CLAUDE_CODE_MESSAGING_TOKEN",
            "CLAUDE_CODE_SESSION_ATTENDED", "CLAUDE_PID", "CLAUDE_CODE_SIMPLE",
            "ANTHROPIC_API_KEY", "ANTHROPIC_AUTH_TOKEN",
        };

        // Newer flags that keep the call lean; dropped automatically if an older CLI doesn't know them.
        static readonly HashSet<string> OptionalFlags = new HashSet<string> { "--safe-mode", "--disable-slash-commands", "--effort", "--setting-sources", "--strict-mcp-config", "--no-session-persistence" };
        static readonly HashSet<string> unsupported = new HashSet<string>();
        static readonly object unsupportedLock = new object();

        public static string Resolve(string configured)
        {
            if (!string.IsNullOrWhiteSpace(configured))
            {
                string c = configured.Trim().Trim('"');
                if (File.Exists(c)) return c;
            }
            var dirs = new List<string>
            {
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "bin"),
            };
            dirs.AddRange((Environment.GetEnvironmentVariable("PATH") ?? "").Split(';'));
            dirs.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "npm"));
            foreach (var d in dirs)
            {
                if (string.IsNullOrWhiteSpace(d)) continue;
                foreach (var name in new[] { "claude.exe", "claude.cmd" })
                {
                    try
                    {
                        string p = Path.Combine(Environment.ExpandEnvironmentVariables(d.Trim().Trim('"')), name);
                        if (File.Exists(p)) return p;
                    }
                    catch { }
                }
            }
            return null;
        }

        public static string Quote(string a)
        {
            if (a == null) a = "";
            if (a.Length > 0 && a.IndexOfAny(new[] { ' ', '\t', '"' }) < 0) return a;
            var sb = new StringBuilder("\"");
            int bs = 0;
            foreach (char c in a)
            {
                if (c == '\\') { bs++; continue; }
                if (c == '"') { sb.Append('\\', bs * 2 + 1); bs = 0; sb.Append('"'); continue; }
                sb.Append('\\', bs); bs = 0; sb.Append(c);
            }
            sb.Append('\\', bs * 2);
            sb.Append('"');
            return sb.ToString();
        }

        internal static ProcessStartInfo MakeStartInfo(string exe, IEnumerable<string> args, string cwd)
        {
            string argLine = string.Join(" ", args.Select(Quote));
            ProcessStartInfo psi;
            if (exe.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) || exe.EndsWith(".bat", StringComparison.OrdinalIgnoreCase))
                psi = new ProcessStartInfo(Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe", "/d /s /c \"" + Quote(exe) + " " + argLine + "\"");
            else
                psi = new ProcessStartInfo(exe, argLine);
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.RedirectStandardInput = true;
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;
            psi.StandardOutputEncoding = Utf8NoBom;
            psi.StandardErrorEncoding = Utf8NoBom;
            if (!string.IsNullOrEmpty(cwd)) psi.WorkingDirectory = cwd;
            foreach (var k in StripEnv)
                if (psi.EnvironmentVariables.ContainsKey(k)) psi.EnvironmentVariables.Remove(k);
            return psi;
        }

        sealed class RawRun { public int ExitCode; public string Out = ""; public string Err = ""; public bool TimedOut; }

        static RawRun RunRaw(string exe, List<string> args, string stdin, string cwd, int timeoutMs)
        {
            var r = new RawRun();
            using (var p = new Process { StartInfo = MakeStartInfo(exe, args, cwd) })
            {
                p.Start();
                var outTask = p.StandardOutput.ReadToEndAsync();
                var errTask = p.StandardError.ReadToEndAsync();
                try
                {
                    var s = p.StandardInput.BaseStream;
                    if (!string.IsNullOrEmpty(stdin))
                    {
                        var bytes = Utf8NoBom.GetBytes(stdin);
                        s.Write(bytes, 0, bytes.Length);
                        s.Flush();
                    }
                    p.StandardInput.Close();
                }
                catch (IOException) { }

                if (!p.WaitForExit(timeoutMs))
                {
                    r.TimedOut = true;
                    KillTree(p);
                    p.WaitForExit(5000);
                }
                else p.WaitForExit();
                try { r.Out = outTask.Wait(5000) ? outTask.Result : ""; } catch { }
                try { r.Err = errTask.Wait(5000) ? errTask.Result : ""; } catch { }
                try { r.ExitCode = p.HasExited ? p.ExitCode : -1; } catch { r.ExitCode = -1; }
            }
            return r;
        }

        static void KillTree(Process p)
        {
            try
            {
                using (var k = Process.Start(new ProcessStartInfo("taskkill", "/T /F /PID " + p.Id) { CreateNoWindow = true, UseShellExecute = false }))
                    k?.WaitForExit(5000);
            }
            catch { }
            try { if (!p.HasExited) p.Kill(); } catch { }
        }

        /// <summary>Runs one stateless, tool-less Claude request and returns the reply text.</summary>
        public static ClaudeResult Ask(string exe, string model, string effort, string systemPromptFile, string prompt, string cwd, int timeoutMs)
        {
            var sw = Stopwatch.StartNew();
            for (int attempt = 0; attempt < 4; attempt++)
            {
                var args = BuildArgs(model, effort, systemPromptFile);
                RawRun raw;
                try { raw = RunRaw(exe, args, prompt, cwd, timeoutMs); }
                catch (Exception ex) { return new ClaudeResult { Error = "Could not start Claude CLI: " + ex.Message, Seconds = sw.Elapsed.TotalSeconds }; }

                // Older CLI versions: drop the flag they don't understand and try again.
                if (MarkUnsupported(raw.Err + "\n" + raw.Out)) continue;

                var res = ParseStream(raw.Out);
                res.Seconds = sw.Elapsed.TotalSeconds;
                if (raw.TimedOut) { res.Ok = false; res.Error = "Timed out after " + (timeoutMs / 1000) + " s"; }
                else if (!res.Ok && string.IsNullOrEmpty(res.Error))
                    res.Error = FirstLine(raw.Err) ?? ("Claude CLI exited with code " + raw.ExitCode + " and no answer");
                return res;
            }
            return new ClaudeResult { Error = "Claude CLI rejected its arguments", Seconds = sw.Elapsed.TotalSeconds };
        }

        internal static List<string> BuildArgs(string model, string effort, string systemPromptFile, bool streamInput = false)
        {
            HashSet<string> skip;
            lock (unsupportedLock) skip = new HashSet<string>(unsupported);
            var a = new List<string> { "-p" };
            void Add(string flag, params string[] values)
            {
                if (skip.Contains(flag)) return;
                a.Add(flag);
                a.AddRange(values);
            }
            Add("--safe-mode");
            Add("--disable-slash-commands");
            Add("--tools", "");
            Add("--strict-mcp-config");
            Add("--setting-sources", "");
            Add("--no-session-persistence");
            if (streamInput) Add("--input-format", "stream-json");
            Add("--output-format", "stream-json");
            Add("--verbose");
            Add("--system-prompt-file", systemPromptFile);
            if (!string.IsNullOrWhiteSpace(model)) Add("--model", model.Trim());
            if (!string.IsNullOrWhiteSpace(effort) && !effort.Equals("default", StringComparison.OrdinalIgnoreCase)) Add("--effort", effort.Trim());
            return a;
        }

        /// <summary>If the CLI complained about an optional flag it doesn't know, remember to stop passing it.</summary>
        internal static bool MarkUnsupported(string output)
        {
            var m = Regex.Match(output ?? "", @"unknown option '(--[a-z0-9-]+)'", RegexOptions.IgnoreCase);
            if (!m.Success || !OptionalFlags.Contains(m.Groups[1].Value)) return false;
            lock (unsupportedLock) unsupported.Add(m.Groups[1].Value);
            return true;
        }

        internal static string UnsupportedKey { get { lock (unsupportedLock) return string.Join(",", unsupported.OrderBy(x => x)); } }

        internal static string FirstLine(string s)
        {
            if (string.IsNullOrWhiteSpace(s)) return null;
            foreach (var line in s.Split('\n'))
            {
                string t = line.Trim();
                if (t.Length > 0) return t.Length > 300 ? t.Substring(0, 300) + "…" : t;
            }
            return null;
        }

        static DateTime? FromUnix(double? seconds)
        {
            if (!seconds.HasValue || seconds.Value <= 0) return null;
            try { return new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(seconds.Value).ToLocalTime(); }
            catch { return null; }
        }

        internal static ClaudeResult ParseStream(string stdout)
        {
            var res = new ClaudeResult();
            var assistantText = new StringBuilder();
            bool sawResult = false;
            foreach (var rawLine in stdout.Split('\n'))
            {
                string line = rawLine.Trim();
                if (!line.StartsWith("{")) continue;
                Dictionary<string, object> d;
                try { d = Json.ParseObject(line); } catch { continue; }
                switch (d.Str("type"))
                {
                    case "system":
                        if (d.Str("subtype") == "init") res.Model = d.Str("model", "");
                        break;
                    case "rate_limit_event":
                        var info = d.Obj("rate_limit_info");
                        res.LimitStatus = info.Str("status", res.LimitStatus);
                        var windows = info.Obj("unifiedWindows");
                        if (windows != null)
                        {
                            res.FiveHourUsed = windows.Obj("five_hour").NumOrNull("utilization") ?? res.FiveHourUsed;
                            res.WeekUsed = windows.Obj("seven_day").NumOrNull("utilization") ?? res.WeekUsed;
                            res.FiveHourResets = FromUnix(windows.Obj("five_hour").NumOrNull("resetsAt")) ?? res.FiveHourResets;
                            res.WeekResets = FromUnix(windows.Obj("seven_day").NumOrNull("resetsAt")) ?? res.WeekResets;
                        }
                        break;
                    case "assistant":
                        var content = d.Obj("message").Arr("content");
                        if (content != null)
                            foreach (var c in content.OfType<Dictionary<string, object>>())
                                if (c.Str("type") == "text") assistantText.Append(c.Str("text", ""));
                        break;
                    case "result":
                        sawResult = true;
                        bool isError = d.Bool("is_error", false);
                        string text = d.Str("result", "") ?? "";
                        if (!isError && d.Str("subtype", "success") == "success")
                        {
                            res.Ok = true;
                            res.Text = text.Length > 0 ? text : assistantText.ToString();
                        }
                        else
                        {
                            res.Ok = false;
                            res.Error = text.Length > 0 ? text : ("Claude returned an error (" + d.Str("subtype", "unknown") + ")");
                        }
                        break;
                }
            }
            if (!sawResult && assistantText.Length > 0) { res.Ok = true; res.Text = assistantText.ToString(); }
            return res;
        }

        /// <summary>Returns a one-line description of the CLI's login and whether it is a Claude account login.</summary>
        public static string AuthStatus(string exe, out bool loggedIn)
        {
            loggedIn = false;
            try
            {
                var raw = RunRaw(exe, new List<string> { "auth", "status" }, null, null, 30000);
                string text = raw.Out.Trim();
                int brace = text.IndexOf('{');
                if (brace < 0) return FirstLine(raw.Err) ?? FirstLine(raw.Out) ?? "Could not read login status";
                var d = Json.ParseObject(text.Substring(brace));
                loggedIn = d.Bool("loggedIn", false);
                if (!loggedIn) return "Not logged in — click “Log in…”";
                string method = d.Str("authMethod", "?");
                string plan = d.Str("subscriptionType", d.Str("planTier", ""));
                if (method == "claude.ai")
                    return "Logged in with your Claude account" + (string.IsNullOrEmpty(plan) ? "" : " (" + Capitalize(plan) + " plan)");
                return "Logged in via " + method + " — use “Log in…” to sign in with your Claude account instead";
            }
            catch (Exception ex)
            {
                return "Could not run Claude CLI: " + ex.Message;
            }
        }

        static string Capitalize(string s) => string.IsNullOrEmpty(s) ? s : char.ToUpperInvariant(s[0]) + s.Substring(1);

        /// <summary>Opens a console window running "claude auth login".</summary>
        public static void OpenLoginWindow(string exe)
        {
            var psi = new ProcessStartInfo(Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe",
                "/d /s /k \"" + Quote(exe) + " auth login\"") { UseShellExecute = false };
            foreach (var k in StripEnv)
                if (psi.EnvironmentVariables.ContainsKey(k)) psi.EnvironmentVariables.Remove(k);
            Process.Start(psi);
        }
    }
}
