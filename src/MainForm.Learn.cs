using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Threading.Tasks;

namespace VNHook
{
    // Learning page: readings and word types for a line (offline, UniDic), and what each word means (the AI).
    public sealed partial class MainForm
    {
        const int MeaningCacheSize = 400;
        readonly Dictionary<string, Dictionary<int, string>> meaningCache = new Dictionary<string, Dictionary<int, string>>(StringComparer.Ordinal);
        readonly List<string> meaningOrder = new List<string>();
        readonly Dictionary<string, Task<TranslationService.MeaningResult>> meaningsInFlight = new Dictionary<string, Task<TranslationService.MeaningResult>>(StringComparer.Ordinal);

        void SendLearnInfo()
        {
            string dictError = Learning.Ready();
            var engine = TranslationService.MeaningEngine(S);
            Send("learnInfo", new Dictionary<string, object>
            {
                ["dict"] = dictError == null,
                ["dictError"] = dictError ?? "",
                ["ai"] = engine != null,
                ["engine"] = engine != null ? Engines.ShortName(engine.Value) : "",
            });
        }

        static Dictionary<string, object> MeaningsJson(Dictionary<int, string> m) =>
            m.ToDictionary(kv => kv.Key.ToString(), kv => (object)kv.Value);

        /// <summary>The words of a line with readings and types (plus meanings already looked up).</summary>
        void LearnAnalyze(int id, Dictionary<string, object> d)
        {
            string text = d.Str("text") ?? "";
            Task.Run(() =>
            {
                var res = new Dictionary<string, object>();
                string err = Learning.Ready();
                if (err != null) { res["ok"] = false; res["error"] = err; return res; }
                res["ok"] = true;
                res["words"] = Learning.Analyze(text).Select(Learning.ToJson).Cast<object>().ToList();
                lock (meaningCache)
                {
                    Dictionary<int, string> m;
                    if (meaningCache.TryGetValue(text, out m)) res["meanings"] = MeaningsJson(m);
                }
                return res;
            }).ContinueWith(t => Reply(id, t.IsFaulted
                ? new Dictionary<string, object> { ["ok"] = false, ["error"] = t.Exception.GetBaseException().Message }
                : t.Result));
        }

        readonly Dictionary<string, KeyValuePair<DateTime, string>> meaningErrors = new Dictionary<string, KeyValuePair<DateTime, string>>(StringComparer.Ordinal);

        /// <summary>What each word of a line means there: one AI request per line, remembered while the app runs.</summary>
        Task<TranslationService.MeaningResult> Meanings(string text)
        {
            lock (meaningCache)
            {
                Dictionary<int, string> cached;
                if (meaningCache.TryGetValue(text, out cached))
                {
                    var r = new TranslationService.MeaningResult { Ok = true };
                    foreach (var kv in cached) r.Meanings[kv.Key] = kv.Value;
                    return Task.FromResult(r);
                }
                Task<TranslationService.MeaningResult> task;
                if (meaningsInFlight.TryGetValue(text, out task)) return task;
                task = Task.Run(() =>
                {
                    if (Learning.Ready() != null) return new TranslationService.MeaningResult { Error = "the dictionary isn't available" };
                    var words = Learning.Analyze(text);
                    var list = new List<KeyValuePair<int, string[]>>();
                    for (int i = 0; i < words.Count; i++)
                        if (words[i].Explain) list.Add(new KeyValuePair<int, string[]>(i, new[] { words[i].Text, words[i].Base }));
                    return translator.ExplainWords(text, list);
                }).ContinueWith(t =>
                {
                    var r = t.IsFaulted ? new TranslationService.MeaningResult { Error = t.Exception.GetBaseException().Message } : t.Result;
                    lock (meaningCache)
                    {
                        meaningsInFlight.Remove(text);
                        if (r.Ok)
                        {
                            meaningErrors.Remove(text);
                            if (!meaningCache.ContainsKey(text))
                            {
                                meaningCache[text] = r.Meanings;
                                meaningOrder.Add(text);
                                while (meaningOrder.Count > MeaningCacheSize) { meaningCache.Remove(meaningOrder[0]); meaningOrder.RemoveAt(0); }
                            }
                        }
                        else meaningErrors[text] = new KeyValuePair<DateTime, string>(DateTime.Now, r.Error ?? "");
                    }
                    if (!r.Ok) Ui(() => AppendLog("Word meanings: " + r.Error));
                    return r;
                });
                meaningsInFlight[text] = task;
                return task;
            }
        }

        void LearnExplain(int id, Dictionary<string, object> d)
        {
            string text = d.Str("text") ?? "";
            Meanings(text).ContinueWith(t => Reply(id, new Dictionary<string, object>
            {
                ["ok"] = t.Result.Ok, ["error"] = t.Result.Error ?? "", ["by"] = t.Result.By ?? "", ["meanings"] = MeaningsJson(t.Result.Meanings),
            }));
        }

        // ------------------------------------------------------------------ word card over the game ("Apply to game")

        WordCard wordCard;
        string cardLine = "", cardWordsFor;
        int cardIndex = -1;
        Rectangle cardWord, cardGame;
        List<LearnWord> cardWords;

        void OnOverlayWord(string line, int index, Rectangle word, Rectangle game)
        {
            cardLine = line ?? "";
            cardIndex = index;
            cardWord = word;
            cardGame = game;
            if (index < 0 || !S.LearnInGame || hideOn) { wordCard?.HideCard(); return; }
            if (cardWordsFor != cardLine) { cardWords = Learning.Analyze(cardLine); cardWordsFor = cardLine; }
            if (index >= cardWords.Count) { wordCard?.HideCard(); return; }
            var w = cardWords[index];
            if (w.Explain && S.LearnMeanings && TranslationService.MeaningEngine(S) != null)
            {
                bool known, recentError;
                lock (meaningCache)
                {
                    known = meaningCache.ContainsKey(cardLine);
                    KeyValuePair<DateTime, string> err;
                    recentError = meaningErrors.TryGetValue(cardLine, out err) && (DateTime.Now - err.Key).TotalSeconds < 8;
                }
                if (!known && !recentError)
                {
                    string asked = cardLine;
                    Meanings(asked).ContinueWith(_ => Ui(() => { if (cardLine == asked && cardIndex >= 0) ShowCard(); }));
                }
            }
            ShowCard();
        }

        void ShowCard()
        {
            if (cardIndex < 0 || cardWords == null || cardIndex >= cardWords.Count) return;
            var w = cardWords[cardIndex];
            string meaning = null, note = null;
            if (w.Explain && S.LearnMeanings)
            {
                var engine = TranslationService.MeaningEngine(S);
                Dictionary<int, string> m;
                bool pending;
                KeyValuePair<DateTime, string> err;
                bool failed;
                lock (meaningCache)
                {
                    meaningCache.TryGetValue(cardLine, out m);
                    pending = meaningsInFlight.ContainsKey(cardLine);
                    failed = meaningErrors.TryGetValue(cardLine, out err);
                }
                if (m != null && m.TryGetValue(cardIndex, out meaning)) { }
                else if (engine == null) note = "Meanings need an AI model (Claude or an AI model via API).";
                else if (pending) note = "Asking " + Engines.ShortName(engine.Value) + " what the words mean窶ｦ";
                else if (failed) note = "Couldn't look it up: " + err.Value;
                else if (m != null) note = "No meaning came back for this word.";
            }
            if (wordCard == null || wordCard.IsDisposed) wordCard = new WordCard(() => S);
            wordCard.ShowWord(w, meaning, note, cardWord, cardGame);
        }
    }
}
