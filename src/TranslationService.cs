using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace VNHook
{
    /// <summary>A line as shown in the Live list. Status/Translation change while it is being translated.</summary>
    public sealed class LiveLine
    {
        public DateTime Time = DateTime.Now;
        public string Origin = "";          // "game", "window", "retranslate"
        public string Original = "";
        public string Translation = "";
        public string Status = "";
        public bool Failed;
    }

    public sealed class TranslateOutcome
    {
        public bool Ok;
        public string Translation = "";
        public string Error = "";
        public static readonly TranslateOutcome None = new TranslateOutcome();
    }

    public sealed class UsageInfo
    {
        public double? FiveHour;
        public double? Week;
        public DateTime? FiveHourResets, WeekResets;
        public string Status;
        public DateTime At = DateTime.Now;

        /// <summary>True when Claude refused because a plan limit is used up.</summary>
        public bool LimitReached => Status == "rejected" || (FiveHour ?? 0) >= 0.995 || (Week ?? 0) >= 0.995;

        /// <summary>When requests should work again (the later of the exhausted windows), if known.</summary>
        public DateTime? ResumeAt
        {
            get
            {
                if ((Week ?? 0) >= 0.995 && WeekResets.HasValue) return WeekResets;
                if (FiveHourResets.HasValue && ((FiveHour ?? 0) >= 0.995 || Status == "rejected")) return FiveHourResets;
                return FiveHourResets ?? WeekResets;
            }
        }
    }

    /// <summary>
    /// Turns original lines into translations: translation file first, then Claude (via the CLI) with a small
    /// queue, de-duplication of identical in-flight lines, and a rolling window of recent lines as context.
    /// </summary>
    public sealed class TranslationService
    {
        sealed class Job
        {
            public string Text, Key;
            public TranslationProject Project;
            public LiveLine Live;
            public List<KeyValuePair<string, string>> Context;
            public TaskCompletionSource<TranslateOutcome> Tcs;
        }

        sealed class Recent { public string Original; public string Translation = ""; }

        readonly Func<AppSettings> settings;
        readonly object gate = new object();
        readonly Dictionary<string, Job> inflight = new Dictionary<string, Job>(StringComparer.Ordinal);
        readonly List<Job> waiting = new List<Job>();
        readonly List<Recent> recent = new List<Recent>();
        int running;

        public volatile TranslationProject Project;
        public volatile UsageInfo LastUsage;
        public volatile string LastError = "";
        int consecutiveFailures;
        public int ConsecutiveFailures => consecutiveFailures;

        public event Action<LiveLine> LineChanged;
        public event Action<string> Log;
        public event Action<UsageInfo> Usage;

        public TranslationService(Func<AppSettings> settings) { this.settings = settings; }

        public int Running { get { lock (gate) return running; } }
        public int Waiting { get { lock (gate) return waiting.Count; } }

        public bool TryCached(string text, out string translation)
        {
            translation = null;
            var p = Project;
            return p != null && p.TryGet(text, out translation);
        }

        /// <summary>While true (automation), nothing is dropped from the queue and lines are translated oldest first.</summary>
        public volatile bool KeepQueue;

        public bool IsInFlight(string text)
        {
            string key = TranslationProject.Normalize(text);
            lock (gate) return inflight.ContainsKey(key);
        }

        /// <summary>Forget earlier errors/limit info (after waiting for a usage limit to reset).</summary>
        public void ResetFailureState()
        {
            System.Threading.Interlocked.Exchange(ref consecutiveFailures, 0);
            LastUsage = null;
            LastError = "";
        }

        /// <summary>Forget lines that are still waiting for a free Claude worker (e.g. the player is skipping).</summary>
        public int DropWaiting(string why)
        {
            List<Job> dropped;
            lock (gate)
            {
                dropped = waiting.ToList();
                waiting.Clear();
                foreach (var j in dropped) inflight.Remove(j.Key);
            }
            foreach (var d in dropped)
            {
                d.Live.Status = why;
                Raise(d.Live);
                d.Tcs.TrySetResult(TranslateOutcome.None);
            }
            return dropped.Count;
        }

        /// <summary>Starts a Claude process in the background so the next line doesn't pay the 1-2 s start-up cost.</summary>
        public void Prewarm()
        {
            var s = settings();
            var project = Project;
            if (!s.UseClaude || project == null || Kind(s.Engine) != EngineKind.Claude) return;
            System.Threading.Tasks.Task.Run(() =>
            {
                try
                {
                    string exe = ClaudeCli.Resolve(s.ClaudePath);
                    if (exe == null) return;
                    ClaudePool.Prewarm(exe, s.Model, s.Effort, SystemPromptFile(s, project), AppSettings.CacheDir);
                }
                catch (Exception ex) { Log?.Invoke("Could not start Claude in the background: " + ex.Message); }
            });
        }

        static Task<TranslateOutcome> Done(TranslateOutcome o) => Task.FromResult(o);

        /// <summary>Translate a line coming from the game (origin "game") or a non-embeddable thread ("window").</summary>
        public Task<TranslateOutcome> Request(string text, string origin)
        {
            var project = Project;
            string key = TranslationProject.Normalize(text);
            if (key.Length == 0 || project == null) return Done(TranslateOutcome.None);

            // A line that is only a character name from the player's list: answered from the list, no request.
            string name;
            if (project.NameList.TryNameLine(text, out name))
            {
                RememberRecent(text, name); // tells the AI who speaks next
                return Done(new TranslateOutcome { Ok = true, Translation = name });
            }

            var live = new LiveLine { Origin = origin, Original = text };
            string cached;
            if (project.TryGet(text, out cached))
            {
                RememberRecent(text, cached);
                live.Translation = cached;
                live.Status = "from translation file";
                Raise(live);
                return Done(new TranslateOutcome { Ok = true, Translation = cached });
            }

            var s = settings();
            if (!s.UseClaude)
            {
                RememberRecent(text, "");
                live.Status = "not in translation file";
                Raise(live);
                return Done(TranslateOutcome.None);
            }

            lock (gate)
            {
                Job existing;
                if (inflight.TryGetValue(key, out existing)) return existing.Tcs.Task;
            }

            var context = RecentContext(s.ContextLines);
            RememberRecent(text, "");
            return Enqueue(text, key, project, live, context, s);
        }

        /// <summary>
        /// Static text (a menu label, a setting…): translated in the background without being shown as dialogue or
        /// used as context. The result lands in the translation file, so the game shows it the next time it draws it.
        /// </summary>
        public void RequestStatic(string text)
        {
            var project = Project;
            string key = TranslationProject.Normalize(text);
            if (key.Length == 0 || project == null || !settings().UseClaude) return;
            string cached;
            if (project.TryGet(text, out cached)) return;
            bool start;
            lock (staticPending)
            {
                if (!staticPending.Add(text)) return;
                start = !staticFlushing;
                staticFlushing = true;
            }
            // A menu shows many labels at once: gather them for a moment and translate them in one request.
            if (start) Task.Delay(500).ContinueWith(_ => FlushStatic());
        }

        /// <summary>A label the game is waiting for (a choice, a menu item): translated right away, without dialogue context.</summary>
        public Task<TranslateOutcome> TranslateLabel(string text)
        {
            var project = Project;
            string key = TranslationProject.Normalize(text);
            if (key.Length == 0 || project == null) return Done(TranslateOutcome.None);
            string cached;
            if (project.TryGet(text, out cached)) return Done(new TranslateOutcome { Ok = true, Translation = cached });
            lock (gate)
            {
                Job existing;
                if (inflight.TryGetValue(key, out existing)) return existing.Tcs.Task;
            }
            var live = new LiveLine { Origin = "static", Original = text };
            return Enqueue(text, key, project, live, new List<KeyValuePair<string, string>>(), settings());
        }

        readonly HashSet<string> staticPending = new HashSet<string>(StringComparer.Ordinal);
        bool staticFlushing;

        void FlushStatic()
        {
            while (true)
            {
                List<string> batch;
                lock (staticPending)
                {
                    batch = staticPending.Take(40).ToList();
                    foreach (var b in batch) staticPending.Remove(b);
                    if (batch.Count == 0) { staticFlushing = false; return; }
                }
                try
                {
                    var res = TranslateBatch(batch, null);
                    if (res.Lines.Count == 0) Log?.Invoke("Static text could not be translated: " + res.Error);
                }
                catch (Exception ex) { Log?.Invoke("Static text could not be translated: " + ex.Message); }
            }
        }

        /// <summary>Re-translate a line from the translation file (ignores the existing translation).</summary>
        public Task<TranslateOutcome> Retranslate(string text)
        {
            var project = Project;
            string key = TranslationProject.Normalize(text);
            if (key.Length == 0 || project == null) return Done(TranslateOutcome.None);
            lock (gate)
            {
                Job existing;
                if (inflight.TryGetValue(key, out existing)) return existing.Tcs.Task;
            }
            var s = settings();
            var context = project.LinesBefore(text, s.ContextLines)
                .Select(l => new KeyValuePair<string, string>(l.Original, l.Translation)).ToList();
            var live = new LiveLine { Origin = "retranslate", Original = text };
            return Enqueue(text, key, project, live, context, s);
        }

        Task<TranslateOutcome> Enqueue(string text, string key, TranslationProject project, LiveLine live,
            List<KeyValuePair<string, string>> context, AppSettings s)
        {
            var job = new Job
            {
                Text = text, Key = key, Project = project, Live = live, Context = context,
                Tcs = new TaskCompletionSource<TranslateOutcome>(TaskCreationOptions.RunContinuationsAsynchronously),
            };
            var dropped = new List<Job>();
            lock (gate)
            {
                inflight[key] = job;
                waiting.Add(job);
                // When the player skips through text faster than Claude can keep up, drop the oldest
                // waiting lines instead of building an ever-growing backlog (automation keeps everything).
                int maxQueue = Math.Max(1, s.MaxQueue);
                while (!KeepQueue && waiting.Count > maxQueue)
                {
                    var old = waiting[0];
                    waiting.RemoveAt(0);
                    inflight.Remove(old.Key);
                    dropped.Add(old);
                }
            }
            live.Status = "queued";
            Raise(live);
            foreach (var d in dropped)
            {
                d.Live.Status = "skipped (you moved on)";
                Raise(d.Live);
                d.Tcs.TrySetResult(TranslateOutcome.None);
            }
            Pump();
            return job.Tcs.Task;
        }

        void Pump()
        {
            var start = new List<Job>();
            lock (gate)
            {
                int max = Math.Max(1, Math.Min(6, settings().MaxParallel));
                while (running < max && waiting.Count > 0)
                {
                    // Playing: newest first (the line on screen matters most). Automation: oldest first.
                    int i = KeepQueue ? 0 : waiting.Count - 1;
                    var job = waiting[i];
                    waiting.RemoveAt(i);
                    running++;
                    start.Add(job);
                }
            }
            foreach (var j in start) Task.Run(() => Run(j));
        }

        sealed class LineResult { public string Translation, Error = "", By = ""; }

        static EngineKind Kind(int e) => (EngineKind)Math.Max(0, Math.Min(4, e));

        /// <summary>Translates one line with one engine. Never throws.</summary>
        LineResult TranslateLine(EngineKind engine, AppSettings s, TranslationProject project, string text, List<KeyValuePair<string, string>> context)
        {
            var lr = new LineResult();
            var names = project?.NameList ?? NameList.Empty;
            try
            {
                int timeoutMs = Math.Max(10, s.RequestTimeoutSec) * 1000;
                string reply, model;
                if (engine == EngineKind.Claude)
                {
                    string exe = ClaudeCli.Resolve(s.ClaudePath);
                    if (exe == null) { lr.Error = "Claude Code CLI not found. Install it and log in (see the AI tab)."; return lr; }
                    var res = ClaudePool.Ask(exe, s.Model, s.Effort, SystemPromptFile(s, project), BuildPrompt(context, text), AppSettings.CacheDir, timeoutMs);
                    RecordUsage(res);
                    if (!res.Ok) { lr.Error = res.Error; return lr; }
                    reply = res.Text;
                    model = string.IsNullOrEmpty(res.Model) ? s.Model : res.Model;
                }
                else if (engine == EngineKind.Llm)
                {
                    reply = Engines.Chat(s, BuildSystemPrompt(s, project), BuildPrompt(context, text), timeoutMs, out model);
                    // Small local models sometimes forget the <tl> tags: then the whole reply is the translation.
                    if (reply.IndexOf("<tl>", StringComparison.Ordinal) < 0 && reply.Length > 0 && reply.IndexOf('<') < 0) reply = "<tl>" + reply + "</tl>";
                }
                else
                {
                    // Machine translators can't take instructions: put the English names in before sending.
                    string ctx = engine == EngineKind.DeepL && context != null ? string.Join("\n", context.Select(c => names.ReplaceIn(c.Key))) : null;
                    lr.Translation = Engines.Machine(engine, s, new[] { names.ReplaceIn(text) }, ctx, timeoutMs)[0];
                    lr.By = Engines.ShortName(engine);
                    if (lr.Translation.Length == 0) { lr.Translation = null; lr.Error = "empty translation"; }
                    return lr;
                }

                string tl = ExtractTranslation(reply);
                if (tl == null)
                {
                    Log?.Invoke(Engines.ShortName(engine) + " did not return a translation for: " + OneLine(text) + "\r\n    reply: " + OneLine(reply));
                    lr.Error = "no translation in reply";
                    return lr;
                }
                if (!MarkupPreserved(text, tl))
                {
                    Log?.Invoke("Rejected translation that changed [markup]/{markup}: " + OneLine(tl));
                    lr.Error = "translation changed markup";
                    return lr;
                }
                lr.Translation = names.ReplaceIn(tl); // a name the AI left in Japanese
                lr.By = model;
                return lr;
            }
            catch (Exception ex)
            {
                lr.Error = (engine == EngineKind.Claude ? "" : Engines.ShortName(engine) + ": ") + ex.Message;
                return lr;
            }
        }

        /// <summary>AI tab "Test": translates one sentence with the given engine (nothing is saved).</summary>
        public Task<KeyValuePair<bool, string>> TestAsync(EngineKind engine, string text) => Task.Run(() =>
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var r = TranslateLine(engine, settings(), Project, text, new List<KeyValuePair<string, string>>());
            return r.Translation == null
                ? new KeyValuePair<bool, string>(false, r.Error)
                : new KeyValuePair<bool, string>(true, r.Translation + "   — " + r.By + ", " + sw.Elapsed.TotalSeconds.ToString("0.0") + " s");
        });

        void Run(Job job)
        {
            var live = job.Live;
            try
            {
                var s = settings();
                live.Status = "translating…";
                Raise(live);

                var engine = Kind(s.Engine);
                var r = TranslateLine(engine, s, job.Project, job.Text, job.Context);
                if (r.Translation == null && s.FallbackEngine >= 0 && Kind(s.FallbackEngine) != engine)
                {
                    var fb = Kind(s.FallbackEngine);
                    Log?.Invoke(Engines.ShortName(engine) + " failed (" + r.Error + ") — using " + Engines.ShortName(fb) + " instead.");
                    live.Status = "translating with " + Engines.ShortName(fb) + "…";
                    Raise(live);
                    var r2 = TranslateLine(fb, s, job.Project, job.Text, job.Context);
                    if (r2.Translation != null) r = r2;
                    else r.Error += " · " + r2.Error;
                }
                if (r.Translation == null) { Fail(job, r.Error); return; }
                string tl = r.Translation;

                job.Project.Set(job.Text, tl, r.By);
                System.Threading.Interlocked.Exchange(ref consecutiveFailures, 0);
                UpdateRecent(job.Text, tl);
                live.Translation = tl;
                live.Status = "translated in " + (DateTime.Now - live.Time).TotalSeconds.ToString("0.0") + " s";
                Raise(live);
                job.Tcs.TrySetResult(new TranslateOutcome { Ok = true, Translation = tl });
            }
            catch (Exception ex)
            {
                Fail(job, ex.Message);
            }
            finally
            {
                lock (gate)
                {
                    running--;
                    Job cur;
                    if (inflight.TryGetValue(job.Key, out cur) && cur == job) inflight.Remove(job.Key);
                }
                Pump();
            }
        }

        void Fail(Job job, string error)
        {
            LastError = error ?? "";
            System.Threading.Interlocked.Increment(ref consecutiveFailures);
            job.Live.Failed = true;
            job.Live.Status = "failed: " + error;
            Raise(job.Live);
            Log?.Invoke("Translation failed: " + error);
            job.Tcs.TrySetResult(new TranslateOutcome { Error = error });
        }

        void Raise(LiveLine l)
        {
            try { LineChanged?.Invoke(l); } catch { }
        }

        // ------------------------------------------------------------------ context

        void RememberRecent(string original, string translation)
        {
            lock (gate)
            {
                if (recent.Count > 0 && recent[recent.Count - 1].Original == original)
                {
                    if (translation.Length > 0) recent[recent.Count - 1].Translation = translation;
                    return;
                }
                recent.Add(new Recent { Original = original, Translation = translation ?? "" });
                if (recent.Count > 60) recent.RemoveAt(0);
            }
        }

        void UpdateRecent(string original, string translation)
        {
            lock (gate)
                foreach (var r in recent)
                    if (r.Original == original) r.Translation = translation;
        }

        List<KeyValuePair<string, string>> RecentContext(int n)
        {
            lock (gate)
            {
                if (n <= 0) return new List<KeyValuePair<string, string>>();
                return recent.Skip(Math.Max(0, recent.Count - n))
                             .Select(r => new KeyValuePair<string, string>(r.Original, r.Translation)).ToList();
            }
        }

        public void ClearRecent() { lock (gate) recent.Clear(); }

        /// <summary>A name-box line answered from the name list: kept as context so the AI knows who is speaking.</summary>
        public void NoteName(string original, string name) => RememberRecent(original, name ?? "");

        // ------------------------------------------------------------------ collect mode / batches

        public sealed class BatchResult
        {
            public readonly Dictionary<int, string> Lines = new Dictionary<int, string>(); // index in the batch -> translation
            public string Error = "";
        }

        /// <summary>Shows a collected (not yet translated) line in the Live list.</summary>
        public void ShowCollected(string text) => Raise(new LiveLine { Origin = "collect", Original = text, Status = "collected" });

        void RecordUsage(ClaudeResult r)
        {
            if (!(r.FiveHourUsed.HasValue || r.WeekUsed.HasValue || r.LimitStatus != null)) return;
            var u = new UsageInfo
            {
                FiveHour = r.FiveHourUsed, Week = r.WeekUsed, FiveHourResets = r.FiveHourResets,
                WeekResets = r.WeekResets, Status = r.LimitStatus,
            };
            LastUsage = u;
            Usage?.Invoke(u);
        }

        void NoteFailure(string error)
        {
            LastError = error ?? "";
            System.Threading.Interlocked.Increment(ref consecutiveFailures);
        }

        static readonly Regex BatchRegex = new Regex(@"<t\s+n\s*=\s*[""']?(\d+)[""']?\s*>(.*?)</t>", RegexOptions.Singleline | RegexOptions.Compiled);

        /// <summary>
        /// Translates several consecutive lines in one Claude request and saves every line that came back.
        /// Lines missing from the reply are simply not in the result (the caller retries them in smaller pieces).
        /// </summary>
        public BatchResult TranslateBatch(IList<string> originals, List<KeyValuePair<string, string>> context)
        {
            var s = settings();
            var project = Project;
            if (project == null || originals.Count == 0) return new BatchResult { Error = "nothing to translate" };
            var engine = Kind(s.Engine);
            var res = BatchWith(engine, s, project, originals, context);
            if (res.Lines.Count == 0 && s.FallbackEngine >= 0 && Kind(s.FallbackEngine) != engine)
            {
                var fb = Kind(s.FallbackEngine);
                Log?.Invoke(Engines.ShortName(engine) + " failed on a batch (" + res.Error + ") — using " + Engines.ShortName(fb) + " instead.");
                var res2 = BatchWith(fb, s, project, originals, context);
                if (res2.Lines.Count > 0) res = res2;
                else res.Error += " · " + res2.Error;
            }
            if (res.Lines.Count > 0) System.Threading.Interlocked.Exchange(ref consecutiveFailures, 0);
            else NoteFailure(res.Error);
            return res;
        }

        BatchResult BatchWith(EngineKind engine, AppSettings s, TranslationProject project, IList<string> originals, List<KeyValuePair<string, string>> context)
        {
            var res = new BatchResult();
            var names = project.NameList;
            try
            {
                int timeoutMs = (Math.Max(60, s.RequestTimeoutSec) + originals.Count * 3) * 1000;
                if (Engines.IsMachine(engine))
                {
                    string ctx = engine == EngineKind.DeepL && context != null ? string.Join("\n", context.Select(c => names.ReplaceIn(c.Key))) : null;
                    var tls = Engines.Machine(engine, s, originals.Select(names.ReplaceIn).ToList(), ctx, timeoutMs);
                    for (int i = 0; i < tls.Count; i++)
                    {
                        if (tls[i].Length == 0) continue;
                        res.Lines[i] = tls[i];
                        project.Set(originals[i], tls[i], Engines.ShortName(engine));
                        Raise(new LiveLine { Origin = "batch", Original = originals[i], Translation = tls[i], Status = "translated (" + Engines.ShortName(engine) + ")" });
                    }
                    if (res.Lines.Count == 0) res.Error = Engines.ShortName(engine) + " returned nothing";
                    return res;
                }

                string sysFile = null, exe = null;
                if (engine == EngineKind.Claude)
                {
                    exe = ClaudeCli.Resolve(s.ClaudePath);
                    if (exe == null) { res.Error = "Claude Code CLI not found"; return res; }
                    sysFile = SystemPromptFile(s, project, batch: true);
                }

                var sb = new StringBuilder();
                if (context != null && context.Count > 0)
                {
                    sb.AppendLine("<recent>");
                    foreach (var kv in context)
                    {
                        sb.Append("<jp>").Append(kv.Key).AppendLine("</jp>");
                        if (!string.IsNullOrEmpty(kv.Value)) sb.Append("<tl>").Append(kv.Value).AppendLine("</tl>");
                    }
                    sb.AppendLine("</recent>");
                }
                sb.AppendLine("<lines>");
                for (int i = 0; i < originals.Count; i++)
                    sb.Append("<l n=\"").Append(i + 1).Append("\">").Append(originals[i]).AppendLine("</l>");
                sb.Append("</lines>");

                string replyText, model;
                if (engine == EngineKind.Claude)
                {
                    var r = ClaudeCli.Ask(exe, s.Model, s.Effort, sysFile, sb.ToString(), AppSettings.CacheDir, timeoutMs);
                    RecordUsage(r);
                    if (!r.Ok) { res.Error = r.Error; return res; }
                    replyText = r.Text;
                    model = string.IsNullOrEmpty(r.Model) ? s.Model : r.Model;
                }
                else replyText = Engines.Chat(s, BuildSystemPrompt(s, project, batch: true), sb.ToString(), timeoutMs, out model);

                foreach (Match m in BatchRegex.Matches(replyText))
                {
                    int n;
                    if (!int.TryParse(m.Groups[1].Value, out n) || n < 1 || n > originals.Count) continue;
                    string tl = m.Groups[2].Value.Trim();
                    if (tl.Length == 0 || !MarkupPreserved(originals[n - 1], tl)) continue;
                    res.Lines[n - 1] = names.ReplaceIn(tl);
                }
                string by = model + " (batch)";
                foreach (var kv in res.Lines.OrderBy(k => k.Key))
                {
                    project.Set(originals[kv.Key], kv.Value, by);
                    Raise(new LiveLine { Origin = "batch", Original = originals[kv.Key], Translation = kv.Value, Status = "translated (batch)" });
                }

                if (res.Lines.Count == 0)
                {
                    res.Error = Engines.ShortName(engine) + "'s reply had no usable translations";
                    Log?.Invoke("A batch of " + originals.Count + " lines came back without translations: " + OneLine(replyText));
                }
                return res;
            }
            catch (Exception ex)
            {
                res.Error = (engine == EngineKind.Claude ? "" : Engines.ShortName(engine) + ": ") + ex.Message;
                return res;
            }
        }

        // ------------------------------------------------------------------ Learning page: word meanings

        public sealed class MeaningResult
        {
            public bool Ok;
            public string Error = "", By = "";
            public readonly Dictionary<int, string> Meanings = new Dictionary<int, string>();
        }

        /// <summary>The AI model that explains words: the main engine if it is one, else the fallback; null if neither is.</summary>
        public static EngineKind? MeaningEngine(AppSettings s)
        {
            var e = Kind(s.Engine);
            if (!Engines.IsMachine(e)) return e;
            if (s.FallbackEngine >= 0 && !Engines.IsMachine(Kind(s.FallbackEngine))) return Kind(s.FallbackEngine);
            return null;
        }

        static readonly Regex MeaningRegex = new Regex(@"<m\s+n\s*=\s*[""']?(\d+)[""']?\s*>(.*?)</m>", RegexOptions.Singleline | RegexOptions.Compiled);

        /// <summary>
        /// Asks the AI what each word of a line means there. <paramref name="words"/>: word number → (as written,
        /// dictionary form). One request for the whole line. Never throws.
        /// </summary>
        public MeaningResult ExplainWords(string line, IList<KeyValuePair<int, string[]>> words)
        {
            var res = new MeaningResult();
            var s = settings();
            var engine = MeaningEngine(s);
            if (engine == null) { res.Error = "Word meanings need an AI model: pick Claude or an AI model on the AI engine page."; return res; }
            if (words.Count == 0) { res.Ok = true; return res; }
            var project = Project;

            var sb = new StringBuilder();
            sb.Append("<line>").Append(line).AppendLine("</line>");
            string tl;
            if (project != null && project.TryGet(line, out tl) && !string.IsNullOrWhiteSpace(tl))
                sb.Append("<translation>").Append(tl).AppendLine("</translation>");
            sb.AppendLine("<words>");
            foreach (var w in words)
            {
                sb.Append("<w n=\"").Append(w.Key).Append('"');
                if (!string.IsNullOrEmpty(w.Value[1]) && w.Value[1] != w.Value[0]) sb.Append(" base=\"").Append(w.Value[1]).Append('"');
                sb.Append('>').Append(w.Value[0]).AppendLine("</w>");
            }
            sb.Append("</words>");

            try
            {
                int timeoutMs = Math.Max(30, s.RequestTimeoutSec) * 1000;
                string reply;
                if (engine == EngineKind.Claude)
                {
                    string exe = ClaudeCli.Resolve(s.ClaudePath);
                    if (exe == null) { res.Error = "Claude Code CLI not found. Install it and log in (see the AI engine page)."; return res; }
                    var r = ClaudePool.Ask(exe, s.Model, s.Effort, LearnPromptFile(s, project), sb.ToString(), AppSettings.CacheDir, timeoutMs);
                    RecordUsage(r);
                    if (!r.Ok) { res.Error = r.Error; return res; }
                    reply = r.Text;
                    res.By = string.IsNullOrEmpty(r.Model) ? s.Model : r.Model;
                }
                else
                {
                    string model;
                    reply = Engines.Chat(s, BuildLearnPrompt(s, project), sb.ToString(), timeoutMs, out model);
                    res.By = model;
                }
                var wanted = new HashSet<int>(words.Select(w => w.Key));
                foreach (Match m in MeaningRegex.Matches(reply ?? ""))
                {
                    int n;
                    string text = m.Groups[2].Value.Trim();
                    if (int.TryParse(m.Groups[1].Value, out n) && wanted.Contains(n) && text.Length > 0) res.Meanings[n] = text;
                }
                res.Ok = res.Meanings.Count > 0;
                if (!res.Ok)
                {
                    res.Error = "the reply had no word meanings";
                    Log?.Invoke("Word meanings: the reply had none: " + OneLine(reply));
                }
            }
            catch (Exception ex) { res.Error = (engine == EngineKind.Claude ? "" : Engines.ShortName(engine.Value) + ": ") + ex.Message; }
            return res;
        }

        static string BuildLearnPrompt(AppSettings s, TranslationProject p)
        {
            string lang = string.IsNullOrWhiteSpace(s.TargetLanguage) ? "English" : s.TargetLanguage.Trim();
            string title = p != null && !string.IsNullOrWhiteSpace(p.GameTitle) ? " \"" + p.GameTitle.Trim() + "\"" : "";
            var sb = new StringBuilder();
            sb.AppendLine("You help someone who is learning Japanese read the visual novel" + title + ".");
            sb.AppendLine();
            sb.AppendLine("Each message has one line of the game's Japanese text in <line>, sometimes its <translation>, and the words of that line, numbered, in <words> as <w n=\"N\" base=\"dictionary form\">the word as written</w>.");
            sb.AppendLine();
            sb.AppendLine("For every numbered word reply with one <m n=\"N\">…</m> saying, in " + lang + " and in 1 to 6 words, what that word means in this line:");
            sb.AppendLine("- content words: their meaning here (\"to eat\", \"senpai (older schoolmate)\", \"together\", \"want to\").");
            sb.AppendLine("- particles, auxiliaries and endings: what they do here (\"topic marker\", \"object marker\", \"past tense\", \"polite ending\", \"negative\", \"question marker\").");
            sb.AppendLine("- names: the name in Latin letters followed by \"(name)\".");
            sb.AppendLine("Use the same numbers, keep the order, skip none, and reply with nothing else.");
            var nl = p?.NameList;
            if (nl != null && !nl.IsEmpty)
            {
                sb.AppendLine();
                sb.AppendLine("Character names. Always write them exactly like this:");
                sb.AppendLine(nl.PromptBlock());
            }
            return sb.ToString();
        }

        static string LearnPromptFile(AppSettings s, TranslationProject p)
        {
            string text = BuildLearnPrompt(s, p);
            string hash;
            using (var sha = SHA1.Create())
                hash = BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(text))).Replace("-", "").Substring(0, 16);
            string path = Path.Combine(AppSettings.CacheDir, "learn-prompt-" + hash + ".txt");
            if (!File.Exists(path))
            {
                try { FileUtil.WriteAllTextAtomic(path, text); }
                catch (IOException) { if (!File.Exists(path)) throw; }
            }
            return path;
        }

        // ------------------------------------------------------------------ prompts

        public static string BuildSystemPrompt(AppSettings s, TranslationProject p, bool batch = false)
        {
            string lang = string.IsNullOrWhiteSpace(s.TargetLanguage) ? "English" : s.TargetLanguage.Trim();
            string title = p != null && !string.IsNullOrWhiteSpace(p.GameTitle) ? " \"" + p.GameTitle.Trim() + "\"" : "";
            var sb = new StringBuilder();
            if (batch)
            {
                sb.AppendLine("You are translating the script of the Japanese visual novel" + title + " into " + lang + ".");
                sb.AppendLine();
                sb.AppendLine("Each message contains consecutive lines of game text in play order, numbered inside <lines> as <l n=\"1\">…</l>, <l n=\"2\">…</l> and so on. They may be preceded by <recent> lines that came just before, with their translations when available; use those only for context. Translate every numbered line.");
                sb.AppendLine();
                sb.AppendLine("Reply with exactly one <t n=\"N\">translation</t> element per numbered line, using the same numbers, in order, and nothing else. Never merge, split or skip lines.");
            }
            else
            {
                sb.AppendLine("You are translating the Japanese visual novel" + title + " into " + lang + " while the player reads it.");
                sb.AppendLine();
                sb.AppendLine("Each message contains one line of game text inside <line> tags. It may be preceded by <recent> lines that were shown just before it, with their translations when available. Use them only to understand the scene, who is speaking, and to keep names and terms consistent. Translate only the text inside <line>.");
                sb.AppendLine();
                sb.AppendLine("Reply with the translation wrapped in <tl></tl> and nothing else.");
            }
            sb.AppendLine();
            sb.AppendLine("Style:");
            sb.AppendLine("- Natural, fluent " + lang + " that reads like a professional localization. Keep each character's voice, tone and register.");
            sb.AppendLine("- Stay faithful to the meaning. No notes, explanations or romaji.");
            sb.AppendLine("- If the line is only a name or a short label, translate or romanize it consistently.");
            sb.AppendLine("- Use \"double quotes\" in place of 「」 and 'single quotes' in place of 『』.");
            sb.AppendLine("- Copy anything inside [square brackets] or {curly braces} unchanged.");
            sb.AppendLine("- Do not add line breaks that the original does not have.");
            string ctx = p?.Context;
            if (!string.IsNullOrWhiteSpace(ctx))
            {
                sb.AppendLine();
                sb.AppendLine("Notes from the player about this game (characters, names, glossary, preferences). Follow them; they take priority over the style rules above:");
                sb.AppendLine(ctx.Trim());
            }
            var nl = p?.NameList;
            if (nl != null && !nl.IsEmpty)
            {
                sb.AppendLine();
                sb.AppendLine("Character names. Always write them exactly like this:");
                sb.AppendLine(nl.PromptBlock());
            }
            return sb.ToString();
        }

        static string SystemPromptFile(AppSettings s, TranslationProject p, bool batch = false)
        {
            string text = BuildSystemPrompt(s, p, batch);
            string hash;
            using (var sha = SHA1.Create())
                hash = BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(text))).Replace("-", "").Substring(0, 16);
            string path = Path.Combine(AppSettings.CacheDir, "system-prompt-" + hash + ".txt");
            if (!File.Exists(path))
            {
                try { FileUtil.WriteAllTextAtomic(path, text); }
                catch (IOException) { if (!File.Exists(path)) throw; }
            }
            return path;
        }

        static string BuildPrompt(List<KeyValuePair<string, string>> context, string line)
        {
            var sb = new StringBuilder();
            if (context != null && context.Count > 0)
            {
                sb.AppendLine("<recent>");
                foreach (var kv in context)
                {
                    sb.Append("<jp>").Append(kv.Key).AppendLine("</jp>");
                    if (!string.IsNullOrEmpty(kv.Value)) sb.Append("<tl>").Append(kv.Value).AppendLine("</tl>");
                }
                sb.AppendLine("</recent>");
            }
            sb.Append("<line>").Append(line).Append("</line>");
            return sb.ToString();
        }

        static readonly Regex TlRegex = new Regex(@"<tl>(.*?)</tl>", RegexOptions.Singleline | RegexOptions.Compiled);

        public static string ExtractTranslation(string reply)
        {
            if (string.IsNullOrEmpty(reply)) return null;
            var m = TlRegex.Match(reply);
            string t = null;
            if (m.Success) t = m.Groups[1].Value;
            else
            {
                int open = reply.IndexOf("<tl>", StringComparison.Ordinal);
                if (open >= 0) t = reply.Substring(open + 4);
            }
            if (t == null) return null;
            t = t.Trim();
            return t.Length == 0 ? null : t;
        }

        static readonly Regex[] MarkupPatterns = { new Regex(@"\[[^\]]+\]"), new Regex(@"\{[^\}]+\}") };

        static bool MarkupPreserved(string original, string translation)
        {
            foreach (var re in MarkupPatterns)
            {
                var a = new HashSet<string>(re.Matches(original).Cast<Match>().Select(m => m.Value));
                var b = new HashSet<string>(re.Matches(translation).Cast<Match>().Select(m => m.Value));
                if (!a.SetEquals(b)) return false;
            }
            return true;
        }

        public static string OneLine(string s)
        {
            if (s == null) return "";
            s = s.Replace("\r", "").Replace("\n", " ⏎ ");
            return s.Length > 200 ? s.Substring(0, 200) + "…" : s;
        }

        /// <summary>Inserts line breaks so the game's message box doesn't split English words.</summary>
        public static string Wrap(string text, int width)
        {
            if (width <= 0 || string.IsNullOrEmpty(text)) return text;
            var outLines = new List<string>();
            foreach (var para in text.Replace("\r", "").Split('\n'))
            {
                var words = para.Split(' ');
                var cur = new StringBuilder();
                foreach (var w in words)
                {
                    if (cur.Length > 0 && cur.Length + 1 + w.Length > width)
                    {
                        outLines.Add(cur.ToString());
                        cur.Clear();
                    }
                    if (cur.Length > 0) cur.Append(' ');
                    cur.Append(w);
                }
                outLines.Add(cur.ToString());
            }
            return string.Join("\n", outLines);
        }
    }
}
