using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;
using System.Windows.Forms;

namespace VNHook
{
    /// <summary>App-wide settings (model, display options...). Saved to data\settings.json.</summary>
    public sealed class AppSettings
    {
        // Claude
        public string Model = "claude-haiku-5-5";
        public string Effort = "low";
        public string TargetLanguage = "English";
        public bool UseClaude = true;
        public int ContextLines = 8;
        public int MaxParallel = 2;
        public int MaxQueue = 6;
        public int RequestTimeoutSec = 120;
        public string ClaudePath = "";

        // AI engines (AI tab)
        public int Engine = 0;                // EngineKind: 0 Claude, 1 AI model via API, 2 DeepL, 3 Google, 4 Microsoft
        public int FallbackEngine = -1;       // used when the main engine fails (-1 = none)
        public string LlmPreset = "Ollama (local, free)";
        public string LlmUrl = "http://localhost:11434/v1";
        public string LlmKey = "";
        public string LlmModel = "qwen2.5:14b";
        public double LlmTemperature = 0.3;
        public string LlmProfiles = "";       // JSON: preset name -> {url, key, model}, so switching presets keeps each one's key
        public string DeepLKey = "";
        public string MsKey = "", MsRegion = "";

        // In-game display
        public int DisplayMode = 0;
        public double EmbedWaitSec = 8;
        public int WrapChars = 54;
        public string GameFont = "";
        public bool ScaleFont = false;
        public double FontScale = 1.0;
        public bool PauseWhileCtrl = true;
        public bool ReplaceInGame = true;

        // Overlay (DisplayMode 4): the translation is drawn in a click-through box over the game window
        public int OverlayPosition = 0;       // 0 bottom, 1 middle, 2 top
        public double OverlayOffset = 6;      // % of the game's height from that edge
        public double OverlayWidth = 80;      // % of the game's width
        public double OverlayFontSize = 26;   // px at a 720-pixel-high game window; scales with the window
        public string OverlayFont = "";
        public int OverlayColor = 0;          // index into TextOverlay.Colors
        public double OverlayBgOpacity = 0.6;
        public bool OverlayShowOriginal = false;
        public bool OverlayOutline = true;
        public bool OverlayAutoPlace = true;  // find the game's own text box and sit on it
        public bool OverlayBlur = false;      // blur the game behind the box (frosted glass) instead of a plain fill
        public int OverlayAlign = 0;          // 0 left, 1 centre, 2 right
        public double OverlayTextSpeed = 0;   // characters per second the translation types out at (0 = all at once)
        public bool OverlayAnimate = true;    // the box glides and resizes to its new place instead of snapping

        // Character names (the list itself is saved per game in the translation file)
        public bool ReplaceNames = true;      // name-box lines are swapped for the English name in every mode

        // Learning page (readings come from the bundled UniDic dictionary, meanings from the AI)
        public bool LearnFurigana = true;     // readings over the kanji
        public bool LearnColors = true;       // words coloured by type
        public bool LearnMeanings = true;     // hovering a word shows what it means (AI models only)
        public bool LearnAuto = false;        // look up every new line straight away, so hovering is instant
        public bool LearnHideTl = false;      // the translation stays hidden until it's clicked
        public bool LearnInGame = false;      // the overlay box shows the Japanese with these aids too, with a word card on hover


        /// <summary>Overlay mode: the game keeps its own text and never waits; the translation is drawn over it.</summary>
        public bool OverlayMode => DisplayMode == 4;

        // Automation
        public double AutoDelaySec = 0.3;
        public int AutoChoice = 0;            // 0 top option, 1 bottom option, 2 random, 3 a new route each run (route log)
        public int AutoEndAfterSec = 180;
        public bool AutoWaitForLimit = true;
        public string AutoSavePath = "";
        public double AutoClickX = 0.5, AutoClickY = 0.55;
        public double HideDimness = 1.0;
        public int AutoMode = 2;              // 0 in-game (game waits), 1 read-only background, 2 collect first, translate at the end, 3 read silently (you play)
        public double AutoCollectDelaySec = 0.15;
        public int AutoBatchSize = 40;
        public bool AutoUseCtrl = false;      // collect mode: hold Left Ctrl (the usual skip key) instead of clicking

        // Behaviour
        public bool AutoAttach = true;
        public string LastGameExe = "";

        // Window
        public int WinX = -1, WinY = -1, WinW = 1100, WinH = 740;

        public static string AppDir => Path.GetDirectoryName(Application.ExecutablePath);
        public static string DataDir { get; private set; }
        public static string TranslationsDir => Path.Combine(DataDir, "translations");
        public static string CacheDir => Path.Combine(DataDir, "cache");
        static string SettingsPath => Path.Combine(DataDir, "settings.json");

        public static void InitDataDir()
        {
            string local = Path.Combine(AppDir, "data");
            try
            {
                Directory.CreateDirectory(local);
                string probe = Path.Combine(local, ".write-test");
                File.WriteAllText(probe, "ok");
                File.Delete(probe);
                DataDir = local;
            }
            catch
            {
                DataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VNHookTranslator");
                Directory.CreateDirectory(DataDir);
            }
            Directory.CreateDirectory(TranslationsDir);
            Directory.CreateDirectory(CacheDir);
        }

        public static AppSettings Load()
        {
            var s = new AppSettings();
            try
            {
                if (!File.Exists(SettingsPath)) return s;
                var d = Json.ParseObject(File.ReadAllText(SettingsPath, Encoding.UTF8));
                foreach (var f in typeof(AppSettings).GetFields(BindingFlags.Public | BindingFlags.Instance))
                {
                    object v;
                    if (!d.TryGetValue(f.Name, out v) || v == null) continue;
                    try { f.SetValue(s, Convert.ChangeType(v, f.FieldType, CultureInfo.InvariantCulture)); }
                    catch { }
                }
            }
            catch { }
            return s;
        }

        public void Save()
        {
            try
            {
                var d = new Dictionary<string, object>(StringComparer.Ordinal);
                foreach (var f in typeof(AppSettings).GetFields(BindingFlags.Public | BindingFlags.Instance))
                    d[f.Name] = f.GetValue(this);
                FileUtil.WriteAllTextAtomic(SettingsPath, Json.Serialize(d));
            }
            catch { }
        }

        public EmbedOptions ToEmbedOptions() => new EmbedOptions
        {
            TimeoutMs = (int)Math.Round(EmbedWaitSec * 1000),
            // Overlay: the game keeps its own text (dialogue is answered with "", which shows the original), but
            // "translation only" lets names from the name list still replace the game's name box.
            DisplayMode = DisplayMode == 4 ? 0 : DisplayMode,
            FontName = GameFont ?? "",
            ScaleFont = ScaleFont,
            FontScale = FontScale,
        };
    }

    static class FileUtil
    {
        static readonly Encoding Utf8NoBom = new UTF8Encoding(false);

        public static void WriteAllTextAtomic(string path, string text)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            string tmp = path + ".tmp";
            File.WriteAllText(tmp, text, Utf8NoBom);
            if (File.Exists(path)) File.Replace(tmp, path, null);
            else File.Move(tmp, path);
        }

        public static string SafeFileName(string name)
        {
            var sb = new StringBuilder();
            var bad = Path.GetInvalidFileNameChars();
            foreach (char c in name ?? "") sb.Append(Array.IndexOf(bad, c) >= 0 ? '_' : c);
            string r = sb.ToString().Trim();
            return r.Length == 0 ? "game" : r;
        }
    }
}
