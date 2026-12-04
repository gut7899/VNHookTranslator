using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace VNHook
{
    public enum AutoMode { InGame = 0, ReadOnly = 1, Collect = 2, Silent = 3 }

    /// <summary>
    /// Plays through the visual novel by itself and makes sure every line it passes gets translated.
    ///
    ///  * In-game: each line is replaced in the game, so the game pauses on every new line until Claude answers.
    ///  * Read-only: the game keeps its own text and never waits; lines are translated in the background,
    ///    several at once, and clicking only slows down when too many are still waiting.
    ///  * Collect: blitz through the game recording every line (no Claude at all), then translate everything
    ///    at the end in numbered batches, several batches at once.
    ///  * Silent: no clicking — you play yourself and every line you read is quietly recorded (no Claude, the game
    ///    is untouched). "Pause &amp; translate" translates what was recorded so far; Stop translates the rest.
    /// No line is dropped; failed lines are retried.
    /// </summary>
    public sealed class AutoPlayer
    {
        [DllImport("user32.dll")] static extern bool PostMessage(IntPtr h, uint msg, IntPtr w, IntPtr l);
        [DllImport("user32.dll")] static extern bool GetClientRect(IntPtr h, out RECT r);
        [StructLayout(LayoutKind.Sequential)] struct RECT { public int Left, Top, Right, Bottom; }

        [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr h);

        sealed class Tracked { public string Text; public int Retries; }

        readonly CtrlHold ctrl = new CtrlHold();
        RouteRun run;   // this run's picks at choices (the route log)
        bool waitingForFront;

        /// <summary>Areas of the game window to ignore when looking for a choice menu (the dialogue and name boxes).</summary>
        public Func<System.Drawing.RectangleF?[]> Exclusions;

        readonly HookSession session;
        readonly TranslationService translator;
        readonly Func<AppSettings> settings;
        readonly object sync = new object();
        readonly List<Tracked> tracked = new List<Tracked>();   // seen this run, not confirmed translated yet
        readonly Random rng = new Random();
        string lastLine = "";
        int lineCounter;
        CancellationTokenSource cts, playCts;
        volatile bool paused, translatingPhase;
        volatile bool silentPaused, translateNow;   // silent mode: "Pause & translate"
        DateTime? resumeAt;
        DateTime lastStop;
        AutoMode mode;
        bool translateOnly;

        // batch phase progress
        int batchTotal, batchDone, batchFailed;
        DateTime batchStarted;

        public bool Running { get; private set; }
        public bool Paused => paused || silentPaused;
        public AutoMode Mode => mode;
        bool CollectLike => mode == AutoMode.Collect || mode == AutoMode.Silent;
        /// <summary>Still recording lines (Stop = stop recording and translate what was recorded).</summary>
        public bool Collecting => Running && !translateOnly && !(playCts?.IsCancellationRequested ?? true) &&
                                  (mode == AutoMode.Silent || (mode == AutoMode.Collect && !translatingPhase));
        public bool TranslatingCollected => Running && translatingPhase;
        public string Status { get; private set; } = "Not running";
        public DateTime StartedAt { get; private set; }
        public int Seen, NewlyTranslated, AlreadyTranslated, Failed, Choices, Collected, Repeats;
        public string ExportPath { get; private set; } = "";

        public event Action<string> Log;
        public event Action Changed;
        public event Action<string> Finished;

        public AutoPlayer(HookSession session, TranslationService translator, Func<AppSettings> settings)
        {
            this.session = session;
            this.translator = translator;
            this.settings = settings;
            session.LineSeen += OnLineSeen;
        }

        /// <summary>Lines seen this run whose translation hasn't arrived yet (in-game / read-only modes).</summary>
        public int InProgress { get { lock (sync) return tracked.Count; } }

        void OnLineSeen(string text)
        {
            // Silent mode keeps recording while it translates (and while paused), so nothing you read is lost.
            if (!Running || (translatingPhase && !Collecting)) return;
            bool collected = false;
            lock (sync)
            {
                if (text == lastLine) return; // the hook sometimes reports the same line twice
                lastLine = text;
                lineCounter++;
                Seen++;
                string tl;
                if (translator.TryCached(text, out tl)) { AlreadyTranslated++; return; }
                if (CollectLike)
                {
                    var p = translator.Project;
                    if (p != null && p.AddUntranslated(text)) { Collected++; collected = true; }
                    else Repeats++;
                }
                else tracked.Add(new Tracked { Text = text });
            }
            if (collected) translator.ShowCollected(text);
        }

        int Counter { get { lock (sync) return lineCounter; } }

        static string Clock(TimeSpan el) => (int)el.TotalHours + ":" + el.Minutes.ToString("00") + ":" + el.Seconds.ToString("00");

        public string Summary()
        {
            if (StartedAt == default(DateTime)) return "";
            var now = Running ? DateTime.Now : lastStop;
            if (translatingPhase || (CollectLike && batchTotal > 0 && !Running))
            {
                var bel = now - batchStarted;
                var p = new List<string> { "Translating collected lines: " + batchDone + " / " + batchTotal + " done" };
                if (mode == AutoMode.Silent && Running) p.Add(Collected + " recorded this run");
                if (bel.TotalSeconds > 5 && batchDone > 0) p.Add((batchDone / bel.TotalSeconds).ToString("0.0") + " lines/s");
                if (batchFailed > 0) p.Add(batchFailed + " couldn't be translated");
                p.Add(Clock(bel));
                return string.Join(" · ", p);
            }
            var el = now - StartedAt;
            var parts = new List<string> { Seen + " lines" };
            if (mode == AutoMode.Silent)
            {
                parts.Add(Collected + " recorded");
                parts.Add(AlreadyTranslated + " already translated");
                if (Repeats > 0) parts.Add(Repeats + " repeats");
                parts.Add(Clock(el));
                return string.Join(" · ", parts);
            }
            if (mode == AutoMode.Collect)
            {
                parts.Add(Collected + " collected");
                parts.Add(AlreadyTranslated + " already translated");
                if (Repeats > 0) parts.Add(Repeats + " repeats");
            }
            else
            {
                parts.Add(NewlyTranslated + " newly translated");
                parts.Add(AlreadyTranslated + " already translated");
                int inProgress = InProgress;
                if (inProgress > 0) parts.Add(inProgress + " in progress");
                if (Failed > 0) parts.Add(Failed + " failed");
            }
            parts.Add(Choices + " choice(s)");
            parts.Add(Clock(el));
            if (Seen > 3)
                parts.Add(mode == AutoMode.Collect ? (Seen / Math.Max(1, el.TotalSeconds)).ToString("0.0") + " lines/s"
                                                   : (el.TotalSeconds / Seen).ToString("0.0") + " s/line");
            return string.Join(" · ", parts);
        }

        /// <summary>Starts a run. Returns null, or a message explaining why it can't start.</summary>
        public string Start(string exportPath)
        {
            if (Running) return null;
            if (!session.IsAttached || !session.Connected) return "Hook the game first (Game → Hook game).";
            bool hooksKnown = session.Threads().Any(t => t.Selected) || (session.Project != null && session.Project.Hooks.Count > 0);
            if (!hooksKnown)
                return "No text is being translated yet. Advance one line in the game so the dialogue thread shows up, then press Start.";
            if (!settings().UseClaude) return "“Translate new lines with AI” is turned off on the Translator tab, so nothing would get translated.";
            if (GameWindow() == IntPtr.Zero) return "Can't find the game window.";

            var s = settings();
            mode = (AutoMode)Math.Max(0, Math.Min(3, s.AutoMode));
            if (mode == AutoMode.InGame && !s.ReplaceInGame) mode = AutoMode.ReadOnly;
            translateOnly = false;
            Begin(exportPath);
            session.CollectOnly = CollectLike;
            session.ReadOnlyAutomation = mode == AutoMode.ReadOnly;
            session.AutomationActive = true;
            SetStatus(RunningText());
            Log?.Invoke(mode == AutoMode.Silent ? "Reading silently: play as usual — every line you read is recorded (no Claude, the game is untouched). Press “Pause & translate” whenever you like."
                      : mode == AutoMode.Collect ? "Automation started: collecting every line first (no Claude yet), translating at the end."
                      : mode == AutoMode.ReadOnly ? "Automation started in read-only mode: the game keeps its own text and lines are translated in the background."
                      : "Automation started: lines are replaced in the game as it goes.");
            var token = cts.Token;
            Task.Run(() => RunAsync());
            return null;
        }

        /// <summary>Translates the lines already collected in the translation file (no game needed).</summary>
        public string StartTranslateCollected(string exportPath)
        {
            if (Running) return null;
            var p = translator.Project;
            if (p == null) return "Pick the game first.";
            if (p.UntranslatedCount == 0) return "There are no collected lines waiting for a translation.";
            if (!settings().UseClaude) return "“Translate new lines with AI” is turned off on the Translator tab.";
            mode = AutoMode.Collect;
            translateOnly = true;
            Begin(exportPath);
            Task.Run(() => RunAsync());
            return null;
        }

        void Begin(string exportPath)
        {
            ExportPath = exportPath ?? "";
            Seen = NewlyTranslated = AlreadyTranslated = Failed = Choices = Collected = Repeats = 0;
            batchTotal = batchDone = batchFailed = 0;
            lock (sync) { tracked.Clear(); lastLine = ""; }
            paused = false;
            silentPaused = translateNow = false;
            translatingPhase = false;
            resumeAt = null;
            StartedAt = DateTime.Now;
            run = translateOnly || mode == AutoMode.Silent ? null : new RouteRun { Date = DateTime.Now.ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture) };
            cts = new CancellationTokenSource();
            playCts = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
            Running = true;
            translator.KeepQueue = true;
        }

        string RunningText() =>
            mode == AutoMode.Silent && translatingPhase ? (silentPaused ? "Paused — translating what you read" : "Translating what you read (still recording)")
            : mode == AutoMode.Silent ? (silentPaused ? "Paused — press Resume to keep reading silently" : "Reading silently")
            : translatingPhase ? "Translating collected lines"
            : mode == AutoMode.Collect ? "Collecting lines"
            : mode == AutoMode.ReadOnly ? "Running (read-only)" : "Running";

        public void Pause()
        {
            if (!Running || Paused) return;
            if (mode == AutoMode.Silent && Collecting)
            {
                // "Pause & translate": translate everything recorded so far. Lines you read meanwhile are still recorded.
                silentPaused = true;
                translateNow = true;
                SetStatus(RunningText());
                return;
            }
            paused = true;
            resumeAt = null;
            SetStatus("Paused");
        }

        public void Resume()
        {
            if (!Running) return;
            if (paused)
            {
                paused = false;
                resumeAt = null;
                translator.ResetFailureState();
            }
            else if (silentPaused) silentPaused = false;   // a translation already under way keeps going
            else return;
            SetStatus(RunningText());
        }

        /// <summary>While collecting: stop collecting and translate what was collected. Otherwise: stop and save.</summary>
        public void Stop()
        {
            if (!Running) return;
            if (Collecting && !playCts.IsCancellationRequested) playCts.Cancel();
            else cts?.Cancel();
        }

        void SetStatus(string s)
        {
            Status = s;
            try { Changed?.Invoke(); } catch { }
        }

        IntPtr GameWindow()
        {
            int pid = session.Pid;
            if (pid == 0) return IntPtr.Zero;
            try { using (var p = Process.GetProcessById(pid)) return p.HasExited ? IntPtr.Zero : p.MainWindowHandle; }
            catch { return IntPtr.Zero; }
        }

        static void Click(IntPtr hwnd, double fx, double fy)
        {
            RECT r;
            if (!GetClientRect(hwnd, out r) || r.Right <= 0 || r.Bottom <= 0) return;
            int x = (int)(r.Right * fx), y = (int)(r.Bottom * fy);
            var lp = (IntPtr)((y << 16) | (x & 0xFFFF));
            // Posted straight to the game window: no real mouse movement, works while you use other windows.
            PostMessage(hwnd, 0x0200, IntPtr.Zero, lp);           // WM_MOUSEMOVE
            Thread.Sleep(20);
            PostMessage(hwnd, 0x0201, (IntPtr)1, lp);             // WM_LBUTTONDOWN
            Thread.Sleep(40);
            PostMessage(hwnd, 0x0202, IntPtr.Zero, lp);           // WM_LBUTTONUP
        }

        async Task<bool> WaitForNewLine(int before, int ms, CancellationToken ct)
        {
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < ms)
            {
                if (Counter != before) return true;
                await Task.Delay(25, ct);
            }
            return Counter != before;
        }

        async Task WaitForTranslator(CancellationToken ct, double maxMinutes = 5)
        {
            var sw = Stopwatch.StartNew();
            while (translator.Running + translator.Waiting > 0 && sw.Elapsed.TotalMinutes < maxMinutes)
                await Task.Delay(100, ct);
        }

        bool LimitHit()
        {
            var u = translator.LastUsage;
            if (u != null && u.LimitReached && (DateTime.Now - u.At).TotalMinutes < 15) return true;
            string e = translator.LastError ?? "";
            return translator.ConsecutiveFailures >= 2 &&
                   (e.IndexOf("limit", StringComparison.OrdinalIgnoreCase) >= 0 || e.IndexOf("usage", StringComparison.OrdinalIgnoreCase) >= 0);
        }

        /// <summary>Moves finished lines out of the tracked list and re-queues failed ones. False = usage limit reached.</summary>
        bool Verify()
        {
            List<Tracked> items;
            lock (sync) items = tracked.ToList();
            foreach (var t in items)
            {
                string tl;
                if (translator.TryCached(t.Text, out tl))
                {
                    lock (sync) { if (tracked.Remove(t)) NewlyTranslated++; }
                    continue;
                }
                if (translator.IsInFlight(t.Text)) continue;
                if (LimitHit()) return false;
                if (t.Retries >= 2)
                {
                    lock (sync) { if (tracked.Remove(t)) Failed++; }
                    Log?.Invoke("Automation gave up on a line Claude couldn't translate (" + translator.LastError + ").");
                    continue;
                }
                t.Retries++;
                translator.Request(t.Text, "automation");
            }
            return true;
        }

        async Task<bool> SettleAll(CancellationToken ct)
        {
            for (int round = 0; round < 6; round++)
            {
                await WaitForTranslator(ct);
                if (!Verify()) return false;
                if (InProgress == 0) return true;
                await Task.Delay(200, ct);
            }
            return true;
        }

        /// <summary>
        /// A choice menu (probably) blocks the game: finds its options in the picture and clicks one, picked by the
        /// "At choices pick" setting (with the route log in "a new route each run" mode). True when the game moved on.
        /// </summary>
        async Task<bool> HandleChoice(IntPtr hwnd, int before, AppSettings s, CancellationToken ct)
        {
            int waitMs = mode == AutoMode.Collect ? 900 : 1500;
            List<System.Drawing.RectangleF> opts;
            try { opts = ChoiceDetector.FindInWindow(hwnd, Exclusions?.Invoke() ?? new System.Drawing.RectangleF?[0]); }
            catch { opts = new List<System.Drawing.RectangleF>(); }
            if (opts.Count >= 2)
            {
                int n = opts.Count, first = PickOption(s.AutoChoice, n);
                foreach (int o in new[] { first }.Concat(Enumerable.Range(1, n).Where(i => i != first)))
                {
                    if (ct.IsCancellationRequested || paused) return false;
                    var r = opts[o - 1];
                    Click(hwnd, r.X + r.Width / 2, r.Y + r.Height / 2);
                    if (await WaitForNewLine(before, waitMs, ct))
                    {
                        Choices++;
                        var p = translator.Project;
                        if (run != null && p != null) p.AddPick(run, o, n);
                        Log?.Invoke("Choice with " + n + " options: picked option " + o + (run != null ? " — route so far: " + run.Describe() : "") + ".");
                        return true;
                    }
                }
                return false;
            }
            // No menu found in the picture: try the usual places.
            foreach (var fy in ChoiceOrder(s.AutoChoice))
            {
                if (ct.IsCancellationRequested || paused) break;
                Click(hwnd, 0.5, fy);
                if (await WaitForNewLine(before, waitMs, ct))
                {
                    Choices++;
                    Log?.Invoke("Looked like a choice — clicked the option at " + (int)(fy * 100) + "% of the screen height.");
                    return true;
                }
            }
            return false;
        }

        int PickOption(int choiceMode, int n)
        {
            switch (choiceMode)
            {
                case 1: return n;
                case 2: return rng.Next(1, n + 1);
                case 3:
                    var p = translator.Project;
                    return p == null || run == null ? 1 : RoutePlanner.Choose(p.Routes, run.Picks.ToList(), n);
                default: return 1;
            }
        }

        IEnumerable<double> ChoiceOrder(int choiceMode)
        {
            var ys = new List<double> { 0.28, 0.36, 0.44, 0.52, 0.60, 0.68 };
            if (choiceMode == 1) ys.Reverse();
            else if (choiceMode == 2) ys = ys.OrderBy(_ => rng.Next()).ToList();
            return ys;
        }

        string SaveProgress()
        {
            var p = translator.Project;
            if (p == null) return null;
            try { p.Save(); } catch (Exception ex) { Log?.Invoke("Saving the translation file failed: " + ex.Message); }
            if (string.IsNullOrEmpty(ExportPath)) return p.FilePath;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(ExportPath));
                p.ExportTo(ExportPath, settings().Model);
                return ExportPath;
            }
            catch (Exception ex)
            {
                Log?.Invoke("Could not write " + ExportPath + ": " + ex.Message);
                return p.FilePath;
            }
        }

        readonly object pauseLock = new object();

        void PauseForLimit()
        {
            lock (pauseLock)
            {
                if (paused) return;
                var s = settings();
                var when = translator.LastUsage?.ResumeAt;
                paused = true;
                SaveProgress();
                if (s.AutoWaitForLimit)
                {
                    resumeAt = when.HasValue && when.Value > DateTime.Now ? when.Value.AddMinutes(1) : DateTime.Now.AddMinutes(30);
                    SetStatus("Waiting for Claude's usage limit to reset — continues at " + resumeAt.Value.ToString("ddd HH:mm"));
                }
                else SetStatus("Paused — Claude's usage limit is reached");
                Log?.Invoke("Claude's usage limit was reached (" + translator.LastError + "). Progress saved.");
            }
        }

        /// <summary>Blocks while paused; resumes automatically when the usage limit should have reset.</summary>
        async Task WaitWhilePaused(CancellationToken ct)
        {
            while (paused)
            {
                if (resumeAt.HasValue && DateTime.Now >= resumeAt.Value)
                {
                    lock (pauseLock)
                    {
                        if (paused)
                        {
                            paused = false;
                            resumeAt = null;
                            translator.ResetFailureState();
                            Log?.Invoke("Usage limit should have reset — continuing.");
                            SetStatus(RunningText());
                        }
                    }
                    break;
                }
                await Task.Delay(1000, ct);
            }
        }

        // =================================================================== play loop

        async Task<string> PlayLoop(CancellationToken ct)
        {
            try
            {
                var lastProgress = DateTime.Now;
                int misses = 0, savedAt = translator.Project?.TranslatedCount ?? 0, savedCollected = 0;
                while (!ct.IsCancellationRequested)
                {
                    var s = settings();
                    if (paused) { await WaitWhilePaused(ct); lastProgress = DateTime.Now; continue; }

                    IntPtr hwnd = GameWindow();
                    if (hwnd == IntPtr.Zero) return "The game was closed.";
                    if (!session.Connected)
                    {
                        if ((DateTime.Now - lastProgress).TotalSeconds > 60) return "Lost the connection to the game.";
                        await Task.Delay(1000, ct);
                        continue;
                    }

                    // 1. Keep translations in step with the game.
                    if (mode == AutoMode.InGame)
                    {
                        if (!await SettleAll(ct)) { PauseForLimit(); continue; }
                    }
                    else if (mode == AutoMode.ReadOnly)
                    {
                        int maxAhead = Math.Max(3, Math.Min(6, s.MaxParallel) * 3);
                        bool limited = false;
                        while (!ct.IsCancellationRequested)
                        {
                            if (!Verify()) { limited = true; break; }
                            if (InProgress < maxAhead) break;
                            await Task.Delay(150, ct);
                        }
                        if (limited) { PauseForLimit(); continue; }
                    }

                    // Save now and then.
                    int translatedNow = translator.Project?.TranslatedCount ?? 0;
                    if (translatedNow - savedAt >= 25 || Collected - savedCollected >= 100)
                    {
                        SaveProgress();
                        savedAt = translatedNow;
                        savedCollected = Collected;
                    }
                    try { Changed?.Invoke(); } catch { }

                    // 2. Advance: hold Left Ctrl (the usual skip key), or click.
                    bool useCtrl = mode == AutoMode.Collect && s.AutoUseCtrl;
                    int before = Counter;
                    if (useCtrl)
                    {
                        if (!ctrl.Holding)
                        {
                            SetForegroundWindow(hwnd);   // keys only reach the window in front
                            ctrl.Hold(hwnd);
                            Log?.Invoke("Holding Left Ctrl to skip through the game. It's let go whenever the game isn't the window in front.");
                        }
                        if (await WaitForNewLine(before, ctrl.GameInFront ? 2500 : 1000, ct)) { misses = 0; lastProgress = DateTime.Now; continue; }
                        if (!ctrl.GameInFront)
                        {
                            // Keys only reach the window in front: wait (Ctrl is let go meanwhile).
                            if (!waitingForFront) { waitingForFront = true; Log?.Invoke("Left Ctrl is let go while the game isn't the window in front — click the game to carry on skipping."); }
                            lastProgress = DateTime.Now;
                            continue;
                        }
                        waitingForFront = false;
                    }
                    else
                    {
                        if (ctrl.Holding) ctrl.Release();
                        double delay = mode == AutoMode.Collect ? s.AutoCollectDelaySec : s.AutoDelaySec;
                        await Task.Delay(TimeSpan.FromSeconds(Math.Max(0.03, delay)), ct);
                        Click(hwnd, s.AutoClickX, s.AutoClickY);
                        int wait = mode == AutoMode.Collect ? 600 : mode == AutoMode.ReadOnly ? 1000 : 1500;
                        if (await WaitForNewLine(before, wait, ct)) { misses = 0; lastProgress = DateTime.Now; continue; }
                    }

                    // No new line: the click may only have finished the typing animation, or a transition / choice is showing.
                    misses++;
                    if (misses >= (useCtrl ? 2 : 3))
                    {
                        ctrl.Release();   // skipping stops at choices: click instead
                        if (await HandleChoice(hwnd, before, s, ct)) { misses = 0; lastProgress = DateTime.Now; }
                    }
                    if (misses > 0 && (DateTime.Now - lastProgress).TotalSeconds >= Math.Max(30, s.AutoEndAfterSec))
                        return "Finished — no new text for " + Math.Max(30, s.AutoEndAfterSec) + " s, so this looks like the end.";
                }
                return "Stopped.";
            }
            catch (OperationCanceledException) { return "Stopped."; }
        }

        // =================================================================== silent mode (you play, it records)

        async Task<string> SilentLoop(CancellationToken ct)
        {
            try
            {
                int savedCollected = 0;
                while (!ct.IsCancellationRequested)
                {
                    if (GameWindow() == IntPtr.Zero) return "The game was closed.";

                    if (translateNow)
                    {
                        translateNow = false;
                        SaveProgress();
                        string result;
                        try { result = await TranslatePhase(ct); }
                        finally { translatingPhase = false; }
                        if (ct.IsCancellationRequested) break;   // Stop: RunAsync translates whatever is left
                        SaveProgress();
                        savedCollected = Collected;
                        Log?.Invoke("Pause & translate: " + result);
                        SetStatus(RunningText());
                        continue;
                    }

                    if (Collected - savedCollected >= 25)
                    {
                        SaveProgress();
                        savedCollected = Collected;
                    }
                    try { Changed?.Invoke(); } catch { }
                    await Task.Delay(300, ct);
                }
                return "Stopped.";
            }
            catch (OperationCanceledException) { return "Stopped."; }
        }

        // =================================================================== batch phase (collect mode)

        async Task<string> TranslatePhase(CancellationToken ct)
        {
            var s = settings();
            var project = translator.Project;
            if (project == null) return "No game selected, so nothing was translated.";
            var todo = project.Untranslated();
            batchTotal = todo.Count;
            batchDone = 0;
            batchFailed = 0;
            batchStarted = DateTime.Now;
            translatingPhase = true;
            SetStatus(RunningText());
            if (batchTotal == 0) return "There were no new lines to translate.";
            Log?.Invoke("Translating " + batchTotal + " collected lines in batches of " + Math.Max(5, Math.Min(100, s.AutoBatchSize)) +
                        ", " + Math.Max(1, Math.Min(6, s.MaxParallel)) + " at a time.");

            int size = Math.Max(5, Math.Min(100, s.AutoBatchSize));
            int parallel = Math.Max(1, Math.Min(6, s.MaxParallel));
            var batches = new List<List<string>>();
            for (int i = 0; i < todo.Count; i += size)
                batches.Add(todo.GetRange(i, Math.Min(size, todo.Count - i)).Select(l => l.Original).ToList());

            var gate = new SemaphoreSlim(parallel); // not disposed: batches still finishing may release it after a Stop
            var tasks = new List<Task>();
            int savedAt = 0;
            try
            {
                foreach (var b in batches)
                {
                    await gate.WaitAsync(ct);
                    await WaitWhilePaused(ct);
                    var batch = b;
                    tasks.Add(Task.Run(async () =>
                    {
                        try { await TranslateRobust(batch, ct); }
                        finally { gate.Release(); }
                    }));
                    if (batchDone - savedAt >= 100) { SaveProgress(); savedAt = batchDone; }
                    try { Changed?.Invoke(); } catch { }
                }
                await Task.WhenAll(tasks);
            }
            catch (OperationCanceledException) { }

            if (ct.IsCancellationRequested)
                return "Stopped while translating: " + batchDone + " of " + batchTotal + " collected lines are translated (the rest are kept — press “Translate collected lines” to continue).";
            return "Translated " + batchDone + " of " + batchTotal + " collected lines" + (batchFailed > 0 ? " (" + batchFailed + " couldn't be translated)" : "") + ".";
        }

        List<KeyValuePair<string, string>> ContextBefore(string firstLine)
        {
            var p = translator.Project;
            int n = settings().ContextLines;
            if (p == null || n <= 0) return new List<KeyValuePair<string, string>>();
            return p.LinesBefore(firstLine, n).Select(l => new KeyValuePair<string, string>(l.Original, l.Translation)).ToList();
        }

        /// <summary>Translates a batch; whatever doesn't come back is retried in halves, then line by line.</summary>
        async Task TranslateRobust(List<string> lines, CancellationToken ct)
        {
            var pieces = new Queue<List<string>>();
            pieces.Enqueue(lines);
            while (pieces.Count > 0)
            {
                ct.ThrowIfCancellationRequested();
                await WaitWhilePaused(ct);
                var piece = pieces.Dequeue();

                // Lines translated meanwhile (duplicates elsewhere in the script) count as done.
                string dummy;
                int before = piece.Count;
                piece = piece.Where(l => !translator.TryCached(l, out dummy)).ToList();
                if (before > piece.Count) Interlocked.Add(ref batchDone, before - piece.Count);
                if (piece.Count == 0) continue;

                var context = ContextBefore(piece[0]);
                var r = await Task.Run(() => translator.TranslateBatch(piece, context));
                int got = r.Lines.Count;
                if (got > 0) Interlocked.Add(ref batchDone, got);
                try { Changed?.Invoke(); } catch { }
                if (got == piece.Count) continue;

                if (got == 0 && LimitHit())
                {
                    PauseForLimit();
                    pieces.Enqueue(piece);           // same piece again once the limit has reset
                    continue;
                }

                var missing = piece.Where((l, i) => !r.Lines.ContainsKey(i)).ToList();
                if (piece.Count == 1)
                {
                    Interlocked.Increment(ref batchFailed);
                    Log?.Invoke("Couldn't translate one collected line (" + (r.Error.Length > 0 ? r.Error : "no answer for it") + ").");
                    continue;
                }
                if (missing.Count == 1) { pieces.Enqueue(missing); continue; }
                int half = (missing.Count + 1) / 2;
                pieces.Enqueue(missing.GetRange(0, half));
                pieces.Enqueue(missing.GetRange(half, missing.Count - half));
            }
        }

        // =================================================================== run

        async Task RunAsync()
        {
            string endReason = "Stopped.";
            try
            {
                if (!translateOnly)
                {
                    endReason = mode == AutoMode.Silent ? await SilentLoop(playCts.Token) : await PlayLoop(playCts.Token);
                    if (!CollectLike)
                    {
                        // Let lines that are still being translated finish, so the saved file has them too.
                        SetStatus("Finishing the last " + InProgress + " line(s)…");
                        for (int round = 0; round < 4 && InProgress > 0; round++)
                        {
                            await WaitForTranslator(CancellationToken.None, 3);
                            if (!Verify()) break;
                        }
                    }
                }
                if (CollectLike && !cts.IsCancellationRequested)
                {
                    // The game is free again while the collected lines are translated.
                    session.AutomationActive = false;
                    session.CollectOnly = false;
                    silentPaused = false;
                    SaveProgress();
                    string result = await TranslatePhase(cts.Token);
                    endReason = translateOnly ? result : (mode == AutoMode.Silent ? "Reading silently: " : "Collecting: ") + endReason + "\r\n" + result;
                }
            }
            catch (OperationCanceledException) { endReason = "Stopped."; }
            catch (Exception ex) { endReason = "Stopped because of an error: " + ex.Message; }
            finally
            {
                ctrl.Release();
                var proj = translator.Project;
                if (run != null && proj != null && run.Picks.Count > 0)
                {
                    proj.EndRun(run, endReason.StartsWith("Finished", StringComparison.Ordinal) ||
                                     endReason.IndexOf("Finished —", StringComparison.Ordinal) >= 0);
                    Log?.Invoke("Route log: this run picked " + run.Describe() + (run.Finished ? " and reached the end." : " (stopped before the end)."));
                }
                run = null;
                translator.KeepQueue = false;
                session.AutomationActive = false;
                session.ReadOnlyAutomation = false;
                session.CollectOnly = false;
                lastStop = DateTime.Now;
                Running = false;
                paused = false;
                silentPaused = translateNow = false;
                string summary = Summary();
                translatingPhase = false;
                string saved = SaveProgress();
                int left = InProgress;
                if (left > 0) endReason += " (" + left + " line(s) were still untranslated.)";
                SetStatus(endReason.Split('\n').Last().Trim());
                Log?.Invoke("Automation: " + endReason.Replace("\r\n", " ") + " " + summary + (saved != null ? " — saved to " + saved : ""));
                try { Finished?.Invoke(endReason + "\r\n\r\n" + summary + (saved != null ? "\r\n\r\nThe translation was saved to:\r\n" + saved : "")); } catch { }
            }
        }
    }
}
