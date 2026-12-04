using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace VNHook
{
    public sealed partial class MainForm : Form
    {
        const string Version = "1.0.4";
        static readonly string[] Models = { "claude-haiku-5-5", "claude-sonnet-5-5", "claude-opus-5-5", "claude-fable-5-2" };
        static readonly string[] Efforts = { "default", "low", "medium", "high", "xhigh", "max" };
        static readonly string[] DisplayModes = { "Translation only", "Original + translation", "Translation + original", "Original only (no replacement)", "Overlay (drawn over the game window)" };
        static readonly string[] AutoModes =
        {
            "Translate in the game as it plays",
            "Read-only: translate in the background",
            "Collect first, translate at the end (fastest)",
            "Read silently without playing (you play)",
        };
        static readonly string[] AutoChoices = { "the top option", "the bottom option", "a random option", "a new route each run (logged)" };
        // --tab=N keeps the numbering of the old tab strip.
        static readonly string[] Pages = { "live", "engine", "translator", "ingame", "translations", "hooks", "log", "automation", "learn" };

        readonly AppSettings S;
        readonly LunaHost luna = new LunaHost();
        readonly TranslationService translator;
        readonly HookSession session;
        readonly AutoPlayer auto;
        readonly Timer timer = new Timer { Interval = 1000 };
        TranslationProject project;
        string lunaError;
        bool settingsDirty, prewarmPending, attaching, closing, closeConfirmed, notesFocused;
        int ticks;
        DateTime lastAutoAttach = DateTime.MinValue;
        readonly HashSet<int> autoAttachFailed = new HashSet<int>();
        string startPage;

        // games
        List<GameProcess> games = new List<GameProcess>();
        GameProcess selectedGame;

        // live lines (oldest first), log, usage, login
        readonly List<LiveLine> liveOrder = new List<LiveLine>();
        readonly Dictionary<LiveLine, int> liveIds = new Dictionary<LiveLine, int>();
        int nextLiveId = 1;
        LiveLine current;
        readonly List<string> logLines = new List<string>();
        string usageText = "", loginText = "Checking…", loginKind = "busy";

        // translations table (filtered snapshot the page scrolls through)
        List<LineEntry> rows = new List<LineEntry>();
        TranslationProject rowsProject, sentProject;
        int rowsVersion = -1, sentVersion = -2, rowsSerial;
        string rowsFilter;

        // automation
        bool muteOn, hideOn;
        DimOverlay overlay;
        volatile IntPtr gameHwnd;
        int mutedPid;
        string lastState, lastAuto, lastQueue;

        public MainForm()
        {
            S = AppSettings.Load();
            translator = new TranslationService(() => S);
            session = new HookSession(luna, translator, () => S);
            auto = new AutoPlayer(session, translator, () => S);

            Text = "VN Hook Translator";
            BackColor = WindowBack;
            try
            {
                using (var s = typeof(MainForm).Assembly.GetManifestResourceStream("VNHook.app.ico"))
                    if (s != null) Icon = new Icon(s);
            }
            catch { }
            AutoScaleMode = AutoScaleMode.None;
            StartPosition = FormStartPosition.Manual;
            float scale;
            using (var g = Graphics.FromHwnd(IntPtr.Zero)) scale = g.DpiX / 96f;
            MinimumSize = new Size((int)(940 * scale), (int)(620 * scale));
            var area = Screen.PrimaryScreen.WorkingArea;
            Size = new Size(Math.Min(Math.Max(S.WinW, MinimumSize.Width), area.Width), Math.Min(Math.Max(S.WinH, MinimumSize.Height), area.Height));
            Location = S.WinX >= 0 && S.WinY >= 0 && SystemInformation.VirtualScreen.Contains(new Point(S.WinX + 50, S.WinY + 20))
                ? new Point(S.WinX, S.WinY)
                : new Point(area.Left + (area.Width - Width) / 2, area.Top + (area.Height - Height) / 2);

            foreach (var a in Environment.GetCommandLineArgs())
                if (a.StartsWith("--tab="))
                {
                    int i;
                    string v = a.Substring(6);
                    startPage = int.TryParse(v, out i) && i >= 0 && i < Pages.Length ? Pages[i] : Pages.Contains(v) ? v : null;
                }

            CreateWebView();

            translator.LineChanged += l => Ui(() => ShowLive(l));
            translator.Log += m => Ui(() => AppendLog(m));
            translator.Usage += u => Ui(() => ShowUsage(u));
            session.Log += m => Ui(() => AppendLog(m));
            session.StateChanged += () => Ui(UpdateState);
            session.ThreadChanged += QueueThreadUpdate;
            session.ThreadGone += t => Ui(() => RemoveThread(t));
            session.LineSeen += text => { finder?.NoteLine(text); Ui(() => OnDialogueLine(text)); };
            session.SpeakerSeen += name => Ui(() => OnSpeaker(name));
            auto.Exclusions = () => new RectangleF?[] { finder?.Found, finder?.FoundName };
            auto.Log += m => Ui(() => AppendLog(m));
            auto.Changed += () => Ui(UpdateAutomationUi);
            auto.Finished += msg => Ui(() => OnAutomationFinished(msg));
            RemoteCommand.Listen(cmd => Ui(() => HandleRemote(cmd)));

            try { luna.Start(); }
            catch (Exception ex) { lunaError = ex.Message; AppendLog("Text hook unavailable: " + ex.Message); }

            timer.Tick += (s, e) => OnTick();
            timer.Start();
            Shown += (s, e) =>
            {
                InitWebView();
                RefreshGames(true);
                CheckLoginAsync();
                CheckForUpdate();
            };
            FormClosing += OnClosing;
        }

        // =================================================================== page <-> program

        /// <summary>Everything the page needs, sent when it has loaded (and again if it reloads).</summary>
        void PushAll()
        {
            Send("init", new Dictionary<string, object>
            {
                ["settings"] = SettingsDict(),
                ["models"] = Models.Cast<object>().ToList(),
                ["efforts"] = Efforts.Cast<object>().ToList(),
                ["displayModes"] = DisplayModes.Cast<object>().ToList(),
                ["overlayPositions"] = TextOverlay.PositionNames.Cast<object>().ToList(),
                ["overlayColors"] = TextOverlay.ColorNames.Cast<object>().ToList(),
                ["overlayAligns"] = TextOverlay.AlignNames.Cast<object>().ToList(),
                ["engines"] = Engines.Names.Cast<object>().ToList(),
                ["engineShort"] = Enumerable.Range(0, Engines.Names.Length).Select(i => (object)Engines.ShortName((EngineKind)i)).ToList(),
                ["presets"] = Engines.Presets.Select(p => (object)new Dictionary<string, object>
                {
                    ["name"] = p.Name, ["help"] = p.Help ?? "", ["keyHint"] = p.KeyHint ?? "", ["local"] = p.Local,
                }).ToList(),
                ["autoModes"] = AutoModes.Cast<object>().ToList(),
                ["choices"] = AutoChoices.Cast<object>().ToList(),
                ["version"] = Version,
                ["page"] = startPage ?? "",
                ["max"] = WindowState == FormWindowState.Maximized,
                ["nativeDrag"] = nativeDrag,
            });
            startPage = null;
            lastState = lastAuto = lastQueue = null;
            SendGames();
            UpdateState();
            UpdateAutomationUi();
            SendQueue();
            SendLogin();
            if (usageText.Length > 0) Send("usage", usageText);
            SendNotes();
            SendOverlayStatus();
            SendRoutes();
            SendLearnInfo();
            Send("threadsReset", session.Threads().Select(ThreadDict).Cast<object>().ToList());
            Send("liveReset", liveOrder.Select(LiveDict).Cast<object>().ToList());
            Send("logReset", logLines.Cast<object>().ToList());
            Send("spoiler", hideOn);
            sentProject = null;
            sentVersion = -2;
            SendRowsVersion();
        }

        void HandleCommand(string cmd, Dictionary<string, object> d, int id)
        {
            switch (cmd)
            {
                case "set": SetSetting(d.Str("key"), d.ContainsKey("value") ? d["value"] : null); break;
                case "win": WindowCommand(d.Str("what"), d); break;
                case "dialog": DialogClosed((int)d.Num("id", 0), (int)d.Num("button", -1)); break;
                case "url": OpenUrl(d.Str("url")); break;

                case "games.refresh": RefreshGames(false); break;
                case "games.select": SelectGame((int)d.Num("pid", 0)); break;
                case "hook.attach": AttachSelected(); break;
                case "hook.detach": session.Detach(); break;
                case "hook.code":
                    string code = (d.Str("code") ?? "").Trim();
                    if (code.Length > 0) session.InsertHookCode(code);
                    break;
                case "thread.select":
                    string key = d.Str("key");
                    var t = session.Threads().FirstOrDefault(x => ThreadKey(x) == key);
                    if (t != null) session.SetSelected(t, d.Bool("selected", false));
                    break;

                case "login.check": CheckLoginAsync(); break;
                case "login.open": OpenLogin(); break;
                case "claude.browse": BrowseClaude(); break;
                case "engine.test": TestEngine(d.Bool("fallback", false), d.Str("text") ?? ""); break;
                case "llm.preset": OnPresetChanged(d.Str("name")); break;
                case "llm.models": FetchModels(id); break;
                case "font.pick": PickFont(); break;

                case "notes.set":
                    if (project != null) project.Context = d.Str("text") ?? "";
                    break;
                case "names.set":
                    if (project != null) project.Names = d.Str("text") ?? "";
                    break;
                case "routes.clear":
                    if (project != null) { project.ClearRoutes(); AppendLog("Route log cleared: the next run starts again from option 1."); }
                    SendRoutes();
                    break;
                case "overlay.refind":
                    if (project != null) project.TextBoxArea = "";
                    if (finder != null) { finder.Reset(true); AppendLog("Overlay: looking for the game's text box again — advance a few lines."); }
                    textOverlay?.ReloadSettings();
                    SendOverlayStatus();
                    break;
                case "notes.focus":
                    notesFocused = d.Bool("on", false);
                    if (!notesFocused) prewarmPending = true;
                    break;

                case "rows": QueryRows(id, d); break;
                case "rows.edit": EditRow(d); break;
                case "rows.delete": DeleteRows(d); break;
                case "rows.retranslate": RetranslateRows(d); break;
                case "json.import": ImportJson(); break;
                case "json.export": ExportJson(); break;
                case "folder.open": OpenDataFolder(); break;

                case "auto.start": StartAutomation(); break;
                case "auto.pause": if (auto.Paused) auto.Resume(); else auto.Pause(); break;
                case "auto.stop": auto.Stop(); break;
                case "auto.collected": StartTranslateCollected(); break;
                case "auto.browse": BrowseAutoSave(); break;
                case "auto.mute": muteOn = d.Bool("on", false); ApplyMute(); UpdateAutomationUi(); break;
                case "auto.hide": hideOn = d.Bool("on", false); ApplyHide(); break;

                case "learn.analyze": LearnAnalyze(id, d); break;
                case "learn.explain": LearnExplain(id, d); break;
                case "debug.shot":     // testing: the overlay box and the word card as drawn, saved to <path>-box.png / -card.png
                {
                    string path = d.Str("path") ?? "";
                    var saved = new List<object>();
                    try { if (path.Length > 0 && textOverlay != null && !textOverlay.IsDisposed && textOverlay.SaveFrame(path + "-box.png")) saved.Add("box"); } catch (Exception ex) { saved.Add("box error: " + ex.Message); }
                    try { if (path.Length > 0 && wordCard != null && !wordCard.IsDisposed && wordCard.SaveFrame(path + "-card.png")) saved.Add("card"); } catch (Exception ex) { saved.Add("card error: " + ex.Message); }
                    Reply(id, saved);
                    break;
                }
                case "debug.cursor":   // testing: where the overlay takes the mouse to be (no x: the real mouse again)
                    TextOverlay.FakeCursor = d.ContainsKey("x") ? new Point((int)d.Num("x", 0), (int)d.Num("y", 0)) : (Point?)null;
                    break;

                case "log.clear": logLines.Clear(); Send("logReset", new List<object>()); break;
                case "uiError": AppendLog("Interface error: " + d.Str("text")); break;
            }
        }

        void Ui(Action a)
        {
            if (IsDisposed || !IsHandleCreated) return;
            try { BeginInvoke(a); } catch (InvalidOperationException) { }
        }

        // =================================================================== settings

        // Fields the page may change, with the limits the old number boxes had.
        static readonly HashSet<string> Settable = new HashSet<string>
        {
            "Model", "Effort", "TargetLanguage", "UseClaude", "ContextLines", "MaxParallel", "ClaudePath",
            "Engine", "FallbackEngine", "LlmUrl", "LlmKey", "LlmModel", "LlmTemperature", "DeepLKey", "MsKey", "MsRegion",
            "DisplayMode", "EmbedWaitSec", "WrapChars", "GameFont", "ScaleFont", "FontScale", "PauseWhileCtrl", "ReplaceInGame",
            "AutoDelaySec", "AutoChoice", "AutoEndAfterSec", "AutoWaitForLimit", "AutoSavePath", "HideDimness", "AutoMode",
            "AutoCollectDelaySec", "AutoBatchSize", "AutoAttach",
            "OverlayPosition", "OverlayOffset", "OverlayWidth", "OverlayFontSize", "OverlayFont", "OverlayColor", "OverlayBgOpacity",
            "OverlayShowOriginal", "OverlayOutline", "OverlayAutoPlace", "OverlayBlur", "ReplaceNames", "OverlayAlign",
            "OverlayTextSpeed", "OverlayAnimate",
            "AutoUseCtrl",
            "LearnFurigana", "LearnColors", "LearnMeanings", "LearnAuto", "LearnHideTl", "LearnInGame",
        };

        static readonly Dictionary<string, double[]> Limits = new Dictionary<string, double[]>
        {
            ["ContextLines"] = new double[] { 0, 50 }, ["MaxParallel"] = new double[] { 1, 6 }, ["LlmTemperature"] = new double[] { 0, 2 },
            ["EmbedWaitSec"] = new double[] { 0.5, 30 }, ["WrapChars"] = new double[] { 0, 200 }, ["FontScale"] = new double[] { 0.5, 2 },
            ["AutoDelaySec"] = new double[] { 0.05, 10 }, ["AutoChoice"] = new double[] { 0, 3 }, ["AutoEndAfterSec"] = new double[] { 30, 3600 },
            ["AutoMode"] = new double[] { 0, 3 }, ["AutoCollectDelaySec"] = new double[] { 0.03, 5 }, ["AutoBatchSize"] = new double[] { 5, 100 },
            ["DisplayMode"] = new double[] { 0, 4 }, ["Engine"] = new double[] { 0, 4 }, ["FallbackEngine"] = new double[] { -1, 4 },
            ["HideDimness"] = new double[] { 0, 1 },
            ["OverlayPosition"] = new double[] { 0, 2 }, ["OverlayOffset"] = new double[] { 0, 45 }, ["OverlayWidth"] = new double[] { 20, 100 },
            ["OverlayFontSize"] = new double[] { 8, 96 }, ["OverlayColor"] = new double[] { 0, 5 }, ["OverlayBgOpacity"] = new double[] { 0, 1 },
            ["OverlayAlign"] = new double[] { 0, 2 }, ["OverlayTextSpeed"] = new double[] { 0, 300 },
        };

        Dictionary<string, object> SettingsDict()
        {
            var d = new Dictionary<string, object>();
            foreach (var f in typeof(AppSettings).GetFields())
                if (Settable.Contains(f.Name) || f.Name == "LlmPreset") d[f.Name] = f.GetValue(S);
            if (!Efforts.Contains(S.Effort)) d["Effort"] = "default";
            return d;
        }

        void PushSettings(params string[] keys)
        {
            var d = new Dictionary<string, object>();
            foreach (var k in keys) d[k] = typeof(AppSettings).GetField(k).GetValue(S);
            Send("settings", d);
        }

        void SetSetting(string key, object value)
        {
            if (key == null || !Settable.Contains(key)) return;
            var f = typeof(AppSettings).GetField(key);
            object v;
            try
            {
                if (f.FieldType == typeof(string)) v = (value as string ?? "").Trim();
                else if (f.FieldType == typeof(bool)) v = value is bool && (bool)value;
                else
                {
                    double x = Convert.ToDouble(value, CultureInfo.InvariantCulture);
                    double[] lim;
                    if (Limits.TryGetValue(key, out lim)) x = Math.Max(lim[0], Math.Min(lim[1], x));
                    v = f.FieldType == typeof(int) ? (object)(int)Math.Round(x) : Math.Round(x, 3);
                }
            }
            catch { return; }
            if (Equals(f.GetValue(S), v)) return;
            f.SetValue(S, v);
            settingsDirty = true;

            switch (key)
            {
                case "Model": case "Effort": case "TargetLanguage": case "UseClaude":
                case "Engine": case "FallbackEngine":
                    prewarmPending = true;   // the warm Claude process is restarted a moment after typing stops
                    if (key == "Engine" || key == "FallbackEngine") SendLearnInfo();
                    break;
                case "LlmUrl": case "LlmKey": case "LlmModel":
                    StoreLlmProfile();
                    break;
                case "DisplayMode": case "EmbedWaitSec": case "ScaleFont": case "FontScale": case "GameFont":
                    session.ApplyDisplaySettings();
                    if (key == "DisplayMode")
                    {
                        UpdateTextOverlay();
                        if (S.OverlayMode) AppendLog("Overlay mode: the game keeps its own text and never waits; translations are drawn over the game window.");
                    }
                    break;
                case "OverlayPosition": case "OverlayOffset": case "OverlayWidth": case "OverlayFontSize": case "OverlayFont":
                case "OverlayColor": case "OverlayBgOpacity": case "OverlayShowOriginal": case "OverlayOutline":
                case "OverlayBlur": case "OverlayAlign": case "OverlayTextSpeed": case "OverlayAnimate":
                    if (textOverlay != null && !textOverlay.IsDisposed) textOverlay.ReloadSettings();
                    nameTag?.ReloadSettings();
                    foreach (var c in choiceLabels) c?.ReloadSettings();
                    break;
                case "OverlayAutoPlace":
                    UpdateTextOverlay();
                    if (textOverlay != null && !textOverlay.IsDisposed) textOverlay.ReloadSettings();
                    SendOverlayStatus();
                    break;
                case "ReplaceNames":
                    AppendLog(S.ReplaceNames ? "Names from the name list replace the game's name box in every mode."
                                             : "Names from the name list only replace the name box when the game's text is replaced too.");
                    break;
                case "ReplaceInGame":
                    AppendLog(S.ReplaceInGame ? "Changing text in the game: on."
                                              : "Changing text in the game: off — the game shows its own text; translations continue in the background.");
                    UpdateState();
                    break;
                case "AutoAttach":
                    UpdateState();
                    break;
                case "LearnFurigana": case "LearnColors": case "LearnHideTl": case "LearnInGame": case "LearnMeanings":
                    if (textOverlay != null && !textOverlay.IsDisposed) textOverlay.ReloadSettings();
                    if (!S.LearnInGame) wordCard?.HideCard();
                    else if (cardIndex >= 0) ShowCard();
                    break;
                case "HideDimness":
                    if (overlay != null && !overlay.IsDisposed) overlay.Dimness = S.HideDimness;
                    break;
                case "AutoMode":
                    UpdateAutomationUi();
                    break;
            }
        }

        // Each preset remembers its own address, key and model, so switching back and forth doesn't lose a key.
        Dictionary<string, object> LlmProfiles()
        {
            try { return string.IsNullOrWhiteSpace(S.LlmProfiles) ? new Dictionary<string, object>() : Json.ParseObject(S.LlmProfiles); }
            catch { return new Dictionary<string, object>(); }
        }

        void StoreLlmProfile()
        {
            var all = LlmProfiles();
            all[S.LlmPreset ?? ""] = new Dictionary<string, object> { ["url"] = S.LlmUrl ?? "", ["key"] = S.LlmKey ?? "", ["model"] = S.LlmModel ?? "" };
            S.LlmProfiles = Json.Serialize(all, false);
        }

        void OnPresetChanged(string name)
        {
            var preset = Engines.Preset(name);
            if (preset.Name == S.LlmPreset) return;
            StoreLlmProfile();
            var saved = LlmProfiles().Obj(preset.Name);
            S.LlmPreset = preset.Name;
            S.LlmUrl = saved?.Str("url") ?? preset.Url;
            S.LlmKey = saved?.Str("key") ?? "";
            S.LlmModel = saved?.Str("model") ?? preset.Model;
            if (S.LlmUrl.Length == 0) S.LlmUrl = preset.Url;
            settingsDirty = true;
            prewarmPending = true;
            PushSettings("LlmPreset", "LlmUrl", "LlmKey", "LlmModel");
        }

        async void FetchModels(int id)
        {
            string url = S.LlmUrl, key = S.LlmKey;
            try
            {
                var list = await Task.Run(() => Engines.ListModels(url, key));
                Reply(id, list.Cast<object>().ToList());
                if (list.Count == 0) Info("The service didn't list any models.");
                else AppendLog("Found " + list.Count + " model(s) at " + url + ".");
            }
            catch (Exception ex)
            {
                Reply(id, null);
                Info("Couldn't get the model list: " + ex.Message, "warn");
            }
        }

        async void TestEngine(bool fallback, string text)
        {
            int idx = fallback ? S.FallbackEngine : S.Engine;
            if (idx < 0) { SendTest("fail", "No fallback engine is selected."); return; }
            var e = (EngineKind)idx;
            text = text.Trim();
            if (text.Length == 0) return;
            SendTest("busy", "Translating with " + Engines.ShortName(e) + "…");
            var r = await translator.TestAsync(e, text);
            SendTest(r.Key ? "ok" : "fail", r.Key ? r.Value : Engines.ShortName(e) + " failed: " + r.Value);
        }

        void SendTest(string state, string text) => Send("engineTest", new Dictionary<string, object> { ["state"] = state, ["text"] = text });

        // =================================================================== games / hooking

        void SendGames()
        {
            Send("games", new Dictionary<string, object>
            {
                ["list"] = games.Select(g => (object)new Dictionary<string, object>
                {
                    ["pid"] = g.Pid, ["title"] = g.Title ?? "", ["exe"] = g.ExeName ?? "", ["is32"] = g.Is32, ["kirikiri"] = g.IsKirikiri,
                    ["saved"] = TranslationProject.ExistsFor(g.ExeName),
                }).ToList(),
                ["selected"] = selectedGame?.Pid ?? 0,
            });
        }

        void RefreshGames(bool autoSelect)
        {
            var prev = selectedGame;
            try { games = GameProcess.List(); } catch { games = new List<GameProcess>(); }

            GameProcess pick = null;
            if (session.IsAttached) pick = games.FirstOrDefault(g => g.Pid == session.Pid);
            if (pick == null && prev != null) pick = games.FirstOrDefault(g => g.Pid == prev.Pid);
            if (pick == null && autoSelect)
                pick = games.FirstOrDefault(g => string.Equals(g.ExeName, S.LastGameExe, StringComparison.OrdinalIgnoreCase))
                       ?? games.FirstOrDefault(g => g.IsKirikiri || TranslationProject.ExistsFor(g.ExeName));
            selectedGame = pick;
            SendGames();
            if (pick != null && (prev == null || prev.Pid != pick.Pid)) OnGameSelected();
            UpdateState();
        }

        void SelectGame(int pid)
        {
            var g = games.FirstOrDefault(x => x.Pid == pid);
            if (g == null || (selectedGame != null && selectedGame.Pid == pid)) return;
            selectedGame = g;
            SendGames();
            OnGameSelected();
        }

        void OnGameSelected()
        {
            var g = selectedGame;
            if (g == null || session.IsAttached) { UpdateState(); return; }
            LoadProject(g.ExeName, g.Title);
            UpdateState();
        }

        void AttachSelected()
        {
            var g = selectedGame;
            if (g == null) { Info("Start the game first, then pick it in the Game list."); return; }
            Attach(g, true);
        }

        async void Attach(GameProcess g, bool userInitiated)
        {
            if (attaching) return;
            if (lunaError != null)
            {
                if (userInitiated) Info("The text hook could not be loaded:\r\n\r\n" + lunaError, "error");
                return;
            }
            attaching = true;
            UpdateState();
            try
            {
                if (project == null || !string.Equals(project.GameExe, g.ExeName, StringComparison.OrdinalIgnoreCase))
                    LoadProject(g.ExeName, g.Title);
                session.Project = project;
                S.LastGameExe = g.ExeName;
                settingsDirty = true;
                string err = await Task.Run(() => session.Attach(g));
                if (err != null)
                {
                    autoAttachFailed.Add(g.Pid);
                    if (userInitiated) Info(err, "warn");
                }
                else if (userInitiated) Send("nav", "live");
            }
            catch (Exception ex)
            {
                autoAttachFailed.Add(g.Pid);
                AppendLog("Hooking failed: " + ex.Message);
                if (userInitiated) Info(ex.Message, "error");
            }
            finally
            {
                attaching = false;
                UpdateState();
            }
        }

        void UpdateState()
        {
            if (IsDisposed) return;
            var g = selectedGame;
            int selectedThreads = session.Threads().Count(t => t.Selected);
            string text, chip, kind;
            if (lunaError != null) { text = "Text hook unavailable: " + lunaError; chip = "Hook unavailable"; kind = "error"; }
            else if (attaching) { text = "Injecting the hook…"; chip = "Hooking…"; kind = "busy"; }
            else if (session.IsAttached && session.Connected)
            {
                text = "Hooked" + (string.IsNullOrEmpty(session.Engine) ? "" : " · engine: " + session.Engine) +
                       " · " + selectedThreads + " thread(s) translated" + (S.ReplaceInGame ? "" : " · game text unchanged");
                chip = "Hooked";
                kind = "ok";
            }
            else if (session.IsAttached) { text = "Waiting for the hook to connect…"; chip = "Connecting…"; kind = "busy"; }
            else if (g != null)
            {
                text = "Not hooked. Press “Hook game”" + (S.AutoAttach ? " (after that it hooks automatically whenever the game starts)" : "") + ".";
                chip = "Not hooked";
                kind = "idle";
            }
            else if (games.Count > 0) { text = "Pick the game in the list (start it first if it isn't running, then press ↻)."; chip = "No game"; kind = "idle"; }
            else { text = "No game window found. Start the game, then press ↻."; chip = "No game"; kind = "idle"; }

            object proj = null;
            if (project != null)
                proj = new Dictionary<string, object>
                {
                    ["name"] = string.IsNullOrEmpty(project.GameTitle) ? project.GameExe : project.GameTitle,
                    ["exe"] = project.GameExe ?? "",
                    ["translated"] = project.TranslatedCount,
                    ["total"] = project.Count,
                    ["file"] = project.FilePath ?? "",
                };
            var st = new Dictionary<string, object>
            {
                ["text"] = text, ["chip"] = chip, ["kind"] = kind,
                ["attached"] = session.IsAttached, ["connected"] = session.Connected, ["attaching"] = attaching,
                ["canAttach"] = !attaching && g != null && (!session.IsAttached || session.Pid != g.Pid),
                ["canDetach"] = session.IsAttached,
                ["pid"] = session.Pid, ["engine"] = session.Engine ?? "", ["threads"] = selectedThreads,
                ["project"] = proj,
            };
            string json = Json.Serialize(st, false);
            if (json == lastState) return;
            lastState = json;
            Send("state", st);
        }

        void SendQueue()
        {
            int running = translator.Running, waiting = translator.Waiting;
            string q = running + waiting > 0 ? "translating " + running + (waiting > 0 ? ", " + waiting + " waiting" : "") : "idle";
            if (q == lastQueue) return;
            lastQueue = q;
            Send("queue", new Dictionary<string, object> { ["text"] = q, ["busy"] = running + waiting > 0 });
        }

        // =================================================================== project

        void LoadProject(string exeName, string title)
        {
            if (project != null && string.Equals(project.GameExe, exeName, StringComparison.OrdinalIgnoreCase)) return;
            SaveProject();
            try { project = TranslationProject.LoadOrCreate(exeName, title); }
            catch (Exception ex)
            {
                AppendLog("Could not read the translation file: " + ex.Message);
                Info("The translation file for this game could not be read:\r\n" + ex.Message +
                     "\r\n\r\nA new empty one will be used; the old file is left untouched.", "warn");
                project = new TranslationProject { GameExe = exeName, GameTitle = title, FilePath = TranslationProject.PathFor(exeName) + ".new.json" };
            }
            session.Project = project;
            StopFinder();   // restarted for this game's text box on the next tick
            SendNotes();
            SendRoutes();
            SendRowsVersion();
            UpdateState();
        }

        // A newer release on GitHub: offer to download it, install it and restart.
        async void CheckForUpdate()
        {
            await Task.Delay(4000);
            var rel = await Updater.CheckAsync(Version);
            if (rel == null || closing) return;
            AppendLog("A new version is available: " + rel.Tag + " (you have " + Version + ").");
            if (await Ask("Update available", "VN Hook Translator " + rel.Tag + " is out (you have " + Version + ").\r\n\r\nDownload it from GitHub, install it and restart now? Your settings and translations are kept.", "question", "Update and restart", "Later") != 0) return;
            AppendLog("Downloading " + rel.Tag + "…");
            string err = await Updater.PrepareAsync(rel);
            if (err != null) { Info("The update couldn't be downloaded:\r\n" + err, "warn"); return; }
            closeConfirmed = true;
            Close();   // the update script waits for this, copies the new files and starts the new version
        }

        void SaveProject()
        {
            try { if (project != null && project.IsDirty) project.Save(); }
            catch (Exception ex) { AppendLog("Saving the translation file failed: " + ex.Message); }
        }

        // The periodic autosave runs off the UI thread: writing a large translation file must not stall the window.
        int autosaveBusy;
        void SaveProjectInBackground()
        {
            var p = project;
            if (p == null || !p.IsDirty || System.Threading.Interlocked.Exchange(ref autosaveBusy, 1) == 1) return;
            Task.Run(() =>
            {
                try { p.Save(); }
                catch (Exception ex) { Ui(() => AppendLog("Saving the translation file failed: " + ex.Message)); }
                finally { System.Threading.Interlocked.Exchange(ref autosaveBusy, 0); }
            });
        }

        void SendNotes()
        {
            string forGame = project == null ? "" : string.IsNullOrEmpty(project.GameTitle) ? project.GameExe : project.GameTitle;
            Send("notes", new Dictionary<string, object>
            {
                ["text"] = project?.Context ?? "",
                ["for"] = forGame,
                ["enabled"] = project != null,
            });
            Send("names", new Dictionary<string, object>
            {
                ["text"] = project?.Names ?? "",
                ["for"] = forGame,
                ["enabled"] = project != null,
            });
        }

        // ------------------------------------------------------------------ translations table

        /// <summary>Tells the page the translation file changed (it re-reads the rows it shows).</summary>
        void SendRowsVersion()
        {
            int v = project?.Version ?? -1;
            if (project == sentProject && v == sentVersion) return;
            sentProject = project;
            sentVersion = v;
            Send("rowsVersion", ++rowsSerial);
        }

        void EnsureRows(string filter)
        {
            if (project == rowsProject && project != null && project.Version == rowsVersion && filter == rowsFilter) return;
            if (project == null) { rows = new List<LineEntry>(); rowsProject = null; rowsVersion = -1; rowsFilter = filter; return; }
            var all = project.Snapshot();
            rows = filter.Length == 0 ? all.ToList()
                : all.Where(l => l.Original.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0 ||
                                 l.Translation.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0).ToList();
            rowsProject = project;
            rowsVersion = project.Version;
            rowsFilter = filter;
        }

        void QueryRows(int id, Dictionary<string, object> d)
        {
            string filter = (d.Str("filter") ?? "").Trim();
            int offset = Math.Max(0, (int)d.Num("offset", 0));
            int count = Math.Max(0, Math.Min(400, (int)d.Num("count", 100)));
            EnsureRows(filter);
            var list = new List<object>();
            for (int i = offset; i < Math.Min(rows.Count, offset + count); i++)
            {
                var l = rows[i];
                list.Add(new Dictionary<string, object> { ["n"] = i + 1, ["o"] = l.Original, ["t"] = l.Translation, ["by"] = l.By ?? "" });
            }
            string info;
            int total = 0, translated = 0;
            if (project == null) info = "Pick a game (or import a translation file) to see its lines.";
            else
            {
                var all = project.Snapshot();
                total = all.Length;
                translated = all.Count(l => l.Translation.Length > 0);
                info = total + " lines, " + translated + " translated" + (filter.Length > 0 ? " · " + rows.Count + " match" : "");
            }
            Reply(id, new Dictionary<string, object>
            {
                ["count"] = rows.Count, ["offset"] = offset, ["rows"] = list, ["info"] = info,
                ["total"] = total, ["translated"] = translated, ["file"] = project?.FilePath ?? "", ["filter"] = filter,
            });
        }

        bool SameProject(Dictionary<string, object> d) => project != null && d.Str("file") == project.FilePath;

        void EditRow(Dictionary<string, object> d)
        {
            if (hideOn || !SameProject(d)) return;
            string o = d.Str("o") ?? "";
            if (o.Length == 0) return;
            project.Set(o, (d.Str("t") ?? "").Trim(), "manual");
            SendRowsVersion();
        }

        static List<string> Items(Dictionary<string, object> d) => (d.Arr("items") ?? new List<object>()).OfType<string>().ToList();

        async void DeleteRows(Dictionary<string, object> d)
        {
            var items = Items(d);
            if (items.Count == 0 || !SameProject(d)) return;
            var p = project;
            if (await Ask("Delete lines", "Delete " + items.Count + " line(s) from the translation file?", "question", "Delete", "Cancel") != 0) return;
            if (p != project) return;
            foreach (var o in items) p.Remove(o);
            Send("rowsDeleted", items.Count);
            SendRowsVersion();
        }

        async void RetranslateRows(Dictionary<string, object> d)
        {
            var items = Items(d);
            if (items.Count == 0 || !SameProject(d)) return;
            if (items.Count > 20 && await Ask("Retranslate", "Retranslate " + items.Count + " lines with " + S.Model + "?", "question", "Retranslate", "Cancel") != 0) return;
            translator.Project = project;
            foreach (var o in items) _ = translator.Retranslate(o);
            AppendLog("Queued " + items.Count + " line(s) for retranslation.");
            Toast("Queued " + items.Count + " line(s) for retranslation.");
        }

        async void ImportJson()
        {
            string file;
            using (var ofd = new OpenFileDialog { Filter = "Translation file (*.json)|*.json|All files|*.*", Title = "Import a translation" })
            {
                if (ofd.ShowDialog(this) != DialogResult.OK) return;
                file = ofd.FileName;
            }
            TranslationProject incoming;
            try { incoming = TranslationProject.Load(file); }
            catch (Exception ex) { Info("That file could not be read as a translation:\r\n" + ex.Message, "error"); return; }
            if (incoming.Count == 0) { Info("That file contains no translated lines."); return; }

            if (project == null)
            {
                if (string.IsNullOrEmpty(incoming.GameExe)) { Info("Pick the game in the Game list first, then import."); return; }
                LoadProject(incoming.GameExe, incoming.GameTitle);
            }
            else if (!string.IsNullOrEmpty(incoming.GameExe) && !string.Equals(incoming.GameExe, project.GameExe, StringComparison.OrdinalIgnoreCase))
            {
                int r = await Ask("Import", "This file is for “" + (incoming.GameTitle ?? incoming.GameExe) + "” (" + incoming.GameExe +
                                            ") but the selected game is “" + project.GameExe + "”.", "question",
                                  "Import into the game the file was made for", "Import into the selected game", "Cancel");
                if (r != 0 && r != 1) return;
                if (r == 0 && session.IsAttached) { Info("Unhook the current game first."); return; }
                if (r == 0) LoadProject(incoming.GameExe, incoming.GameTitle);
            }

            bool replace = false;
            int conflicts = project.CountConflicts(incoming);
            if (conflicts > 0)
            {
                int r = await Ask("Import", conflicts + " line(s) are already translated differently here.", "question",
                                  "Use the imported translations", "Keep mine", "Cancel");
                if (r != 0 && r != 1) return;
                replace = r == 0;
            }
            var res = project.Merge(incoming, replace);
            SaveProject();
            SendNotes();
            SendRowsVersion();
            UpdateState();
            AppendLog("Imported " + Path.GetFileName(file) + ": " + res[0] + " new, " + res[1] + " replaced.");
            Info("Imported " + res[0] + " new line(s)" + (res[1] > 0 ? " and replaced " + res[1] : "") + ".\r\n\r\n" +
                 "Hook the game and these lines will be replaced in-game without contacting Claude.", "ok");
        }

        void ExportJson()
        {
            if (project == null) { Info("Pick a game first."); return; }
            SaveProject();
            string name = Path.GetFileNameWithoutExtension(project.GameExe);
            using (var sfd = new SaveFileDialog
            {
                Filter = "Translation file (*.json)|*.json", Title = "Export translation",
                FileName = FileUtil.SafeFileName(name) + " - " + (string.IsNullOrEmpty(S.TargetLanguage) ? "translation" : S.TargetLanguage) + ".json",
            })
            {
                if (sfd.ShowDialog(this) != DialogResult.OK) return;
                try
                {
                    project.ExportTo(sfd.FileName, S.Model);
                    AppendLog("Exported " + project.Count + " lines to " + sfd.FileName);
                    Info("Exported " + project.TranslatedCount + " translated lines.\r\n\r\nSomeone else can open this app, pick the game, use Import JSON… " +
                         "and hook the game — your translations will appear in their game.", "ok");
                }
                catch (Exception ex) { Info("Export failed: " + ex.Message, "error"); }
            }
        }

        void OpenDataFolder()
        {
            try { Process.Start("explorer.exe", "\"" + AppSettings.TranslationsDir + "\""); } catch { }
        }

        // =================================================================== Claude login

        void SetLogin(string text, string kind)
        {
            loginText = text;
            loginKind = kind;
            SendLogin();
        }

        void SendLogin() => Send("login", new Dictionary<string, object> { ["text"] = loginText, ["kind"] = loginKind });

        async void CheckLoginAsync()
        {
            string exe = ClaudeCli.Resolve(S.ClaudePath);
            if (exe == null)
            {
                SetLogin("Claude Code CLI not found — install it (claude.com/claude-code), then click “Log in…”", "bad");
                return;
            }
            SetLogin("Checking…", "busy");
            bool ok = false;
            string text = await Task.Run(() => ClaudeCli.AuthStatus(exe, out ok));
            if (IsDisposed) return;
            SetLogin(text, ok ? "ok" : "bad");
        }

        void OpenLogin()
        {
            string exe = ClaudeCli.Resolve(S.ClaudePath);
            if (exe == null)
            {
                Info("The Claude Code CLI isn't installed (or isn't on PATH).\r\n\r\nInstall it from claude.com/claude-code, then come back and click “Log in…”. " +
                     "If it's installed somewhere unusual, set its path in “Claude CLI”.", "warn");
                return;
            }
            try { ClaudeCli.OpenLoginWindow(exe); }
            catch (Exception ex) { Info(ex.Message, "error"); return; }
            Info("A console window opened. Sign in with your Claude account there (choose the Claude subscription option), then press “Check login”.");
        }

        void BrowseClaude()
        {
            using (var ofd = new OpenFileDialog { Filter = "claude.exe / claude.cmd|claude.exe;claude.cmd|All files|*.*", Title = "Locate the Claude Code CLI" })
                if (ofd.ShowDialog(this) == DialogResult.OK)
                {
                    SetSetting("ClaudePath", ofd.FileName);
                    PushSettings("ClaudePath");
                    CheckLoginAsync();
                }
        }

        void PickFont()
        {
            using (var fd = new FontDialog { ShowEffects = false, AllowVerticalFonts = false })
            {
                try { if (S.GameFont.Length > 0) fd.Font = new Font(S.GameFont, 12f); } catch { }
                if (fd.ShowDialog(this) != DialogResult.OK) return;
                SetSetting("GameFont", fd.Font.Name);
                PushSettings("GameFont");
            }
        }

        // =================================================================== live lines / hooks / log

        Dictionary<string, object> LiveDict(LiveLine l) => new Dictionary<string, object>
        {
            ["id"] = liveIds[l], ["time"] = l.Time.ToString("HH:mm:ss"), ["status"] = l.Status ?? "",
            ["o"] = l.Original ?? "", ["t"] = l.Translation ?? "", ["failed"] = l.Failed, ["origin"] = l.Origin ?? "",
            ["current"] = l == current,
        };

        void ShowLive(LiveLine l)
        {
            if (l.Origin == "name" || l.Origin == "static") return;   // name boxes and menus aren't dialogue lines
            if (l.Origin == "choice") { Send("live", LiveDictFor(l)); return; }
            if (!liveIds.ContainsKey(l))
            {
                liveIds[l] = nextLiveId++;
                liveOrder.Add(l);
                while (liveOrder.Count > 300)
                {
                    liveIds.Remove(liveOrder[0]);
                    liveOrder.RemoveAt(0);
                }
            }
            if (l.Origin != "retranslate" && (current == null || l == current || l.Time >= current.Time)) current = l;
            if (l == current && (l.Origin == "game" || l.Origin == "window") && textOverlay != null && !textOverlay.IsDisposed)
                textOverlay.SetLine(l.Original, l.Failed ? "" : l.Translation);
            Send("live", LiveDict(l));
            if (l.Origin == "retranslate" && l.Translation.Length > 0) SendRowsVersion();
        }

        Dictionary<string, object> LiveDictFor(LiveLine l)
        {
            if (!liveIds.ContainsKey(l)) { liveIds[l] = nextLiveId++; liveOrder.Add(l); }
            return LiveDict(l);
        }

        static string ThreadKey(HookThread t) => t.Tp.processId + ":" + t.Tp;

        static Dictionary<string, object> ThreadDict(HookThread t) => new Dictionary<string, object>
        {
            ["key"] = ThreadKey(t), ["name"] = t.Name ?? "", ["code"] = t.Code ?? "", ["embeddable"] = t.Embeddable,
            ["selected"] = t.Selected, ["count"] = t.Count, ["last"] = TranslationService.OneLine(t.LastText ?? ""),
            ["kind"] = t.IsNameThread ? "names" : "",
        };

        // Text threads can fire many times a second (some hooks fire every frame). Updates are collected here and sent
        // to the page at most ~8 times a second, so the hook callback never floods the UI thread and the WebView.
        readonly object threadUpdateSync = new object();
        readonly HashSet<HookThread> pendingThreads = new HashSet<HookThread>();
        bool threadFlushQueued;

        void QueueThreadUpdate(HookThread t)
        {
            lock (threadUpdateSync)
            {
                pendingThreads.Add(t);
                if (threadFlushQueued) return;
                threadFlushQueued = true;
            }
            Task.Delay(120).ContinueWith(_ => Ui(FlushThreadUpdates));
        }

        void FlushThreadUpdates()
        {
            HookThread[] list;
            lock (threadUpdateSync)
            {
                list = pendingThreads.ToArray();
                pendingThreads.Clear();
                threadFlushQueued = false;
            }
            foreach (var t in list) Send("thread", ThreadDict(t));
            if (list.Length > 0) UpdateState();
        }

        void RemoveThread(HookThread t)
        {
            Send("threadGone", ThreadKey(t));
            UpdateState();
        }

        void AppendLog(string msg)
        {
            if (InvokeRequired) { Ui(() => AppendLog(msg)); return; }
            string line = DateTime.Now.ToString("HH:mm:ss") + "  " + msg;
            logLines.Add(line);
            if (logLines.Count > 3000) logLines.RemoveRange(0, 1000);
            Send("log", line);
        }

        void ShowUsage(UsageInfo u)
        {
            string s = "";
            if (u.FiveHour.HasValue) s += "5-hour limit: " + Math.Round(u.FiveHour.Value * 100) + "% used";
            if (u.Week.HasValue) s += (s.Length > 0 ? " · " : "") + "weekly: " + Math.Round(u.Week.Value * 100) + "% used";
            if (s.Length == 0) return;
            usageText = s;
            Send("usage", s);
        }

        // =================================================================== automation

        string DefaultExportPath()
        {
            string exe = project?.GameExe ?? S.LastGameExe;
            string name = FileUtil.SafeFileName(Path.GetFileNameWithoutExtension(string.IsNullOrEmpty(exe) ? "game" : exe));
            string lang = string.IsNullOrWhiteSpace(S.TargetLanguage) ? "translation" : S.TargetLanguage.Trim();
            return Path.Combine(AppSettings.AppDir, "exports", name + " - " + FileUtil.SafeFileName(lang) + ".json");
        }

        void BrowseAutoSave()
        {
            using (var sfd = new SaveFileDialog { Filter = "Translation file (*.json)|*.json", Title = "Where should the finished translation be saved?" })
            {
                string cur = S.AutoSavePath.Length > 0 ? S.AutoSavePath : DefaultExportPath();
                try { sfd.InitialDirectory = Path.GetDirectoryName(cur); sfd.FileName = Path.GetFileName(cur); } catch { }
                if (sfd.ShowDialog(this) != DialogResult.OK) return;
                SetSetting("AutoSavePath", sfd.FileName);
                PushSettings("AutoSavePath");
            }
        }

        string AutoSaveTarget()
        {
            if (S.AutoSavePath.Length == 0)
            {
                S.AutoSavePath = DefaultExportPath();
                settingsDirty = true;
                PushSettings("AutoSavePath");
            }
            return S.AutoSavePath;
        }

        void StartAutomation()
        {
            if (auto.Running) return;
            string err = auto.Start(AutoSaveTarget());
            if (err != null) { Info(err, "info", "Automation"); return; }
            UpdateAutomationUi();
        }

        void StartTranslateCollected()
        {
            if (auto.Running) return;
            string err = auto.StartTranslateCollected(AutoSaveTarget());
            if (err != null) { Info(err, "info", "Automation"); return; }
            UpdateAutomationUi();
        }

        void UpdateAutomationUi()
        {
            if (IsDisposed) return;
            int untranslated = project?.UntranslatedCount ?? 0;
            var d = new Dictionary<string, object>
            {
                ["running"] = auto.Running,
                ["paused"] = auto.Paused,
                ["status"] = auto.Status,
                ["kind"] = auto.Running ? (auto.Paused ? "warn" : "ok") : "idle",
                ["summary"] = auto.Summary(),
                ["pauseText"] = auto.Paused ? "Resume" : auto.Running && auto.Mode == AutoMode.Silent && auto.Collecting ? "Pause & translate" : "Pause",
                ["stopText"] = auto.Collecting ? (auto.Mode == AutoMode.Silent ? "Stop & translate" : "Stop collecting & translate") : "Stop and save",
                ["untranslated"] = untranslated,
                ["mute"] = muteOn,
                ["hide"] = hideOn,
            };
            if (overlay != null && overlay.Visible)
                overlay.SetMessage(auto.Running ? auto.Status + "\r\n" + auto.Summary() : "Automation isn't running. Untick “Hide program” to see the game.");
            string json = Json.Serialize(d, false);
            if (json == lastAuto) return;
            lastAuto = json;
            Send("auto", d);
        }

        void HandleRemote(string cmd)
        {
            AppendLog("Command received: " + cmd);
            switch (cmd)
            {
                case "start": StartAutomation(); break;
                case "translate": StartTranslateCollected(); break;
                case "stop": auto.Stop(); break;
                case "pause": auto.Pause(); break;
                case "resume": auto.Resume(); break;
                case "hide": if (!hideOn) { hideOn = true; ApplyHide(); } break;
                case "show": if (hideOn) { hideOn = false; ApplyHide(); } break;
                case "mute": muteOn = true; ApplyMute(); UpdateAutomationUi(); break;
                case "unmute": muteOn = false; ApplyMute(); UpdateAutomationUi(); break;
            }
        }

        void OnAutomationFinished(string message)
        {
            if (closing) return;
            SendRoutes();
            UpdateAutomationUi();
            try { FlashWindow(); } catch { }
            Info(message, "ok", "Automation");
        }

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        static extern bool FlashWindowEx(ref FLASHWINFO info);
        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        struct FLASHWINFO { public uint cbSize; public IntPtr hwnd; public uint dwFlags; public uint uCount; public uint dwTimeout; }

        void FlashWindow()
        {
            var fi = new FLASHWINFO { hwnd = Handle, dwFlags = 3 | 12 /* ALL | TIMERNOFG */, uCount = 5 };
            fi.cbSize = (uint)System.Runtime.InteropServices.Marshal.SizeOf(typeof(FLASHWINFO));
            FlashWindowEx(ref fi);
        }

        int CurrentGamePid()
        {
            if (session.IsAttached) return session.Pid;
            return selectedGame?.Pid ?? 0;
        }

        static IntPtr MainWindowOf(int pid)
        {
            if (pid == 0) return IntPtr.Zero;
            try { using (var p = Process.GetProcessById(pid)) return p.HasExited ? IntPtr.Zero : p.MainWindowHandle; }
            catch { return IntPtr.Zero; }
        }

        void ApplyMute()
        {
            int pid = CurrentGamePid();
            if (!muteOn && mutedPid != 0)
            {
                int was = mutedPid;
                mutedPid = 0;
                Task.Run(() => { try { AudioMuter.SetMute(was, false); } catch { } });
                AppendLog("Game sound unmuted.");
                return;
            }
            if (muteOn && pid != 0)
            {
                bool first = mutedPid != pid;
                mutedPid = pid;
                Task.Run(() =>
                {
                    int n = 0;
                    try { n = AudioMuter.SetMute(pid, true); } catch (Exception ex) { Ui(() => AppendLog("Muting failed: " + ex.Message)); }
                    if (first) Ui(() => AppendLog(n > 0 ? "Game muted." : "Game will be muted as soon as it plays sound."));
                });
            }
        }

        void ApplyHide()
        {
            if (hideOn)
            {
                gameHwnd = MainWindowOf(CurrentGamePid());
                if (overlay == null || overlay.IsDisposed) overlay = new DimOverlay(() => gameHwnd, S.HideDimness);
                overlay.Dimness = S.HideDimness;
                overlay.Start();
            }
            else overlay?.Stop();
            if (textOverlay != null && !textOverlay.IsDisposed) textOverlay.Hidden = hideOn;
            if (hideOn) wordCard?.HideCard();
            if (nameTag != null) nameTag.Hidden = hideOn;
            foreach (var c in choiceLabels) if (c != null) c.Hidden = hideOn;
            Send("spoiler", hideOn);
            UpdateAutomationUi();
        }

        // The "Overlay" display mode: a click-through box over the game window with the current translation.
        TextOverlay textOverlay;
        volatile IntPtr overlayGameHwnd;

        // Finds the game's own text box so the overlay can sit on it (the "Find the text box" switch).
        volatile TextBoxFinder finder;

        void StartFinder()
        {
            var f = new TextBoxFinder();
            // Saved as "text area;name box" (the name box part is optional).
            var parts = (project?.TextBoxArea ?? "").Split(';');
            var saved = ParseArea(parts[0]);
            if (saved != null) f.Seed(saved.Value, parts.Length > 1 ? ParseArea(parts[1]) : null);
            f.Changed += () => Ui(OnFinderChanged);
            finder = f;
            f.Start(() => overlayGameHwnd);
            SendOverlayStatus();
        }

        void StopFinder()
        {
            var f = finder;
            if (f == null) return;
            finder = null;
            f.Dispose();
            SendOverlayStatus();
        }

        void OnFinderChanged()
        {
            var f = finder;
            if (f == null) return;
            UpdateChoices();
            var area = f.Found;
            if (area != null && project != null)
            {
                Func<RectangleF, string> fmt = r => string.Join(",", new[] { r.X, r.Y, r.Width, r.Height }
                    .Select(v => v.ToString("0.####", CultureInfo.InvariantCulture)));
                var nameBox = f.FoundName;
                string text = fmt(area.Value) + (nameBox != null ? ";" + fmt(nameBox.Value) : "");
                bool moved = text.Split(';')[0] != (project.TextBoxArea ?? "").Split(';')[0];
                if (text != project.TextBoxArea) project.TextBoxArea = text;
                if (moved)
                {
                    var a = area.Value;
                    AppendLog(string.Format(CultureInfo.InvariantCulture, "Overlay: the game's text is at {0:0}–{1:0}% across and {2:0}–{3:0}% down the window; the box sits there now.",
                        a.Left * 100, a.Right * 100, a.Top * 100, a.Bottom * 100));
                }
            }
            if (textOverlay != null && !textOverlay.IsDisposed) textOverlay.ReloadSettings();
            SendOverlayStatus();
        }

        static RectangleF? ParseArea(string s)
        {
            if (string.IsNullOrEmpty(s)) return null;
            var parts = s.Split(',');
            if (parts.Length != 4) return null;
            var v = new float[4];
            for (int i = 0; i < 4; i++)
                if (!float.TryParse(parts[i], NumberStyles.Float, CultureInfo.InvariantCulture, out v[i]) || v[i] < 0 || v[i] > 1) return null;
            if (v[2] <= 0 || v[3] <= 0) return null;
            return new RectangleF(v[0], v[1], v[2], v[3]);
        }

        void SendOverlayStatus()
        {
            var f = finder;
            string text = !S.OverlayAutoPlace ? ""
                : f != null ? f.Status
                : "Starts once the game is hooked in Overlay mode.";
            Send("overlayAuto", new Dictionary<string, object> { ["status"] = text, ["found"] = f != null && f.Found != null });
        }

        void UpdateTextOverlay()
        {
            if (!S.OverlayMode || !session.IsAttached)
            {
                if (textOverlay != null && !textOverlay.IsDisposed) { textOverlay.Stop(); if (!session.IsAttached) textOverlay.Clear(); }
                nameTag?.Stop();
                foreach (var c in choiceLabels) c?.Stop();
                StopFinder();
                return;
            }
            overlayGameHwnd = MainWindowOf(CurrentGamePid());
            if (S.OverlayAutoPlace) { if (finder == null) StartFinder(); }
            else StopFinder();
            if (textOverlay == null || textOverlay.IsDisposed)
            {
                textOverlay = new TextOverlay(() => overlayGameHwnd, () => S, () => finder?.Found, false,
                                              () => finder?.CurrentText,
                                              () => S.OverlayAutoPlace && finder != null && (finder.GameTextHidden || ChoicesShown));
                textOverlay.WordHover += OnOverlayWord;
                if (current != null && (current.Origin == "game" || current.Origin == "window"))
                    textOverlay.SetLine(current.Original, current.Failed ? "" : current.Translation);
            }
            textOverlay.Hidden = hideOn;
            textOverlay.Start();

            // The game's name box and choices get their own little boxes (only where the text box was found).
            if (nameTag == null || nameTag.IsDisposed)
                nameTag = new TextOverlay(() => overlayGameHwnd, () => S,
                                          () => S.OverlayAutoPlace && S.ReplaceNames ? finder?.FoundName : null, true, null,
                                          () => finder != null && finder.GameTextHidden);
            nameTag.Hidden = hideOn;
            nameTag.Start();
            for (int i = 0; i < choiceLabels.Length; i++)
            {
                int k = i;
                if (choiceLabels[i] == null || choiceLabels[i].IsDisposed)
                    choiceLabels[i] = new TextOverlay(() => overlayGameHwnd, () => S, () => ChoiceArea(k), true);
                choiceLabels[i].Hidden = hideOn;
                choiceLabels[i].Start();
            }
        }

        // ------------------------------------------------------------------ name box

        TextOverlay nameTag;
        string speaker = "";
        DateTime speakerAt = DateTime.MinValue;

        /// <summary>The game's name box showed a name: the box over it shows the English name.</summary>
        void OnSpeaker(string jp)
        {
            speakerAt = DateTime.Now;
            if (jp == speaker) return;
            speaker = jp;
            ShowSpeaker();
        }

        void ShowSpeaker()
        {
            if (nameTag == null || nameTag.IsDisposed) return;
            string jp = speaker;
            if (jp.Length == 0 || project == null) { nameTag.SetText(""); return; }
            string en;
            if (project.NameList.TryNameLine(jp, out en) || translator.TryCached(jp, out en)) { nameTag.SetText(en); return; }
            nameTag.SetText("");   // the game's own name shows until the translation is in
            translator.Request(jp, "name").ContinueWith(t =>
            {
                var r = t.Result;
                Ui(() => { if (speaker == jp && r.Ok && nameTag != null && !nameTag.IsDisposed) nameTag.SetText(r.Translation); });
            });
        }

        string lastDialogue = "";

        /// <summary>A dialogue line: if no name came with it, nobody is named (narration).</summary>
        void OnDialogueLine(string text)
        {
            if (text == lastDialogue) return;   // the same line asked for again
            lastDialogue = text;
            var lineAt = DateTime.Now;
            Task.Delay(1500).ContinueWith(_ => Ui(() =>
            {
                if (speakerAt < lineAt.AddSeconds(-1.5) && speaker.Length > 0) { speaker = ""; ShowSpeaker(); }
            }));
        }

        // ------------------------------------------------------------------ choices

        readonly TextOverlay[] choiceLabels = new TextOverlay[ChoiceDetector.MaxOptions];
        RectangleF[] choiceAreas = new RectangleF[0];
        string[] choiceTexts = new string[0];

        bool ChoicesShown => choiceTexts.Any(t => !string.IsNullOrEmpty(t)) && (finder?.Options.Length ?? 0) >= 2;

        RectangleF? ChoiceArea(int i) =>
            i < choiceAreas.Length && i < choiceTexts.Length && !string.IsNullOrEmpty(choiceTexts[i]) ? choiceAreas[i] : (RectangleF?)null;

        /// <summary>A choice menu appeared (or went away): each option gets a box with its translation, when the hook sent the options' text.</summary>
        void UpdateChoices()
        {
            var opts = finder?.Options ?? new RectangleF[0];
            if (opts.Length == choiceAreas.Length && opts.SequenceEqual(choiceAreas)) return;
            choiceAreas = opts;
            choiceTexts = new string[opts.Length];
            foreach (var c in choiceLabels) c?.SetText("");
            if (opts.Length < 2) return;
            var texts = session.ChoiceTexts(opts.Length, opts.Select(o => o.Width).ToList());
            if (texts != null && texts.All(session.ReplacedInGame))
            {
                AppendLog("A choice with " + opts.Length + " options is on screen; the game shows them translated: " + string.Join(" / ", texts));
                return;
            }
            AppendLog("A choice with " + opts.Length + " options is on screen" +
                      (texts == null ? " (no hook sent their text, so they stay as they are)." : ": " + string.Join(" / ", texts)));
            if (texts == null) return;
            for (int i = 0; i < opts.Length && i < choiceLabels.Length; i++)
            {
                int k = i;
                string jp = texts[i], tl;
                if (translator.TryCached(jp, out tl)) { choiceTexts[k] = tl; choiceLabels[k]?.SetText(tl); continue; }
                translator.Request(jp, "choice").ContinueWith(t =>
                {
                    var r = t.Result;
                    Ui(() =>
                    {
                        if (!r.Ok || k >= choiceTexts.Length || choiceAreas != opts) return;
                        choiceTexts[k] = r.Translation;
                        choiceLabels[k]?.SetText(r.Translation);
                    });
                });
            }
        }

        // ------------------------------------------------------------------ route log (automation)

        void SendRoutes()
        {
            var runs = project?.Routes ?? new List<RouteRun>();
            Send("routes", runs.Select((r, i) => (object)new Dictionary<string, object>
            {
                ["n"] = i + 1, ["picks"] = r.Describe(), ["finished"] = r.Finished, ["date"] = r.Date ?? "",
            }).ToList());
        }

        // =================================================================== timer / shutdown

        void OnTick()
        {
            ticks++;
            SendQueue();
            if (ticks % 2 == 0) SendRowsVersion();
            if (ticks % 3 == 0) UpdateState();
            if (ticks % 5 == 0)
            {
                SaveProjectInBackground();
                if (settingsDirty) { settingsDirty = false; S.Save(); }
            }
            if (ticks % 3 == 0 && prewarmPending && session.IsAttached && session.Connected && !notesFocused)
            {
                prewarmPending = false;
                translator.Prewarm();
            }

            // Hide / mute follow the game (it may restart or open new audio streams).
            if (hideOn) gameHwnd = MainWindowOf(CurrentGamePid());
            if (muteOn && ticks % 2 == 0) ApplyMute();
            UpdateTextOverlay();
            UpdateAutomationUi();

            // Auto-hook: when the last game appears (or restarts), hook it.
            if (!session.IsAttached && !attaching && S.AutoAttach && lunaError == null && !string.IsNullOrEmpty(S.LastGameExe)
                && (DateTime.Now - lastAutoAttach).TotalSeconds >= 3)
            {
                lastAutoAttach = DateTime.Now;
                Task.Run(() => GameProcess.FindByExeName(S.LastGameExe)).ContinueWith(t =>
                {
                    var g = t.Result;
                    if (g == null || autoAttachFailed.Contains(g.Pid) || session.IsAttached || attaching) return;
                    AppendLog("Found " + g.ExeName + " — hooking automatically.");
                    RefreshGames(false);
                    var inList = games.FirstOrDefault(x => x.Pid == g.Pid);
                    if (inList != null && (selectedGame == null || selectedGame.Pid != inList.Pid)) { selectedGame = inList; SendGames(); }
                    Attach(g, false);
                }, TaskScheduler.FromCurrentSynchronizationContext());
            }
        }

        async void OnClosing(object sender, FormClosingEventArgs e)
        {
            if (auto.Running && !closeConfirmed)
            {
                e.Cancel = true;
                if (await Ask("Automation", "Automation is still running. Stop it and close? (Progress is saved.)", "question", "Stop and close", "Keep running") != 0) return;
                closeConfirmed = true;
                closing = true;
                auto.Stop();
                Close();
                return;
            }
            closing = true;
            timer.Stop();
            if (mutedPid != 0)
            {
                int pid = mutedPid;
                try { Task.Run(() => AudioMuter.SetMute(pid, false)).Wait(3000); } catch { }
            }
            try { overlay?.Close(); } catch { }
            try { textOverlay?.Close(); } catch { }
            try { wordCard?.Close(); } catch { }
            try { nameTag?.Close(); foreach (var c in choiceLabels) c?.Close(); } catch { }
            try { var f = finder; finder = null; f?.Dispose(); } catch { }
            try { session.Detach(); } catch { }
            try { ClaudePool.Shutdown(); } catch { }
            SaveProject();
            if (WindowState == FormWindowState.Normal)
            {
                S.WinX = Left; S.WinY = Top; S.WinW = Width; S.WinH = Height;
            }
            S.Save();
        }
    }
}
