using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace VNHook
{
    static class Program
    {
        [STAThread]
        static int Main(string[] args)
        {
            AppSettings.InitDataDir();
            if (args.Length > 0 && args[0] == "--probe") return Probe.Run(args);

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.ThreadException += (s, e) => ShowCrash(e.Exception);
            AppDomain.CurrentDomain.UnhandledException += (s, e) => ShowCrash(e.ExceptionObject as Exception);

            string remote = args.FirstOrDefault(a => a.StartsWith("--automation=", StringComparison.OrdinalIgnoreCase));
            bool created;
            using (var mutex = new Mutex(true, "VNHookTranslator.SingleInstance", out created))
            {
                if (!created)
                {
                    // e.g. "VNHookTranslator.exe --automation=start" controls the copy that is already open.
                    if (remote != null) return RemoteCommand.Send(remote.Substring("--automation=".Length)) ? 0 : 2;
                    MessageBox.Show("VN Hook Translator is already running.", "VN Hook Translator");
                    return 1;
                }
                Application.Run(new MainForm());
            }
            return 0;
        }

        static void ShowCrash(Exception ex)
        {
            try
            {
                File.AppendAllText(Path.Combine(AppSettings.DataDir, "crash.log"), DateTime.Now + "\r\n" + ex + "\r\n\r\n");
                MessageBox.Show("Something went wrong:\r\n\r\n" + ex?.Message + "\r\n\r\nDetails were written to data\\crash.log.", "VN Hook Translator",
                    MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            catch { }
        }
    }

    /// <summary>
    /// Lets a second launch ("--automation=start|stop|pause|resume|hide|show|mute|unmute") control the open window,
    /// e.g. from a desktop shortcut.
    /// </summary>
    static class RemoteCommand
    {
        public static readonly string[] Names = { "start", "stop", "pause", "resume", "hide", "show", "mute", "unmute", "translate" };

        static string EventName(string cmd) => "VNHookTranslator.Command." + cmd;

        public static bool Send(string cmd)
        {
            cmd = (cmd ?? "").Trim().ToLowerInvariant();
            if (Array.IndexOf(Names, cmd) < 0) return false;
            try
            {
                using (var ev = EventWaitHandle.OpenExisting(EventName(cmd))) ev.Set();
                return true;
            }
            catch { return false; }
        }

        /// <summary>Calls <paramref name="handler"/> (on a background thread) whenever another launch sends a command.</summary>
        public static void Listen(Action<string> handler)
        {
            var events = Names.Select(n => (WaitHandle)new EventWaitHandle(false, EventResetMode.AutoReset, EventName(n))).ToArray();
            new Thread(() =>
            {
                while (true)
                {
                    int i = WaitHandle.WaitAny(events);
                    try { handler(Names[i]); } catch { }
                }
            }) { IsBackground = true, Name = "remote commands" }.Start();
        }
    }

    /// <summary>
    /// Headless diagnostic: VNHookTranslator.exe --probe &lt;pid|exe name&gt; &lt;seconds&gt; &lt;log file&gt; [--embed]
    /// Hooks the game, logs every hook event, and with --embed translates every embeddable thread in-game.
    /// </summary>
    static class Probe
    {
        static StreamWriter log;
        static readonly object logLock = new object();

        static void W(string s)
        {
            lock (logLock) { log.WriteLine(DateTime.Now.ToString("HH:mm:ss.fff") + "  " + s); log.Flush(); }
        }

        public static int Run(string[] args)
        {
            string target = args.Length > 1 ? args[1] : "";
            int seconds = args.Length > 2 ? int.Parse(args[2]) : 30;
            string logPath = args.Length > 3 ? args[3] : Path.Combine(AppSettings.DataDir, "probe.log");
            bool embed = args.Contains("--embed");
            log = new StreamWriter(logPath, false, new UTF8Encoding(false));
            try
            {
                var S = AppSettings.Load();
                var luna = new LunaHost();
                var tr = new TranslationService(() => S);
                var session = new HookSession(luna, tr, () => S) { SelectAllEmbeddable = embed };

                int pid;
                GameProcess g = int.TryParse(target, out pid)
                    ? GameProcess.List().FirstOrDefault(x => x.Pid == pid)
                    : GameProcess.FindByExeName(target);
                if (g == null) { W("game not found: " + target); return 2; }
                W("target: " + g);

                luna.HostInfo += (t, m) => W("hostinfo[" + t + "] " + m);
                luna.HookInserted += (p, a, c) => W("hook inserted pid=" + p + " addr=" + a.ToString("X") + " code=" + c);
                luna.ThreadCreated += (c, n, tp, e) => W("thread created name=" + n + " code=" + c + " tp=" + tp + " embeddable=" + e);
                luna.Output += (c, n, tp, text) => W("output [" + n + " " + tp + "] " + TranslationService.OneLine(text));
                luna.EmbedRequested += (text, tp) => W("EMBED REQUEST [" + tp + "] " + TranslationService.OneLine(text));
                luna.Connected += p => W("connected " + p);
                luna.Disconnected += p => W("disconnected " + p);
                session.Log += m => W("session: " + m);
                tr.LineChanged += l => W("line [" + l.Status + "] " + TranslationService.OneLine(l.Original) + "  =>  " + TranslationService.OneLine(l.Translation));
                tr.Usage += u => W("usage 5h=" + u.FiveHour + " week=" + u.Week);

                luna.Start();
                W("LunaHost started");
                session.Project = TranslationProject.LoadOrCreate(g.ExeName, g.Title);
                string err = session.Attach(g);
                W("attach result: " + (err ?? "ok"));
                if (err != null) return 3;

                Thread.Sleep(seconds * 1000);
                session.Project.Save();
                W("saved project: " + session.Project.FilePath + " (" + session.Project.Count + " lines)");
                session.Detach();
                ClaudePool.Shutdown();
                Thread.Sleep(500);
                W("done");
                return 0;
            }
            catch (Exception ex)
            {
                W("EXCEPTION " + ex);
                return 1;
            }
            finally
            {
                log.Dispose();
            }
        }
    }
}
