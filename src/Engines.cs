using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace VNHook
{
    /// <summary>Which service turns Japanese lines into translations.</summary>
    public enum EngineKind { Claude = 0, Llm = 1, DeepL = 2, Google = 3, Microsoft = 4 }

    /// <summary>One OpenAI-compatible endpoint (local Ollama / LM Studio / llama.cpp, or an online API).</summary>
    public sealed class LlmPreset
    {
        public string Name, Url, Model, KeyHint, Help;
        public bool Local;
    }

    /// <summary>
    /// Translation engines other than the Claude CLI: any OpenAI-compatible chat API (local or online) and the
    /// free machine translators (DeepL API Free, Google Translate, Microsoft Translator).
    /// Everything throws <see cref="EngineException"/> with a readable message on failure.
    /// </summary>
    public static class Engines
    {
        public sealed class EngineException : Exception { public EngineException(string m) : base(m) { } }

        public static readonly string[] Names =
        {
            "Claude (your Claude login)",
            "AI model via API — local or online (Ollama, LM Studio, Gemini, Groq…)",
            "DeepL (free API key)",
            "Google Translate (free, no key)",
            "Microsoft Translator (free Azure key)",
        };

        public static string ShortName(EngineKind e)
        {
            switch (e)
            {
                case EngineKind.Claude: return "Claude";
                case EngineKind.Llm: return "AI model";
                case EngineKind.DeepL: return "DeepL";
                case EngineKind.Google: return "Google";
                default: return "Microsoft";
            }
        }

        public static bool IsMachine(EngineKind e) => e == EngineKind.DeepL || e == EngineKind.Google || e == EngineKind.Microsoft;

        public static readonly LlmPreset[] Presets =
        {
            new LlmPreset { Name = "Ollama (local, free)", Url = "http://localhost:11434/v1", Model = "qwen2.5:14b", Local = true,
                Help = "Install Ollama (ollama.com), then in a terminal: ollama pull qwen2.5:14b  (or qwen2.5:7b on weaker GPUs). Ollama runs in the background." },
            new LlmPreset { Name = "LM Studio (local, free)", Url = "http://localhost:1234/v1", Model = "", Local = true,
                Help = "In LM Studio: download a model, open the Developer tab and start the server. Press “Fetch models” to pick the loaded one." },
            new LlmPreset { Name = "llama.cpp server (local, free)", Url = "http://localhost:8080/v1", Model = "local", Local = true,
                Help = "Run llama-server -m model.gguf --port 8080. The model name doesn't matter for llama.cpp." },
            new LlmPreset { Name = "Google Gemini (free tier, key)", Url = "https://generativelanguage.googleapis.com/v1beta/openai", Model = "gemini-2.5-flash",
                KeyHint = "aistudio.google.com → Get API key",
                Help = "Free key from aistudio.google.com. Good quality and fast; the free tier has a per-minute and per-day request limit." },
            new LlmPreset { Name = "Groq (free tier, key)", Url = "https://api.groq.com/openai/v1", Model = "llama-3.3-70b-versatile",
                KeyHint = "console.groq.com → API Keys",
                Help = "Free key from console.groq.com. Very fast; free tier is rate-limited. Press “Fetch models” to see what's available." },
            new LlmPreset { Name = "OpenRouter (free models, key)", Url = "https://openrouter.ai/api/v1", Model = "",
                KeyHint = "openrouter.ai → Keys",
                Help = "Free key from openrouter.ai. Models whose name ends in “:free” cost nothing (limited requests per day)." },
            new LlmPreset { Name = "Custom (any OpenAI-compatible API)", Url = "", Model = "",
                Help = "Any server that speaks the OpenAI /chat/completions API (DeepSeek, OpenAI, Mistral, KoboldCpp, text-generation-webui…)." },
        };

        public static LlmPreset Preset(string name) => Presets.FirstOrDefault(p => p.Name == name) ?? Presets[0];

        // ------------------------------------------------------------------ HTTP

        static Engines()
        {
            try { ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12 | (SecurityProtocolType)12288 /* Tls13 */; }
            catch { ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12; }
            ServicePointManager.DefaultConnectionLimit = Math.Max(ServicePointManager.DefaultConnectionLimit, 16);
            ServicePointManager.Expect100Continue = false;
        }

        static string Http(string method, string url, string body, IDictionary<string, string> headers, int timeoutMs, string contentType = "application/json")
        {
            HttpWebRequest req;
            try { req = (HttpWebRequest)WebRequest.Create(url); }
            catch (Exception ex) { throw new EngineException("Bad address “" + url + "”: " + ex.Message); }
            req.Method = method;
            req.Timeout = req.ReadWriteTimeout = timeoutMs;
            req.UserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/130.0 Safari/537.36";
            req.AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate;
            req.Proxy = WebRequest.DefaultWebProxy;
            if (headers != null) foreach (var h in headers) req.Headers[h.Key] = h.Value;
            try
            {
                if (body != null)
                {
                    var bytes = Encoding.UTF8.GetBytes(body);
                    req.ContentType = contentType;
                    req.ContentLength = bytes.Length;
                    using (var s = req.GetRequestStream()) s.Write(bytes, 0, bytes.Length);
                }
                using (var resp = (HttpWebResponse)req.GetResponse())
                using (var r = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                    return r.ReadToEnd();
            }
            catch (WebException ex)
            {
                var resp = ex.Response as HttpWebResponse;
                if (resp == null)
                {
                    if (ex.Status == WebExceptionStatus.Timeout) throw new EngineException("timed out waiting for " + new Uri(url).Host);
                    if (ex.Status == WebExceptionStatus.ConnectFailure)
                        throw new EngineException("can't connect to " + new Uri(url).GetLeftPart(UriPartial.Authority) +
                                                  (new Uri(url).IsLoopback ? " — is the local AI program (Ollama / LM Studio / llama.cpp) running?" : ""));
                    throw new EngineException(ex.Message);
                }
                string text = "";
                try { using (var r = new StreamReader(resp.GetResponseStream(), Encoding.UTF8)) text = r.ReadToEnd(); } catch { }
                int code = (int)resp.StatusCode;
                // Google's free endpoint answers too many requests with an HTML "Sorry..." page (an IP block, not a real quota).
                if (code == 429 && new Uri(url).Host.EndsWith("googleapis.com", StringComparison.OrdinalIgnoreCase))
                    throw new EngineException("Google is blocking free translations from your connection for a while (too many requests). " +
                                              "It usually lifts within an hour; until then use another engine, or set a different one as the fallback.");
                string detail = ErrorDetail(text);
                string what = code == 401 || code == 403 ? "the API key was refused"
                            : code == 429 ? "rate limit / quota reached"
                            : code == 456 ? "DeepL's monthly character quota is used up (usage limit)"
                            : code == 404 ? "not found (check the address and model name)"
                            : "HTTP " + code;
                throw new EngineException(what + (detail.Length > 0 ? ": " + detail : ""));
            }
        }

        static string ErrorDetail(string body)
        {
            if (string.IsNullOrWhiteSpace(body)) return "";
            if (body.TrimStart().StartsWith("<"))
            {
                // An HTML error page: show its title, never the markup.
                var t = Regex.Match(body, @"<title[^>]*>(.*?)</title>", RegexOptions.Singleline | RegexOptions.IgnoreCase);
                return t.Success ? TranslationService.OneLine(WebUtility.HtmlDecode(t.Groups[1].Value).Trim()) : "";
            }
            try
            {
                var o = Json.Parse(body);
                if (o is List<object> l && l.Count > 0) o = l[0];
                var d = o as Dictionary<string, object>;
                var err = d?.Obj("error");
                string m = err?.Str("message") ?? d?.Str("message") ?? d?.Str("error") ?? d?.Str("detail");
                if (!string.IsNullOrEmpty(m)) return TranslationService.OneLine(m);
            }
            catch { }
            return TranslationService.OneLine(body);
        }

        // ------------------------------------------------------------------ LLM (OpenAI-compatible)

        static string Endpoint(string baseUrl, string path)
        {
            string b = (baseUrl ?? "").Trim().TrimEnd('/');
            if (b.Length == 0) throw new EngineException("No API address set (AI tab).");
            if (b.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase)) b = b.Substring(0, b.Length - "/chat/completions".Length);
            if (!b.StartsWith("http", StringComparison.OrdinalIgnoreCase)) b = "http://" + b;
            return b + path;
        }

        static Dictionary<string, string> AuthHeaders(string key, string url)
        {
            var h = new Dictionary<string, string>();
            if (!string.IsNullOrWhiteSpace(key)) h["Authorization"] = "Bearer " + key.Trim();
            if (url.IndexOf("openrouter.ai", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                h["HTTP-Referer"] = "https://github.com/";
                h["X-Title"] = "VN Hook Translator";
            }
            return h;
        }

        static readonly Regex ThinkRegex = new Regex(@"<think(?:ing)?>.*?</think(?:ing)?>", RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.Compiled);

        /// <summary>Sends one chat request and returns the reply text (reasoning blocks removed).</summary>
        public static string Chat(AppSettings s, string system, string user, int timeoutMs, out string model)
        {
            model = (s.LlmModel ?? "").Trim();
            string url = Endpoint(s.LlmUrl, "/chat/completions");
            var body = new Dictionary<string, object>
            {
                ["model"] = model.Length > 0 ? model : "local",
                ["messages"] = new List<object>
                {
                    new Dictionary<string, object> { ["role"] = "system", ["content"] = system },
                    new Dictionary<string, object> { ["role"] = "user", ["content"] = user },
                },
                ["temperature"] = Math.Max(0, Math.Min(2, s.LlmTemperature)),
                ["stream"] = false,
            };
            string text = Http("POST", url, Json.Serialize(body, false), AuthHeaders(s.LlmKey, url), timeoutMs);
            Dictionary<string, object> d;
            try { d = Json.ParseObject(text); }
            catch { throw new EngineException("the API's reply wasn't JSON: " + TranslationService.OneLine(text)); }
            var choices = d.Arr("choices");
            var msg = (choices != null && choices.Count > 0 ? choices[0] as Dictionary<string, object> : null)?.Obj("message");
            if (msg == null) throw new EngineException("no answer in the reply" + (ErrorDetail(text) is string e && e.Length > 0 ? ": " + e : ""));
            string reply = msg.Str("content") ?? "";
            string m2 = d.Str("model");
            if (!string.IsNullOrEmpty(m2)) model = m2;
            reply = ThinkRegex.Replace(reply, "");
            int close = reply.LastIndexOf("</think>", StringComparison.OrdinalIgnoreCase);
            if (close >= 0) reply = reply.Substring(close + 8);
            return reply.Trim();
        }

        public static List<string> ListModels(string baseUrl, string key)
        {
            string url = Endpoint(baseUrl, "/models");
            string text = Http("GET", url, null, AuthHeaders(key, url), 15000);
            var d = Json.ParseObject(text);
            var list = d.Arr("data") ?? d.Arr("models") ?? new List<object>();
            return list.OfType<Dictionary<string, object>>()
                       .Select(m => m.Str("id") ?? m.Str("name") ?? "")
                       .Select(id => id.StartsWith("models/") ? id.Substring(7) : id)
                       .Where(id => id.Length > 0).Distinct().OrderBy(id => id, StringComparer.OrdinalIgnoreCase).ToList();
        }

        // ------------------------------------------------------------------ machine translators

        static readonly Dictionary<string, string> LangCodes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["english"] = "en", ["chinese"] = "zh", ["simplified chinese"] = "zh", ["traditional chinese"] = "zh-TW", ["korean"] = "ko",
            ["spanish"] = "es", ["french"] = "fr", ["german"] = "de", ["italian"] = "it", ["portuguese"] = "pt", ["brazilian portuguese"] = "pt",
            ["russian"] = "ru", ["polish"] = "pl", ["dutch"] = "nl", ["turkish"] = "tr", ["indonesian"] = "id", ["vietnamese"] = "vi",
            ["thai"] = "th", ["arabic"] = "ar", ["ukrainian"] = "uk", ["czech"] = "cs", ["swedish"] = "sv", ["romanian"] = "ro",
            ["hungarian"] = "hu", ["greek"] = "el", ["finnish"] = "fi", ["danish"] = "da", ["norwegian"] = "nb",
        };

        static string LangCode(string language)
        {
            string l = (language ?? "").Trim();
            if (l.Length == 0) return "en";
            string code;
            if (LangCodes.TryGetValue(l, out code)) return code;
            if (Regex.IsMatch(l, @"^[A-Za-z]{2}(-[A-Za-z]{2,4})?$")) return l;
            return "en";
        }

        static string DeepLTarget(string code)
        {
            switch (code.ToLowerInvariant())
            {
                case "en": return "EN-US";
                case "pt": return "PT-BR";
                case "zh": return "ZH-HANS";
                case "zh-tw": return "ZH-HANT";
                default: return code.ToUpperInvariant();
            }
        }

        /// <summary>Translates texts with a machine translator, one result per input, in order.</summary>
        static List<string> MachineRaw(EngineKind e, AppSettings s, List<string> texts, string context, int timeoutMs)
        {
            string to = LangCode(s.TargetLanguage);
            var result = new List<string>();
            if (texts.Count == 0) return result;
            switch (e)
            {
                case EngineKind.Google:
                    foreach (var t in texts)
                    {
                        string url = "https://translate.googleapis.com/translate_a/single?client=gtx&sl=ja&tl=" + Uri.EscapeDataString(to) +
                                     "&dt=t&q=" + Uri.EscapeDataString(t);
                        string text = Http("GET", url, null, null, timeoutMs);
                        var arr = Json.Parse(text) as List<object>;
                        var parts = arr != null && arr.Count > 0 ? arr[0] as List<object> : null;
                        if (parts == null) throw new EngineException("Google's reply had no translation");
                        result.Add(string.Concat(parts.OfType<List<object>>().Select(p => p.Count > 0 ? p[0] as string : "")));
                    }
                    return result;

                case EngineKind.DeepL:
                {
                    string key = (s.DeepLKey ?? "").Trim();
                    if (key.Length == 0) throw new EngineException("no DeepL API key set (AI tab) — get a free one at deepl.com/pro-api");
                    string url = (key.EndsWith(":fx") ? "https://api-free.deepl.com" : "https://api.deepl.com") + "/v2/translate";
                    var body = new Dictionary<string, object>
                    {
                        ["text"] = texts.Cast<object>().ToList(),
                        ["source_lang"] = "JA",
                        ["target_lang"] = DeepLTarget(to),
                    };
                    if (!string.IsNullOrEmpty(context)) body["context"] = context;
                    string text = Http("POST", url, Json.Serialize(body, false), new Dictionary<string, string> { ["Authorization"] = "DeepL-Auth-Key " + key }, timeoutMs);
                    var list = Json.ParseObject(text).Arr("translations");
                    if (list == null || list.Count != texts.Count) throw new EngineException("DeepL returned " + (list?.Count ?? 0) + " translations for " + texts.Count + " lines");
                    return list.Select(x => (x as Dictionary<string, object>).Str("text") ?? "").ToList();
                }

                default: // Microsoft Translator (Azure AI Translator, free F0 tier: 2 million characters a month)
                {
                    string key = (s.MsKey ?? "").Trim();
                    if (key.Length == 0) throw new EngineException("no Microsoft Translator key set (AI tab) — create a free Translator resource in the Azure portal");
                    string url = "https://api.cognitive.microsofttranslator.com/translate?api-version=3.0&from=ja&to=" + Uri.EscapeDataString(to);
                    var headers = new Dictionary<string, string> { ["Ocp-Apim-Subscription-Key"] = key };
                    if (!string.IsNullOrWhiteSpace(s.MsRegion)) headers["Ocp-Apim-Subscription-Region"] = s.MsRegion.Trim();
                    var body = texts.Select(t => (object)new Dictionary<string, object> { ["Text"] = t }).ToList();
                    string text = Http("POST", url, Json.Serialize(body, false), headers, timeoutMs);
                    var list = Json.Parse(text) as List<object>;
                    if (list == null || list.Count != texts.Count) throw new EngineException("Microsoft returned no translation");
                    return list.Select(x => ((x as Dictionary<string, object>).Arr("translations")?.FirstOrDefault() as Dictionary<string, object>).Str("text") ?? "").ToList();
                }
            }
        }

        static readonly Regex MarkupSplit = new Regex(@"(\[[^\]]+\]|\{[^\}]+\}|\r?\n)", RegexOptions.Compiled);

        /// <summary>
        /// Machine-translates lines while keeping [markup], {markup} and line breaks exactly as they are:
        /// only the text between them is sent, and the pieces are put back together afterwards.
        /// </summary>
        public static List<string> Machine(EngineKind e, AppSettings s, IList<string> lines, string context, int timeoutMs)
        {
            var pieces = new List<string>();
            var layouts = new List<List<KeyValuePair<bool, string>>>();   // (translate?, text)
            foreach (var line in lines)
            {
                var layout = new List<KeyValuePair<bool, string>>();
                foreach (var part in MarkupSplit.Split(line))
                {
                    if (part.Length == 0) continue;
                    bool text = !MarkupSplit.IsMatch(part) && part.Trim().Length > 0;
                    layout.Add(new KeyValuePair<bool, string>(text, part));
                    if (text) pieces.Add(part);
                }
                layouts.Add(layout);
            }
            var translated = new List<string>();
            for (int i = 0; i < pieces.Count; i += 25) // keep each request small
                translated.AddRange(MachineRaw(e, s, pieces.GetRange(i, Math.Min(25, pieces.Count - i)), context, timeoutMs));

            int k = 0;
            var result = new List<string>();
            foreach (var layout in layouts)
            {
                var sb = new StringBuilder();
                bool first = true;
                foreach (var p in layout)
                {
                    if (!p.Key) { sb.Append(p.Value); continue; }
                    string t = Tidy(translated[k++]);
                    if (first && t.Length > 0 && char.IsLower(t[0])) t = char.ToUpperInvariant(t[0]) + t.Substring(1);
                    first = false;
                    // {name}-style variables stand for words, so keep a space between them and the translated text.
                    if (sb.Length > 0 && sb[sb.Length - 1] == '}' && t.Length > 0 && char.IsLetterOrDigit(t[0])) sb.Append(' ');
                    sb.Append(t);
                }
                result.Add(sb.ToString().Trim());
            }
            return result;
        }

        static string Tidy(string t)
        {
            t = (t ?? "").Trim();
            return t.Replace("「", "\"").Replace("」", "\"").Replace("『", "'").Replace("』", "'");
        }
    }
}
