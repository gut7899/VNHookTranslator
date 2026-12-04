using System;
using System.Text;

namespace VNHook
{
    /// <summary>Small text helpers for what the hooks send: repeated-text clean-up and telling names / static text apart.</summary>
    public static class TextClean
    {
        /// <summary>
        /// Undoes the usual "drawn several times" hook artefacts: every character repeated the same number of times
        /// (「「「真真真…) and the whole text repeated (愛実愛実愛実…). Anything else is returned unchanged.
        /// </summary>
        public static string Collapse(string s)
        {
            if (string.IsNullOrEmpty(s)) return s ?? "";
            s = CollapseChars(s);
            return CollapseWhole(s);
        }

        /// <summary>Only the per-character repetition (safe for dialogue: needs a long text where every character repeats).</summary>
        public static string CollapseChars(string s)
        {
            if (string.IsNullOrEmpty(s) || s.Length < 6) return s ?? "";
            for (int n = 6; n >= 2; n--)
            {
                if (s.Length % n != 0) continue;
                bool all = true;
                for (int i = 0; i < s.Length && all; i += n)
                    for (int k = 1; k < n; k++)
                        if (s[i + k] != s[i]) { all = false; break; }
                if (!all) continue;
                var sb = new StringBuilder(s.Length / n);
                for (int i = 0; i < s.Length; i += n) sb.Append(s[i]);
                return sb.ToString();
            }
            return s;
        }

        /// <summary>
        /// The text repeated at the end (愛実愛実真奈美真奈美 → 真奈美): when two names were drawn before the hook sent
        /// anything, the last one is the one on screen now. Null when the end isn't a repetition.
        /// </summary>
        public static string LastRepeated(string s)
        {
            if (string.IsNullOrEmpty(s)) return null;
            for (int len = 1; len <= 12 && len * 2 <= s.Length; len++)
            {
                string u = s.Substring(s.Length - len);
                if (s.EndsWith(u + u, StringComparison.Ordinal)) return u;
            }
            return null;
        }

        static string CollapseWhole(string s)
        {
            if (s.Length < 2) return s;
            for (int len = 1; len <= s.Length / 2; len++)
            {
                if (s.Length % len != 0) continue;
                bool same = true;
                for (int i = len; i < s.Length && same; i++) if (s[i] != s[i % len]) same = false;
                if (same) return s.Substring(0, len);
            }
            return s;
        }

        /// <summary>Has kana or kanji: Japanese text worth translating ("No.16No.13…" isn't).</summary>
        public static bool HasJapanese(string s)
        {
            foreach (char c in s ?? "")
                if ((c >= '぀' && c <= 'ヿ') || (c >= '一' && c <= '鿿') || (c >= '㐀' && c <= '䶿') || (c >= 'ｦ' && c <= 'ﾝ')) return true;
            return false;
        }

        const string SentenceMarks = "。、，．！？!?「」『』（）()…‥―～〜：:；;\"“”";

        /// <summary>Looks like a character name: short, no sentence punctuation, has letters/kana/kanji.</summary>
        public static bool LooksLikeName(string s)
        {
            s = (s ?? "").Trim().Trim('　', '【', '】', '［', '］', '〈', '〉', '《', '》');
            if (s.Length == 0 || s.Length > 12) return false;
            bool letter = false;
            foreach (char c in s)
            {
                if (SentenceMarks.IndexOf(c) >= 0 || char.IsDigit(c) || c == '\n') return false;
                if (char.IsLetter(c)) letter = true;
            }
            return letter;
        }

        /// <summary>
        /// Looks like static text (menus, settings, save panels): a short label with no sentence punctuation or quotes.
        /// </summary>
        public static bool LooksStatic(string s)
        {
            s = (s ?? "").Trim();
            if (s.Length == 0 || s.Length > 24 || s.IndexOf('\n') >= 0) return false;
            foreach (char c in "。！？!?「」『』…‥―") if (s.IndexOf(c) >= 0) return false;
            return true;
        }
    }
}
