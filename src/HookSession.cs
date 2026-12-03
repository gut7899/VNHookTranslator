using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace VNHook
{
    public sealed class HookThread
    {
        public ThreadParam Tp;
        public string Code = "";
        public string Name = "";
        public bool Embeddable;
        public bool Selected;
        public string LastText = "";
        public int Count;
    }

    /// <summary>
    /// Glue between LunaHost (the hook inside the game) and the TranslationService:
    /// keeps track of text threads, which ones are translated, and answers the game's
    /// "give me the translation for this line" requests.
    /// </summary>
    public sealed class HookSession
    {
        readonly LunaHost luna;
        readonly TranslationService translator;
        readonly Func<AppSettings> settings;
        readonly object sync = new object();
        readonly Dictionary<ThreadParam, HookThread> threads = new Dictionary<ThreadParam, HookThread>();
        TranslationProject project;

        public int Pid { get; private set; }
        public bool Connected { get; private set; }
        public string ExePath { get; private set; } = "";
        public string Engine { get; private set; } = "";

        /// <summary>Probe/testing aid: select every embeddable thread automatically.</summary>
        public bool SelectAllEmbeddable;

        // True while hooking a game that has no saved thread choice yet: LunaHook's dedicated
        // in-game ("Embed…") hooks are then ticked automatically as they show up.
        bool autoPick;

        public event Action<string> Log;
        public event Action<HookThread> ThreadChanged;
        public event Action<HookThread> ThreadGone;
        public event Action StateChanged;
        public event Action<HookThread, string> TextSeen;

        /// <summary>A line of game text that is being translated (in-game or window-only). Used by automation.</summary>
        public event Action<string> LineSeen;

        /// <summary>Set while automation clicks through the game.</summary>
        public volatile bool AutomationActive;

        /// <summary>Automation in read-only mode: the game keeps its own text and never waits for Claude.</summary>
        public volatile bool ReadOnlyAutomation;

        /// <summary>Automation in collect mode: lines are only recorded (no Claude requests) and the game never waits.</summary>
        public volatile bool CollectOnly;

        public HookSession(LunaHost luna, TranslationService translator, Func<AppSettings> settings)
        {
            this.luna = luna;
            this.translator = translator;
            this.settings = settings;
            luna.Connected += OnConnected;
            luna.Disconnected += OnDisconnected;
            luna.ThreadCreated += OnThreadCreated;
            luna.ThreadRemoved += OnThreadRemoved;
            luna.Output += OnOutput;
            luna.HostInfo += OnHostInfo;
            luna.HookInserted += OnHookInserted;
            luna.EmbedRequested += OnEmbedRequested;
        }

        public TranslationProject Project
        {
            get { return project; }
            set { project = value; translator.Project = value; }
        }

        public bool IsAttached => Pid != 0;

        public HookThread[] Threads() { lock (sync) return threads.Values.ToArray(); }

        public string Attach(GameProcess g)
        {
            if (Pid != 0 && Pid != g.Pid) Detach();
            Pid = g.Pid;
            ExePath = g.ExePath;
            Engine = "";
            Connected = false;
            autoPick = project == null || project.Hooks.Count == 0;
            lock (sync) threads.Clear();
            translator.ClearRecent();
            StateChanged?.Invoke();
            Log?.Invoke("Injecting the text hook into " + g.ExeName + " (PID " + g.Pid + ", " + (g.Is32 ? "32" : "64") + "-bit)…");
            string err = luna.Attach(g.Pid, g.Is32);
            if (err != null)
            {
                Log?.Invoke(err);
                Pid = 0;
                StateChanged?.Invoke();
            }
            return err;
        }

        public void Detach()
        {
            int pid = Pid;
            if (pid == 0) return;
            try { luna.Detach((uint)pid); } catch (Exception ex) { Log?.Invoke("Detach: " + ex.Message); }
            Pid = 0;
            Connected = false;
            lock (sync) threads.Clear();
            Log?.Invoke("Detached from the game.");
            StateChanged?.Invoke();
        }

        public void ApplyDisplaySettings()
        {
            if (Pid == 0 || !Connected) return;
            try { luna.ApplyEmbedOptions((uint)Pid, settings().ToEmbedOptions()); }
            catch (Exception ex) { Log?.Invoke("Display settings: " + ex.Message); }
        }

        public void InsertHookCode(string code)
        {
            if (Pid == 0) { Log?.Invoke("Attach to the game first."); return; }
            luna.InsertHookCode((uint)Pid, code);
            Log?.Invoke("Inserted hook code " + code);
        }

        public void SetSelected(HookThread t, bool selected)
        {
            if (t.Selected == selected) return;
            autoPick = false; // the player is choosing by hand from now on
            t.Selected = selected;
            if (t.Embeddable) luna.UseEmbed(t.Tp, selected);
            luna.SyncThread(t.Tp, selected);
            project?.SetHook(t.Code, t.Tp, selected);
            Log?.Invoke((selected ? "Translating " : "Stopped translating ") + "thread " + t.Name + " " + t.Code +
                        (t.Embeddable ? " (replaced in game)" : " (shown in this window only — this hook can't replace text in the game)"));
            ThreadChanged?.Invoke(t);
        }

        // ------------------------------------------------------------------ LunaHost events

        void OnConnected(uint pid)
        {
            if (pid != Pid) return;
            Connected = true;
            Log?.Invoke("Hook connected to the game (PID " + pid + "). Advance the text once so the text threads show up.");
            ApplyDisplaySettings();
            translator.Prewarm();
            StateChanged?.Invoke();
        }

        void OnDisconnected(uint pid)
        {
            if (pid != Pid) return;
            Connected = false;
            Pid = 0;
            HookThread[] gone;
            lock (sync) { gone = threads.Values.ToArray(); threads.Clear(); }
            foreach (var t in gone) ThreadGone?.Invoke(t);
            Log?.Invoke("The game closed or the hook disconnected.");
            StateChanged?.Invoke();
        }

        void OnHostInfo(int type, string text)
        {
            if (type == 4) // engine type
            {
                Engine = text;
                Log?.Invoke("Engine detected: " + text);
                ApplyDisplaySettings();
                StateChanged?.Invoke();
                return;
            }
            string kind = type == 1 || type == 2 ? "Warning" : "Hook";
            Log?.Invoke("[" + kind + "] " + text);
        }

        void OnHookInserted(uint pid, ulong addr, string code)
        {
            var p = project;
            if (p == null) return;
            // Re-enable in-game replacement for hooks the player chose before, so even the first line gets translated.
            foreach (var h in p.Hooks.Where(h => h.Code == code))
                luna.UseEmbed(new ThreadParam { processId = pid, addr = addr, ctx = h.Ctx, ctx2 = h.Ctx2 }, true);
        }

        void OnThreadCreated(string code, string name, ThreadParam tp, bool embeddable)
        {
            var t = new HookThread { Tp = tp, Code = code, Name = name, Embeddable = embeddable };
            lock (sync) threads[tp] = t;

            var p = project;
            bool remembered = p != null && p.Hooks.Any(h => h.LooselyMatches(code, tp));
            bool auto = embeddable && (SelectAllEmbeddable || (autoPick && name.StartsWith("Embed", StringComparison.OrdinalIgnoreCase)));
            if (remembered || auto)
            {
                t.Selected = true;
                if (embeddable) luna.UseEmbed(tp, true);
                luna.SyncThread(tp, true);
                if (!remembered) p?.SetHook(code, tp, true);
            }
            Log?.Invoke("New text thread: " + name + "  " + code + (embeddable ? "  [can replace in game]" : "") + (t.Selected ? "  → translating" : ""));
            ThreadChanged?.Invoke(t);
        }

        void OnThreadRemoved(string code, string name, ThreadParam tp)
        {
            HookThread t;
            lock (sync)
            {
                if (!threads.TryGetValue(tp, out t)) return;
                threads.Remove(tp);
            }
            ThreadGone?.Invoke(t);
        }

        void OnOutput(string code, string name, ThreadParam tp, string text)
        {
            HookThread t;
            lock (sync) threads.TryGetValue(tp, out t);
            if (t == null) return;
            t.LastText = text;
            t.Count++;
            TextSeen?.Invoke(t, text);
            ThreadChanged?.Invoke(t);

            // Embeddable threads are answered through OnEmbedRequested. Others are translated for this window only.
            if (t.Selected && !t.Embeddable && !SkippingWithCtrl())
            {
                if (!(AutomationActive && CollectOnly)) translator.Request(text, "window");
                LineSeen?.Invoke(text);
            }
        }

        // ------------------------------------------------------------------ Ctrl = skip

        bool ctrlSkipLogged;

        /// <summary>
        /// True while the player holds Ctrl (the usual "skip text" key) and the option is on.
        /// Skipped lines are then not sent to Claude, and lines still waiting in the queue are dropped.
        /// </summary>
        bool SkippingWithCtrl()
        {
            // During automation every line must be translated, so a stray Ctrl press elsewhere must not skip lines.
            if (AutomationActive || !settings().PauseWhileCtrl || !Win32.IsCtrlDown())
            {
                ctrlSkipLogged = false;
                return false;
            }
            int dropped = translator.DropWaiting("skipped (Ctrl held)");
            if (!ctrlSkipLogged)
            {
                ctrlSkipLogged = true;
                Log?.Invoke("Ctrl is held — skipping: new lines stay in Japanese until you let go" + (dropped > 0 ? " (" + dropped + " queued line(s) dropped)." : "."));
            }
            return true;
        }

        void OnEmbedRequested(string text, ThreadParam tp)
        {
            if (SkippingWithCtrl())
            {
                // Answer at once so the game never waits while skipping: known lines stay translated, new ones show as-is.
                string cached;
                string tl = translator.TryCached(text, out cached) ? TranslationService.Wrap(cached, settings().WrapChars) : "";
                System.Threading.Tasks.Task.Run(() =>
                {
                    try { luna.SubmitEmbed(tp, text, tl); }
                    catch (Exception ex) { Log?.Invoke("Could not hand the translation to the game: " + ex.Message); }
                });
                return;
            }

            bool collect = AutomationActive && CollectOnly;
            if (collect || !settings().ReplaceInGame || settings().OverlayMode || (AutomationActive && ReadOnlyAutomation))
            {
                // "Change text in game" is off, overlay mode, or read-only / collect automation: let the game show its own text
                // right away (no waiting, no lag) and translate the line in the background (or just record it).
                System.Threading.Tasks.Task.Run(() =>
                {
                    try { luna.SubmitEmbed(tp, text, ""); }
                    catch (Exception ex) { Log?.Invoke("Could not answer the game: " + ex.Message); }
                });
                if (!collect) translator.Request(text, "game");
                LineSeen?.Invoke(text);
                return;
            }

            var pending = translator.Request(text, "game");
            LineSeen?.Invoke(text); // after queueing, so automation sees the translation already in progress
            pending.ContinueWith(task =>
            {
                string tl = "";
                try
                {
                    var r = task.Result;
                    if (r.Ok) tl = TranslationService.Wrap(r.Translation, settings().WrapChars);
                }
                catch { }
                try { luna.SubmitEmbed(tp, text, tl); }
                catch (Exception ex) { Log?.Invoke("Could not hand the translation to the game: " + ex.Message); }
            }, TaskScheduler.Default);
        }
    }
}
