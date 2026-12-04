using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace VNHook
{
    /// <summary>
    /// The player's character names for one game, typed as "Japanese = English", one per line
    /// (several spellings: "愛実, あいみ = Aimi"). Lines that are only a name (the game's name box) are
    /// answered straight from this list, and every engine is made to spell the names this way.
    /// </summary>
    public sealed class NameList
    {
        public static readonly NameList Empty = new NameList(new List<KeyValuePair<string, string>>());

        // every Japanese spelling -> English, longest spelling first (so 愛実 is handled before 愛)
        readonly List<KeyValuePair<string, string>> pairs;

        NameList(List<KeyValuePair<string, string>> pairs) { this.pairs = pairs; }

        public bool IsEmpty => pairs.Count == 0;
        public int Count => pairs.Count;

        static readonly string[] Separators = { "=", "＝", "→", "->", "\t" };

        public static NameList Parse(string text)
        {
            var map = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var raw in (text ?? "").Replace("\r", "").Split('\n'))
            {
                string line = raw.Trim();
                if (line.Length == 0 || line.StartsWith("#") || line.StartsWith("//")) continue;
                int at = -1, len = 0;
                foreach (var sep in Separators)
                {
                    int i = line.IndexOf(sep, StringComparison.Ordinal);
                    if (i > 0 && (at < 0 || i < at)) { at = i; len = sep.Length; }
                }
                if (at <= 0) continue;
                string en = line.Substring(at + len).Trim();
                if (en.Length == 0) continue;
                foreach (var jp in line.Substring(0, at).Split(new[] { ',', '、', '，', '/', '／' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    string key = Squash(jp);
                    if (key.Length > 0) map[key] = en;
                }
            }
            return new NameList(map.OrderByDescending(kv => kv.Key.Length).ToList());
        }

        // Spaces inside a name (愛　実) don't matter.
        static string Squash(string s)
        {
            var sb = new StringBuilder(s.Length);
            foreach (char c in s) if (!char.IsWhiteSpace(c)) sb.Append(c);
            return sb.ToString();
        }

        // (Not 「」/『』: a quoted name is someone calling out, which the AI should translate as dialogue.)
        const string Openers = "【［（(〈《＜<〔";
        const string Closers = "】］）)〉》＞>〕：:";

        /// <summary>
        /// If the line is just a name from the list (optionally in brackets, like 【愛実】), gives it with the English name.
        /// </summary>
        public bool TryNameLine(string line, out string replaced)
        {
            replaced = null;
            if (pairs.Count == 0 || string.IsNullOrEmpty(line)) return false;
            string t = line.Trim();
            if (t.Length == 0 || t.Length > 40) return false;
            int a = 0, b = t.Length;
            while (a < b && (Openers.IndexOf(t[a]) >= 0 || char.IsWhiteSpace(t[a]))) a++;
            while (b > a && (Closers.IndexOf(t[b - 1]) >= 0 || char.IsWhiteSpace(t[b - 1]))) b--;
            if (a >= b) return false;
            string core = Squash(t.Substring(a, b - a));
            foreach (var kv in pairs)
                if (string.Equals(kv.Key, core, StringComparison.Ordinal))
                {
                    replaced = t.Substring(0, a).Trim() + kv.Value + t.Substring(b).Trim();
                    return true;
                }
            return false;
        }

        /// <summary>Writes the English names in place of the Japanese ones (for engines that don't take instructions).</summary>
        public string ReplaceIn(string text)
        {
            if (pairs.Count == 0 || string.IsNullOrEmpty(text)) return text;
            foreach (var kv in pairs)
                if (text.IndexOf(kv.Key, StringComparison.Ordinal) >= 0) text = text.Replace(kv.Key, kv.Value);
            return text;
        }

        /// <summary>"愛実 = Aimi" lines for the AI's instructions.</summary>
        public string PromptBlock()
        {
            var sb = new StringBuilder();
            foreach (var kv in pairs.OrderBy(kv => kv.Value, StringComparer.OrdinalIgnoreCase).ThenBy(kv => kv.Key, StringComparer.Ordinal))
                sb.Append(kv.Key).Append(" = ").AppendLine(kv.Value);
            return sb.ToString().TrimEnd();
        }
    }
}
