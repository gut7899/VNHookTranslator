using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace VNHook
{
    /// <summary>A word of a line as the Learning page shows it.</summary>
    public sealed class LearnWord
    {
        public string Lead = "";        // spaces before it
        public string Text = "";        // as written
        public string Kind = "other";   // colour class: noun, name, verb, adj, adv, part, aux, ...
        public string Reading = "";     // hiragana, only for words with kanji
        public List<string[]> Ruby;     // [text, reading] pieces: the reading sits over the kanji only
        public string Base = "", BaseReading = "";
        public string Pos = "", Form = "", Type = "";
        public bool Explain;            // gets a meaning from the AI (not punctuation or spaces)
        public bool Break;              // a line break
    }

    /// <summary>
    /// Japanese reading aids: splits a line into words with UniDic (bundled in unidic\), works out the readings
    /// (furigana over the kanji only), the word types in English and the dictionary forms.
    /// </summary>
    public static class Learning
    {
        static readonly object gate = new object();
        static Mecab tagger;
        static string loadError;

        public static string DictionaryDir => Path.Combine(AppSettings.AppDir, "unidic");

        /// <summary>Opens the dictionary the first time it is needed. Null when it works, else why it doesn't.</summary>
        public static string Ready()
        {
            lock (gate)
            {
                if (tagger != null) return null;
                if (loadError != null) return loadError;
                try { tagger = new Mecab(DictionaryDir); return null; }
                catch (Exception ex) { loadError = ex.Message; return loadError; }
            }
        }

        // UniDic gives these their formal readings; in a game they are nearly always read the everyday way.
        static readonly Dictionary<string, string> Everyday = new Dictionary<string, string>
        {
            ["私"] = "わたし", ["日本"] = "にほん", ["日本語"] = "にほんご", ["日本人"] = "にほんじん",
        };

        public static List<LearnWord> Analyze(string text)
        {
            var words = new List<LearnWord>();
            if (string.IsNullOrEmpty(text) || Ready() != null) return words;
            var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
            for (int li = 0; li < lines.Length; li++)
            {
                if (li > 0) words.Add(new LearnWord { Text = "\n", Kind = "space", Break = true });
                string line = lines[li];
                string trimmed = line.TrimEnd();
                List<Morph> morphs;
                try { morphs = tagger.Parse(trimmed); }
                catch { morphs = new List<Morph> { new Morph { Surface = trimmed, Unknown = true } }; }
                foreach (var m in morphs) words.Add(ToWord(m));
                if (trimmed.Length < line.Length) words.Add(new LearnWord { Text = line.Substring(trimmed.Length), Kind = "space" });
            }
            return words;
        }

        static LearnWord ToWord(Morph m)
        {
            string p1 = m.F(0), p2 = m.F(1), p3 = m.F(2), p4 = m.F(3);
            var w = new LearnWord { Lead = m.Lead, Text = m.Surface, Kind = Kind(p1, p2, p3) };
            if (w.Text.Length == 0) { w.Kind = "space"; return w; }
            w.Explain = w.Kind != "sym" && w.Kind != "space" && w.Text.Trim().Length > 0;
            if (m.Unknown) { w.Pos = Describe(p1, p2, p3, p4); w.Type = "not in the dictionary"; return w; }

            string kana = m.F(17);
            string reading;
            if (!Everyday.TryGetValue(w.Text, out reading)) reading = Hiragana(kana);
            if (HasKanji(w.Text) && reading.Length > 0)
            {
                w.Reading = reading;
                w.Ruby = Furigana(w.Text, reading);
            }
            string orthBase = m.F(10);
            w.Base = orthBase.Length > 0 ? orthBase : m.F(7);
            if (w.Base == w.Text) w.Base = "";
            if (w.Base.Length > 0)
            {
                string br;
                if (!Everyday.TryGetValue(w.Base, out br)) br = Hiragana(m.F(18));
                w.BaseReading = HasKanji(w.Base) ? br : "";
            }
            w.Pos = Describe(p1, p2, p3, p4);
            w.Form = FormName(m.F(5));
            w.Type = ConjugationType(m.F(4));
            return w;
        }

        // ------------------------------------------------------------------ word types

        static string Kind(string p1, string p2, string p3)
        {
            switch (p1)
            {
                case "名詞": return p2 == "固有名詞" ? "name" : p2 == "数詞" ? "num" : "noun";
                case "代名詞": return "pron";
                case "動詞": return "verb";
                case "形容詞": return "adj";
                case "形状詞": return "adjn";
                case "連体詞": return "prenoun";
                case "副詞": return "adv";
                case "接続詞": return "conj";
                case "感動詞": return "interj";
                case "助詞": return "part";
                case "助動詞": return "aux";
                case "接頭辞": return "prefix";
                case "接尾辞": return "suffix";
                case "補助記号": case "記号": return "sym";
                case "空白": return "space";
            }
            return "other";
        }

        static string Describe(string p1, string p2, string p3, string p4)
        {
            switch (p1)
            {
                case "名詞":
                    if (p2 == "固有名詞")
                    {
                        if (p3 == "人名") return p4 == "姓" ? "Name · family name" : p4 == "名" ? "Name · given name" : "Name · person";
                        if (p3 == "地名") return "Name · place";
                        return "Proper noun";
                    }
                    if (p2 == "数詞") return "Number";
                    if (p2 == "助動詞語幹") return "Noun · auxiliary stem";
                    if (p3 == "サ変可能") return "Noun · takes する (verb noun)";
                    if (p3 == "形状詞可能") return "Noun · can be a な-adjective";
                    if (p3 == "副詞可能") return "Noun · can be an adverb";
                    if (p3 == "助数詞可能" || p3 == "助数詞") return "Noun · counter";
                    return "Noun";
                case "代名詞": return "Pronoun";
                case "動詞": return p2 == "非自立可能" ? "Verb · can be a helper verb" : "Verb";
                case "形容詞": return p2 == "非自立可能" ? "い-adjective · can be a helper" : "い-adjective";
                case "形状詞": return p2 == "タリ" ? "たる-adjective" : p2 == "助動詞語幹" ? "な-adjective · auxiliary stem" : "な-adjective";
                case "連体詞": return "Pre-noun adjective (always before a noun)";
                case "副詞": return "Adverb";
                case "接続詞": return "Conjunction";
                case "感動詞": return p2 == "フィラー" ? "Filler word" : "Interjection";
                case "助詞":
                    switch (p2)
                    {
                        case "格助詞": return "Particle · case (marks the word's role)";
                        case "係助詞": return "Particle · topic / emphasis";
                        case "副助詞": return "Particle · adverbial (only, about, even…)";
                        case "接続助詞": return "Particle · joins clauses";
                        case "終助詞": return "Particle · sentence ending (tone)";
                        case "準体助詞": return "Particle · turns a phrase into a noun";
                    }
                    return "Particle";
                case "助動詞": return "Auxiliary (tense, politeness, negation…)";
                case "接頭辞": return "Prefix";
                case "接尾辞":
                    switch (p2)
                    {
                        case "名詞的": return p3 == "助数詞" ? "Suffix · counter" : "Suffix (makes a noun)";
                        case "形容詞的": return "Suffix (makes an い-adjective)";
                        case "動詞的": return "Suffix (makes a verb)";
                        case "形状詞的": return "Suffix (makes a な-adjective)";
                    }
                    return "Suffix";
                case "補助記号": return "Punctuation";
                case "記号": return "Symbol";
                case "空白": return "Space";
            }
            return p1.Length > 0 ? p1 : "Unknown";
        }

        static string FormName(string cForm)
        {
            if (cForm.Length == 0) return "";
            string main = cForm.Split('-')[0], sub = cForm.Contains("-") ? cForm.Substring(cForm.IndexOf('-') + 1) : "";
            string s;
            switch (main)
            {
                case "語幹": s = "stem"; break;
                case "未然形": s = "negative stem (before ない, う…)"; break;
                case "意志推量形": s = "volitional (let's… / probably)"; break;
                case "連用形": s = "continuative (ます-stem)"; break;
                case "終止形": s = "plain form (ends the sentence)"; break;
                case "連体形": s = "attributive (before a noun)"; break;
                case "仮定形": s = "conditional (ば-form)"; break;
                case "命令形": s = "imperative"; break;
                case "已然形": s = "realis (classical)"; break;
                case "ク語法": s = "nominal (classical ～く)"; break;
                default: s = main; break;
            }
            if (sub.Contains("音便") || sub == "促音便" || sub == "撥音便") s += ", sound change before て/た";
            else if (sub == "融合") s += ", contracted";
            else if (sub == "省略") s += ", shortened";
            return s;
        }

        static string ConjugationType(string cType)
        {
            if (cType.Length == 0) return "";
            if (cType.StartsWith("五段")) return "godan (う-verb)";
            if (cType.StartsWith("上一段") || cType.StartsWith("下一段")) return "ichidan (る-verb)";
            if (cType.StartsWith("カ行変格")) return "irregular (来る)";
            if (cType.StartsWith("サ行変格")) return "irregular (する)";
            if (cType.StartsWith("形容詞")) return "い-adjective";
            if (cType.StartsWith("助動詞")) return "";
            return "";
        }

        // ------------------------------------------------------------------ readings

        static bool IsKanji(char c) =>
            (c >= '一' && c <= '鿿') || (c >= '㐀' && c <= '䶿') || (c >= '豈' && c <= '﫿') ||
            c == '々' || c == '〆' || c == 'ヶ' || c == 'ヵ' || char.IsSurrogate(c);

        static bool IsKana(char c) => (c >= 'ぁ' && c <= 'ゟ') || (c >= '゠' && c <= 'ヿ' && c != 'ヶ' && c != 'ヵ');

        public static bool HasKanji(string s) => s.Any(IsKanji);

        /// <summary>Katakana to hiragana (ー and other characters stay as they are).</summary>
        public static string Hiragana(string s)
        {
            var sb = new StringBuilder(s.Length);
            foreach (char c in s) sb.Append(c >= 'ァ' && c <= 'ヶ' ? (char)(c - 0x60) : c);
            return sb.ToString();
        }

        /// <summary>
        /// Puts the reading over the kanji only: 取り扱い + とりあつかい → 取(と) り 扱(あつか) い. When the kana in the
        /// word don't line up with the reading, the whole word gets the whole reading.
        /// </summary>
        public static List<string[]> Furigana(string text, string reading)
        {
            var runs = new List<KeyValuePair<string, bool>>();   // text, needs a reading
            var cur = new StringBuilder();
            bool curKanji = false;
            foreach (char c in text)
            {
                bool k = !IsKana(c);
                if (cur.Length > 0 && k != curKanji) { runs.Add(new KeyValuePair<string, bool>(cur.ToString(), curKanji)); cur.Clear(); }
                cur.Append(c);
                curKanji = k;
            }
            if (cur.Length > 0) runs.Add(new KeyValuePair<string, bool>(cur.ToString(), curKanji));

            if (Hiragana(text) == reading) return null;
            if (runs.Count > 1)
            {
                var pattern = new StringBuilder("^");
                foreach (var r in runs) pattern.Append(r.Value ? "(.+?)" : Regex.Escape(Hiragana(r.Key)));
                pattern.Append('$');
                var m = Regex.Match(reading, pattern.ToString());
                if (m.Success)
                {
                    var parts = new List<string[]>();
                    int g = 1;
                    foreach (var r in runs) parts.Add(r.Value ? new[] { r.Key, m.Groups[g++].Value } : new[] { r.Key, "" });
                    return parts;
                }
            }
            return new List<string[]> { new[] { text, reading } };
        }

        // ------------------------------------------------------------------ page data

        public static Dictionary<string, object> ToJson(LearnWord w)
        {
            var d = new Dictionary<string, object> { ["s"] = w.Text, ["c"] = w.Kind };
            if (w.Lead.Length > 0) d["lead"] = w.Lead;
            if (w.Break) d["br"] = true;
            if (w.Ruby != null) d["f"] = w.Ruby.Select(p => (object)new List<object> { p[0], p[1] }).ToList();
            if (w.Reading.Length > 0) d["r"] = w.Reading;
            if (w.Base.Length > 0) d["b"] = w.Base;
            if (w.BaseReading.Length > 0) d["br2"] = w.BaseReading;
            if (w.Pos.Length > 0) d["pos"] = w.Pos;
            if (w.Form.Length > 0) d["form"] = w.Form;
            if (w.Type.Length > 0) d["type"] = w.Type;
            if (w.Explain) d["x"] = true;
            return d;
        }
    }
}
