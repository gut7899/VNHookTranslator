using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace VNHook
{
    public sealed class LineEntry
    {
        public string Original = "";
        public string Translation = "";
        public string By = "";
    }

    public sealed class SavedHook
    {
        public string Code = "";
        public ulong Ctx;
        public ulong Ctx2;

        public bool LooselyMatches(string code, ThreadParam tp) =>
            string.Equals(Code, code, StringComparison.Ordinal) && (Ctx & 0xFFFF) == (tp.ctx & 0xFFFF) && (Ctx2 & 0xFFFF) == (tp.ctx2 & 0xFFFF);
    }

    /// <summary>
    /// One game's translation: every original line with its translation, plus the game notes (context)
    /// and the chosen text hooks. This is exactly what gets exported/imported as JSON.
    /// </summary>
    public sealed class TranslationProject
    {
        public const string FormatId = "vn-hook-translator/translation";

        readonly object sync = new object();
        readonly object saveSync = new object(); // one write to the file at a time
        readonly List<LineEntry> lines = new List<LineEntry>();
        readonly Dictionary<string, LineEntry> index = new Dictionary<string, LineEntry>(StringComparer.Ordinal);
        readonly List<SavedHook> hooks = new List<SavedHook>();
        string context = "";

        public string FilePath = "";
        public string GameTitle = "";
        public string GameExe = "";

        /// <summary>Bumped on every change; the UI polls it to know when to refresh.</summary>
        public int Version { get; private set; }
        int savedVersion;

        public bool IsDirty { get { lock (sync) return Version != savedVersion; } }
        public int Count { get { lock (sync) return lines.Count; } }
        public int TranslatedCount { get { lock (sync) return lines.Count(l => l.Translation.Length > 0); } }

        public string Context
        {
            get { lock (sync) return context; }
            set { lock (sync) { value = value ?? ""; if (context == value) return; context = value; Version++; } }
        }

        public List<SavedHook> Hooks { get { lock (sync) return hooks.ToList(); } }

        public static string Normalize(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            var sb = new StringBuilder(s.Length);
            foreach (char c in s)
            {
                if (char.IsWhiteSpace(c) || char.IsControl(c)) continue;
                sb.Append(c);
            }
            return sb.ToString();
        }

        public bool TryGet(string original, out string translation)
        {
            translation = null;
            string key = Normalize(original);
            if (key.Length == 0) return false;
            lock (sync)
            {
                LineEntry e;
                if (index.TryGetValue(key, out e) && e.Translation.Length > 0) { translation = e.Translation; return true; }
            }
            return false;
        }

        public void Set(string original, string translation, string by)
        {
            string key = Normalize(original);
            if (key.Length == 0) return;
            lock (sync)
            {
                LineEntry e;
                if (!index.TryGetValue(key, out e))
                {
                    e = new LineEntry { Original = original };
                    index[key] = e;
                    lines.Add(e);
                }
                e.Translation = translation ?? "";
                e.By = by ?? "";
                Version++;
            }
        }

        public bool Remove(string original)
        {
            string key = Normalize(original);
            lock (sync)
            {
                LineEntry e;
                if (!index.TryGetValue(key, out e)) return false;
                index.Remove(key);
                lines.Remove(e);
                Version++;
                return true;
            }
        }

        public LineEntry[] Snapshot() { lock (sync) return lines.ToArray(); }

        /// <summary>Records a line without a translation yet (collect mode). Returns false if the line is already in the file.</summary>
        public bool AddUntranslated(string original)
        {
            string key = Normalize(original);
            if (key.Length == 0) return false;
            lock (sync)
            {
                if (index.ContainsKey(key)) return false;
                var e = new LineEntry { Original = original, Translation = "", By = "collected" };
                index[key] = e;
                lines.Add(e);
                Version++;
                return true;
            }
        }

        /// <summary>Lines that are in the file but have no translation yet, in file order.</summary>
        public List<LineEntry> Untranslated() { lock (sync) return lines.Where(l => l.Translation.Length == 0).ToList(); }

        public int UntranslatedCount { get { lock (sync) return lines.Count(l => l.Translation.Length == 0); } }

        /// <summary>The n lines that come before <paramref name="original"/> in the file, oldest first (for retranslation context).</summary>
        public List<LineEntry> LinesBefore(string original, int n)
        {
            string key = Normalize(original);
            lock (sync)
            {
                LineEntry e;
                if (n <= 0 || !index.TryGetValue(key, out e)) return new List<LineEntry>();
                int i = lines.IndexOf(e);
                int start = Math.Max(0, i - n);
                return lines.GetRange(start, i - start).ToList();
            }
        }

        public void SetHook(string code, ThreadParam tp, bool selected)
        {
            lock (sync)
            {
                int before = hooks.Count;
                hooks.RemoveAll(h => h.LooselyMatches(code, tp));
                if (selected) hooks.Add(new SavedHook { Code = code, Ctx = tp.ctx, Ctx2 = tp.ctx2 });
                if (selected || hooks.Count != before) Version++;
            }
        }

        // ---------------------------------------------------------------- persistence

        public static string PathFor(string exeName) =>
            Path.Combine(AppSettings.TranslationsDir, FileUtil.SafeFileName(Path.GetFileNameWithoutExtension(exeName ?? "game")) + ".json");

        public static bool ExistsFor(string exeName)
        {
            try { return File.Exists(PathFor(exeName)); } catch { return false; }
        }

        public static TranslationProject LoadOrCreate(string exeName, string title)
        {
            string path = PathFor(exeName);
            TranslationProject p;
            if (File.Exists(path)) p = Load(path);
            else p = new TranslationProject();
            p.FilePath = path;
            if (string.IsNullOrEmpty(p.GameExe)) p.GameExe = exeName ?? "";
            if (string.IsNullOrEmpty(p.GameTitle)) p.GameTitle = title ?? "";
            return p;
        }

        public static TranslationProject Load(string path)
        {
            var d = Json.ParseObject(File.ReadAllText(path, Encoding.UTF8));
            var p = FromJson(d);
            p.FilePath = path;
            p.savedVersion = p.Version;
            return p;
        }

        public static TranslationProject FromJson(Dictionary<string, object> d)
        {
            var p = new TranslationProject();
            var game = d.Obj("game");
            p.GameTitle = game.Str("title", "");
            p.GameExe = game.Str("exe", "");
            p.context = d.Str("context", "");

            var hookList = d.Arr("hooks");
            if (hookList != null)
                foreach (var o in hookList.OfType<Dictionary<string, object>>())
                    p.hooks.Add(new SavedHook { Code = o.Str("code", ""), Ctx = ParseHex(o.Str("ctx", "0")), Ctx2 = ParseHex(o.Str("ctx2", "0")) });

            var lineList = d.Arr("lines");
            if (lineList != null)
            {
                foreach (var o in lineList)
                {
                    string orig, tl, by = "";
                    if (o is Dictionary<string, object> lo) { orig = lo.Str("original", ""); tl = lo.Str("translation", ""); by = lo.Str("by", ""); }
                    else if (o is List<object> pair && pair.Count >= 2) { orig = pair[0] as string ?? ""; tl = pair[1] as string ?? ""; }
                    else continue;
                    p.AddLoaded(orig, tl, by);
                }
            }
            else
            {
                // Also accept a plain {"original": "translation"} map.
                var map = d.Obj("translations") ?? (game == null && d.Arr("lines") == null ? d : null);
                if (map != null)
                    foreach (var kv in map)
                        if (kv.Value is string tl) p.AddLoaded(kv.Key, tl, "");
            }
            return p;
        }

        void AddLoaded(string orig, string tl, string by)
        {
            string key = Normalize(orig);
            if (key.Length == 0) return;
            LineEntry e;
            if (index.TryGetValue(key, out e)) { if (tl.Length > 0) { e.Translation = tl; e.By = by; } return; }
            e = new LineEntry { Original = orig, Translation = tl ?? "", By = by ?? "" };
            index[key] = e;
            lines.Add(e);
        }

        static ulong ParseHex(string s)
        {
            if (string.IsNullOrEmpty(s)) return 0;
            s = s.Trim();
            if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) s = s.Substring(2);
            ulong v;
            return ulong.TryParse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out v) ? v : 0;
        }

        public Dictionary<string, object> ToJson(string modelNote = null)
        {
            lock (sync)
            {
                var d = new Dictionary<string, object>(StringComparer.Ordinal);
                d["format"] = FormatId;
                d["version"] = 1L;
                d["game"] = new Dictionary<string, object> { { "title", GameTitle ?? "" }, { "exe", GameExe ?? "" } };
                if (modelNote != null)
                    d["exported"] = new Dictionary<string, object>
                    {
                        { "date", DateTime.Now.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) },
                        { "model", modelNote },
                        { "lines", (long)lines.Count },
                    };
                d["context"] = context ?? "";
                d["hooks"] = hooks.Select(h => (object)new Dictionary<string, object>
                {
                    { "code", h.Code }, { "ctx", "0x" + h.Ctx.ToString("X") }, { "ctx2", "0x" + h.Ctx2.ToString("X") },
                }).ToList();
                d["lines"] = lines.Select(l =>
                {
                    var o = new Dictionary<string, object> { { "original", l.Original }, { "translation", l.Translation } };
                    if (!string.IsNullOrEmpty(l.By)) o["by"] = l.By;
                    return (object)o;
                }).ToList();
                return d;
            }
        }

        public void Save()
        {
            if (string.IsNullOrEmpty(FilePath)) return;
            // Take a snapshot under the lock (fast), then serialize and write without it: the hook asks this file for
            // cached lines while the game waits, so a big file being written must never hold those lookups up.
            lock (saveSync)
            {
                int v;
                Dictionary<string, object> d;
                lock (sync) { v = Version; d = ToJson(); }
                string text = Json.Serialize(d);
                FileUtil.WriteAllTextAtomic(FilePath, text);
                lock (sync) if (v > savedVersion) savedVersion = v;
            }
        }

        public void ExportTo(string path, string modelNote)
        {
            FileUtil.WriteAllTextAtomic(path, Json.Serialize(ToJson(modelNote ?? "")));
        }

        // ---------------------------------------------------------------- import / merge

        public int CountConflicts(TranslationProject other)
        {
            int n = 0;
            foreach (var l in other.Snapshot())
            {
                if (l.Translation.Length == 0) continue;
                string mine;
                if (TryGet(l.Original, out mine) && mine != l.Translation) n++;
            }
            return n;
        }

        /// <summary>Merges another translation into this one. Returns (added, replaced).</summary>
        public int[] Merge(TranslationProject other, bool replaceConflicts)
        {
            int added = 0, replaced = 0;
            foreach (var l in other.Snapshot())
            {
                if (l.Translation.Length == 0) continue;
                string mine;
                bool has = TryGet(l.Original, out mine);
                if (!has) { Set(l.Original, l.Translation, string.IsNullOrEmpty(l.By) ? "imported" : l.By); added++; }
                else if (mine != l.Translation && replaceConflicts) { Set(l.Original, l.Translation, string.IsNullOrEmpty(l.By) ? "imported" : l.By); replaced++; }
            }
            lock (sync)
            {
                if (string.IsNullOrWhiteSpace(context) && !string.IsNullOrWhiteSpace(other.Context)) { context = other.Context; Version++; }
                if (hooks.Count == 0 && other.Hooks.Count > 0) { hooks.AddRange(other.Hooks); Version++; }
                if (string.IsNullOrEmpty(GameTitle)) GameTitle = other.GameTitle;
                if (string.IsNullOrEmpty(GameExe)) GameExe = other.GameExe;
            }
            return new[] { added, replaced };
        }
    }
}
