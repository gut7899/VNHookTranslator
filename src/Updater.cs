using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace VNHook
{
    /// <summary>
    /// Looks for a newer release on GitHub at startup; if there is one, downloads its zip, and a small script waits
    /// for the app to close, copies the new files over the old ones (data\ is never touched) and starts it again.
    /// </summary>
    static class Updater
    {
        const string Api = "https://api.github.com/repos/gut7899/VNHookTranslator/releases/latest";

        public sealed class Release { public string Tag = "", ZipUrl = "", Notes = ""; }

        /// <summary>The latest release if it is newer than <paramref name="current"/>, else null. Never throws.</summary>
        public static Task<Release> CheckAsync(string current) => Task.Run(() =>
        {
            try
            {
                ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
                var req = (HttpWebRequest)WebRequest.Create(Api);
                req.UserAgent = "VNHookTranslator-updater";
                req.Accept = "application/vnd.github+json";
                req.Timeout = 15000;
                string json;
                using (var resp = req.GetResponse())
                using (var r = new StreamReader(resp.GetResponseStream(), Encoding.UTF8)) json = r.ReadToEnd();
                var d = Json.ParseObject(json);
                string tag = d.Str("tag_name", "");
                if (!Newer(tag, current)) return null;
                var rel = new Release { Tag = tag, Notes = d.Str("body", "") };
                var assets = d.Arr("assets");
                if (assets != null)
                    foreach (var a in assets)
                        if (a is System.Collections.Generic.Dictionary<string, object> o && o.Str("name", "").EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                            rel.ZipUrl = o.Str("browser_download_url", "");
                return rel.ZipUrl.Length > 0 ? rel : null;
            }
            catch { return null; }
        });

        static bool Newer(string tag, string current)
        {
            Func<string, Version> parse = s =>
            {
                var m = Regex.Match(s ?? "", @"\d+(\.\d+){0,3}");
                Version v;
                return m.Success && Version.TryParse(m.Value.Contains(".") ? m.Value : m.Value + ".0", out v) ? v : new Version(0, 0);
            };
            return parse(tag) > parse(current);
        }

        /// <summary>Downloads the release and starts the script that installs it once this process has exited.</summary>
        public static Task<string> PrepareAsync(Release rel) => Task.Run(() =>
        {
            try
            {
                string dir = Path.Combine(Path.GetTempPath(), "VNHookTranslator-update");
                Directory.CreateDirectory(dir);
                string zip = Path.Combine(dir, "update.zip");
                ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
                using (var wc = new WebClient())
                {
                    wc.Headers[HttpRequestHeader.UserAgent] = "VNHookTranslator-updater";
                    wc.DownloadFile(rel.ZipUrl, zip);
                }
                string app = AppSettings.AppDir;
                string exe = Process.GetCurrentProcess().MainModule.FileName;
                string script = Path.Combine(dir, "update.ps1");
                File.WriteAllText(script,
@"param($procId, $zip, $app, $exe)
try { Wait-Process -Id $procId -Timeout 60 -ErrorAction SilentlyContinue } catch {}
Start-Sleep -Milliseconds 500
$tmp = Join-Path (Split-Path $zip) 'files'
if (Test-Path $tmp) { Remove-Item $tmp -Recurse -Force }
Expand-Archive -Path $zip -DestinationPath $tmp -Force
$src = $tmp
$inner = Get-ChildItem $tmp -Directory | Where-Object { Test-Path (Join-Path $_.FullName 'VNHookTranslator.exe') } | Select-Object -First 1
if ($inner -and -not (Test-Path (Join-Path $tmp 'VNHookTranslator.exe'))) { $src = $inner.FullName }
Get-ChildItem $src | Where-Object { $_.Name -notin 'data','exports' } | ForEach-Object { Copy-Item $_.FullName -Destination $app -Recurse -Force }
Start-Process -FilePath $exe -WorkingDirectory $app
", new UTF8Encoding(false));
                Process.Start(new ProcessStartInfo
                {
                    FileName = "powershell.exe",
                    Arguments = "-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"" + script + "\" " +
                                Process.GetCurrentProcess().Id + " \"" + zip + "\" \"" + app.TrimEnd('\\') + "\" \"" + exe + "\"",
                    UseShellExecute = false, CreateNoWindow = true,
                });
                return null;
            }
            catch (Exception ex) { return ex.Message; }
        });
    }
}
