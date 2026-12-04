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
        public int Seen, NameLike;      // outputs, and how many looked like a character name
        public readonly HashSet<string> Distinct = new HashSet<string>(StringComparer.Ordinal);
        public bool IsNameThread;       // the game's name box (found from what it sends)
        public bool StaticEmbed;        // replaced in the game as static text (menus, settings…), not dialogue
        public int EmbedSeen, EmbedDialogue;   // texts the game asked to replace, and how many read like dialogue

        /// <summary>A replaceable thread that sends labels (menus, choices) rather than dialogue.</summary>
        public bool SendsLabels => EmbedSeen > 0 && EmbedDialogue * 2 < EmbedSeen;
    }

    /// <summary>Something a text thread sent, kept for a few seconds (choice menus are matched against it).</summary>
    public sealed class RecentOutput { public DateTime At; public string Text; public string Thread; public bool Name, Dialogue; }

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

        /// <summary>The game's name box showed this name (from a thread that only ever sends names).</summary>
        public event Action<string> SpeakerSeen;

        readonly List<RecentOutput> recent = new List<RecentOutput>();

        void Remember(HookThread t, string text, bool name)
        {
            lock (recent)
            {
                // the thread that carries the dialogue (ticked, and mostly sentences) never holds choice texts
                bool dialogue = t.Selected && !t.SendsLabels && !(t.Seen > 0 && t.NameLike * 2 >= t.Seen) && !TextClean.LooksStatic(text);
                recent.Add(new RecentOutput { At = DateTime.Now, Text = text, Thread = t.Tp.ToString(), Name = name, Dialogue = dialogue });
                if (recent.Count > 60) recent.RemoveAt(0);
            }
        }

        /// <summary>
        /// The texts of a choice menu with <paramref name="count"/> options, if the hook sent them: the last
        /// <paramref name="count"/> short, sentence-less texts one thread sent within a few seconds. Null when unknown.
        /// </summary>
        public List<string> ChoiceTexts(int count, IList<float> widths = null)
        {
            if (count < 2) return null;
            List<RecentOutput> items;
            lock (recent) items = recent.Where(r => !r.Name && (DateTime.Now - r.At).TotalSeconds < 20).ToList();
            var separate = SeparateChoiceTexts(items, count);
            if (separate != null && FitsWidths(separate, widths)) return separate;

            // Hooks often send all the options in one go (勇気を出して…臨む今日はやめておく). Japanese characters are all
            // about as wide, so the options' widths on screen tell where one ends and the next begins.
            if (widths == null || widths.Count != count || widths.Sum() <= 0) return null;
            for (int i = items.Count - 1; i >= 0; i--)
            {
                if (items[i].Dialogue || (DateTime.Now - items[i].At).TotalSeconds > 8) continue;
                string t = items[i].Text.Trim();
                if (t.Length < count * 2 || t.Length > 160 || t.IndexOfAny("。！？「」『』\n".ToCharArray()) >= 0) continue;
                var parts = SplitByWidths(t, widths);
                if (parts != null) return parts;
            }
            return null;
        }

        // Separate texts must look like the options on screen: none holding another (the hook may also send all of
        // them joined), and each about as long as its option is wide (Japanese characters are all about as wide).
        static bool FitsWidths(List<string> texts, IList<float> widths)
        {
            for (int i = 0; i < texts.Count; i++)
                for (int j = 0; j < texts.Count; j++)
                    if (i != j && TranslationProject.Normalize(texts[i]).Contains(TranslationProject.Normalize(texts[j]))) return false;
            if (widths == null || widths.Count != texts.Count) return true;
            float perChar = widths.Sum() / Math.Max(1, texts.Sum(t => t.Length));
            for (int i = 0; i < texts.Count; i++)
            {
                float expected = texts[i].Length * perChar;
                if (expected < widths[i] * 0.7f || expected > widths[i] * 1.4f) return false;
            }
            return true;
        }

        static List<string> SplitByWidths(string text, IList<float> widths)
        {
            float total = widths.Sum();
            var parts = new List<string>();
            int at = 0;
            float acc = 0;
            for (int i = 0; i < widths.Count; i++)
            {
                acc += widths[i];
                int end = i == widths.Count - 1 ? text.Length : (int)Math.Round(text.Length * acc / total);
                end = Math.Max(at + 1, Math.Min(text.Length - (widths.Count - 1 - i), end));
                if (end <= at) return null;
                parts.Add(text.Substring(at, end - at).Trim());
                at = end;
            }
            return parts.All(p => p.Length > 0) ? parts : null;
        }

        static List<string> SeparateChoiceTexts(List<RecentOutput> items, int count)
        {
            foreach (var g in items.GroupBy(r => r.Thread))
            {
                var texts = new List<RecentOutput>();
                foreach (var r in g)
                {
                    if (!TextClean.LooksStatic(r.Text)) { texts.Clear(); continue; }
                    if (texts.Count > 0 && texts[texts.Count - 1].Text == r.Text) continue;   // drawn twice
                    texts.Add(r);
                }
                if (texts.Count < count) continue;
                var last = texts.Skip(texts.Count - count).ToList();
                if ((last[last.Count - 1].At - last[0].At).TotalSeconds > 4) continue;
                if (last.Select(x => x.Text).Distinct().Count() != count) continue;
                return last.Select(x => x.Text).ToList();
            }
            return null;
        }

        // Labels replaced in the game (menus, choices): the overlay doesn't need to cover those.
        readonly Dictionary<string, DateTime> replaced = new Dictionary<string, DateTime>(StringComparer.Ordinal);

        public bool ReplacedInGame(string text)
        {
            lock (replaced)
            {
                DateTime at;
                return replaced.TryGetValue((text ?? "").Trim(), out at) && (DateTime.Now - at).TotalSeconds < 60;
            }
        }

        void NoteReplaced(string text)
        {
            lock (replaced)
            {
                replaced[(text ?? "").Trim()] = DateTime.Now;
                if (replaced.Count > 300)
                    foreach (var k in replaced.Where(kv => (DateTime.Now - kv.Value).TotalMinutes > 5).Select(kv => kv.Key).ToList()) replaced.Remove(k);
            }
        }

        // Waiting for labels the first time is limited, so a menu full of them can't hold the game up for long.
        readonly Queue<DateTime> labelWaits = new Queue<DateTime>();

        bool MayWaitForLabel()
        {
            lock (labelWaits)
            {
                while (labelWaits.Count > 0 && (DateTime.Now - labelWaits.Peek()).TotalSeconds > 20) labelWaits.Dequeue();
                if (labelWaits.Count >= 6) return false;
                labelWaits.Enqueue(DateTime.Now);
                return true;
            }
        }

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
            else if (embeddable && settings().StaticText)
            {
                // Static text: menus, settings, save panels… replaced in the game too (dialogue threads are picked as usual).
                t.StaticEmbed = true;
                luna.UseEmbed(tp, true);
            }
            Log?.Invoke("New text thread: " + name + "  " + code + (embeddable ? "  [can replace in game]" : "") + (t.Selected ? "  → translating" : ""));
            ThreadChanged?.Invoke(t);
        }

        /// <summary>"Translate static text" changed: lets the game's other replaceable threads through (or stops them).</summary>
        public void ApplyStaticText()
        {
            bool on = settings().StaticText;
            foreach (var t in Threads())
            {
                if (!t.Embeddable || t.Selected) continue;
                if (on && !t.StaticEmbed) { t.StaticEmbed = true; luna.UseEmbed(t.Tp, true); }
                else if (!on && t.StaticEmbed) { t.StaticEmbed = false; luna.UseEmbed(t.Tp, false); }
            }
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

            // Hooks that catch the drawing of text often send it several times over (「「真真…, 愛実愛実…).
            if (!t.Embeddable) text = TextClean.CollapseChars(text);
            string whole = TextClean.Collapse(text);
            if (!TextClean.LooksLikeName(whole))
            {
                string tail = TextClean.LastRepeated(whole);   // two names drawn in quick succession: the last one shows
                if (tail != null && TextClean.LooksLikeName(tail)) whole = tail;
            }

            // A thread that only ever sends short names is the game's name box.
            t.Seen++;
            if (TextClean.LooksLikeName(whole)) t.NameLike++;
            if (t.Distinct.Count < 200) t.Distinct.Add(whole);
            // ...and the same few names come back again and again (choice texts look short too, but each is new).
            bool nameThread = !t.Embeddable && t.Seen >= 3 && t.NameLike * 10 >= t.Seen * 7 && t.Distinct.Count * 10 <= t.Seen * 7;
            if (nameThread != t.IsNameThread)
            {
                t.IsNameThread = nameThread;
                if (nameThread) Log?.Invoke("Thread " + t.Name + " " + t.Code + " looks like the game's name box (it only sends names).");
            }
            ThreadChanged?.Invoke(t);
            Remember(t, t.IsNameThread ? whole : text, t.IsNameThread);
            if (t.IsNameThread)
            {
                if (TextClean.LooksLikeName(whole))
                {
                    IsNameLine(whole);          // keeps the speaker in the AI's context when the name is in the list
                    SpeakerSeen?.Invoke(whole);
                }
                return;                         // never dialogue
            }

            // Embeddable threads are answered through OnEmbedRequested. Others are translated for this window only.
            if (t.Selected && !t.Embeddable && IsNameLine(text)) return; // a name from the player's list: nothing to translate
            if (!TextClean.HasJapanese(text)) return;                    // track numbers, symbols… nothing to translate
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

        /// <summary>The line is only a character name from the player's list (the game's name box).</summary>
        bool IsNameLine(string text)
        {
            string name;
            var p = project;
            if (p == null || !p.NameList.TryNameLine(text, out name)) return false;
            translator.NoteName(text, name);
            return true;
        }

        void OnEmbedRequested(string text, ThreadParam tp)
        {
            HookThread thread;
            bool labelThread = false;
            lock (sync) threads.TryGetValue(tp, out thread);
            if (thread != null)
            {
                Remember(thread, text, false);
                labelThread = thread.SendsLabels;   // decided by what it sent before (a long menu text mustn't tip it)
                thread.EmbedSeen++;
                if (!TextClean.LooksStatic(text) && TextClean.HasJapanese(text)) thread.EmbedDialogue++;
            }

            // Labels — choices drawn by their own hook, menus, settings, save panels: translated in the game in every
            // mode (Overlay included), never shown as dialogue. A label that was translated before shows at once; a new
            // one waits for its translation (a choice menu pauses a moment the first time), but only for a few labels
            // at a time, so a big menu is never held up: the rest are translated in the background for next time.
            // A thread that sends labels sends only labels (a music room's track list too), however long the text.
            bool labels = thread != null && TextClean.HasJapanese(text) &&
                          ((thread.StaticEmbed && !thread.Selected) || (thread.Selected && (labelThread || (thread.EmbedSeen == 1 && TextClean.LooksStatic(text)))));
            if (labels)
            {
                bool on = settings().StaticText || thread.Selected;
                string known;
                if (on && translator.TryCached(text, out known))
                {
                    NoteReplaced(text);
                    System.Threading.Tasks.Task.Run(() =>
                    {
                        try { luna.SubmitEmbed(tp, text, known); }
                        catch (Exception ex) { Log?.Invoke("Could not answer the game: " + ex.Message); }
                    });
                    return;
                }
                if (on && settings().UseClaude && MayWaitForLabel())
                {
                    translator.TranslateLabel(text).ContinueWith(task =>
                    {
                        string tl = "";
                        try { if (task.Result.Ok) tl = task.Result.Translation; } catch { }
                        if (tl.Length > 0) NoteReplaced(text);
                        try { luna.SubmitEmbed(tp, text, tl); }
                        catch (Exception ex) { Log?.Invoke("Could not answer the game: " + ex.Message); }
                    }, TaskScheduler.Default);
                    return;
                }
                System.Threading.Tasks.Task.Run(() =>
                {
                    try { luna.SubmitEmbed(tp, text, ""); }
                    catch (Exception ex) { Log?.Invoke("Could not answer the game: " + ex.Message); }
                });
                if (on) translator.RequestStatic(text);
                return;
            }

            // Name box: swapped for the English name from the player's list at once, in every mode (no request, no
            // waiting), so names read in English even when the dialogue stays Japanese (overlay, "Change text" off).
            string name;
            var proj = project;
            if (proj != null && settings().ReplaceNames && proj.NameList.TryNameLine(text, out name))
            {
                translator.NoteName(text, name);
                System.Threading.Tasks.Task.Run(() =>
                {
                    try { luna.SubmitEmbed(tp, text, name); }
                    catch (Exception ex) { Log?.Invoke("Could not hand the name to the game: " + ex.Message); }
                });
                return;
            }

            // Not Japanese at all (track numbers, file names, symbols): not a line to translate or show.
            if (!TextClean.HasJapanese(text))
            {
                System.Threading.Tasks.Task.Run(() => { try { luna.SubmitEmbed(tp, text, ""); } catch { } });
                return;
            }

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
