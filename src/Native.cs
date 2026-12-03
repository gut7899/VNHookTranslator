using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;

namespace VNHook
{
    /// <summary>Identifies one text thread inside the hooked game (mirrors LunaHook's ThreadParam).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct ThreadParam : IEquatable<ThreadParam>
    {
        public uint processId;
        public ulong addr;
        public ulong ctx;
        public ulong ctx2;

        public bool Equals(ThreadParam o) => processId == o.processId && addr == o.addr && ctx == o.ctx && ctx2 == o.ctx2;
        public override bool Equals(object obj) => obj is ThreadParam o && Equals(o);
        public override int GetHashCode()
        {
            unchecked
            {
                int h = (int)processId;
                h = h * 397 ^ addr.GetHashCode();
                h = h * 397 ^ ctx.GetHashCode();
                h = h * 397 ^ ctx2.GetHashCode();
                return h;
            }
        }
        public override string ToString() => addr.ToString("X") + ":" + ctx.ToString("X") + ":" + ctx2.ToString("X");
    }

    static class Win32
    {
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern bool SetDllDirectory(string path);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern IntPtr LoadLibraryEx(string path, IntPtr reserved, uint flags);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern IntPtr OpenProcess(uint access, bool inherit, int pid);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool CloseHandle(IntPtr h);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool QueryFullProcessImageName(IntPtr h, int flags, StringBuilder name, ref int size);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool IsWow64Process(IntPtr h, out bool wow64);

        [DllImport("user32.dll")]
        static extern short GetAsyncKeyState(int vKey);

        /// <summary>True while either Ctrl key is physically held down (works whichever window has focus).</summary>
        public static bool IsCtrlDown() => (GetAsyncKeyState(0x11) & 0x8000) != 0;

        const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
        public const uint LOAD_WITH_ALTERED_SEARCH_PATH = 0x8;

        public static string ProcessPath(int pid)
        {
            IntPtr h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (h == IntPtr.Zero) return null;
            try
            {
                var sb = new StringBuilder(1024);
                int size = sb.Capacity;
                return QueryFullProcessImageName(h, 0, sb, ref size) ? sb.ToString() : null;
            }
            finally { CloseHandle(h); }
        }

        /// <summary>True when the process is a 32-bit (WOW64) process.</summary>
        public static bool Is32BitProcess(int pid)
        {
            if (!Environment.Is64BitOperatingSystem) return true;
            IntPtr h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (h == IntPtr.Zero) return false;
            try { bool wow; return IsWow64Process(h, out wow) && wow; }
            finally { CloseHandle(h); }
        }

        public static string Utf8(IntPtr p)
        {
            if (p == IntPtr.Zero) return "";
            int n = 0;
            while (Marshal.ReadByte(p, n) != 0) n++;
            var bytes = new byte[n];
            Marshal.Copy(p, bytes, 0, n);
            return Encoding.UTF8.GetString(bytes);
        }

        public static string Uni(IntPtr p) => p == IntPtr.Zero ? "" : (Marshal.PtrToStringUni(p) ?? "");
    }

    /// <summary>P/Invoke surface of LunaHost64.dll (the text-hook host from LunaTranslator).</summary>
    static class LunaNative
    {
        const string Dll = "LunaHost64.dll";

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate void ProcessEvent(uint pid);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate void ThreadEventMaybeEmbed(IntPtr hookCode, IntPtr hookName, ThreadParam tp, [MarshalAs(UnmanagedType.U1)] bool embeddable);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate void ThreadEvent(IntPtr hookCode, IntPtr hookName, ThreadParam tp);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate void OutputCallback(IntPtr hookCode, IntPtr hookName, ThreadParam tp, IntPtr text);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate void HostInfoHandler(int type, IntPtr text);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate void HookInsertHandler(uint pid, ulong addr, IntPtr hookCode);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate void EmbedCallback(IntPtr text, ThreadParam tp);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate IntPtr I18NQueryCallback(IntPtr text);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate void EmuGameInfoCallback(IntPtr id, IntPtr title, IntPtr version);

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        public static extern void Luna_Start(ProcessEvent connect, ProcessEvent disconnect, ThreadEventMaybeEmbed create, ThreadEvent destroy,
            OutputCallback output, HostInfoHandler hostInfo, HookInsertHandler hookInsert, EmbedCallback embed,
            I18NQueryCallback i18n, EmuGameInfoCallback emuGameInfo);

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        public static extern void Luna_Settings(int textThreadDelay, int codepage, int maxBufferSize, int maxHistorySize, [MarshalAs(UnmanagedType.U1)] bool unused);

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        public static extern void Luna_SettingsEx(uint pid, uint timeoutMs, byte charset, [MarshalAs(UnmanagedType.U1)] bool changeCharset,
            [MarshalAs(UnmanagedType.LPWStr)] string fontName, uint displayMode, [MarshalAs(UnmanagedType.U1)] bool flag1,
            [MarshalAs(UnmanagedType.U1)] bool clearText, [MarshalAs(UnmanagedType.U1)] bool changeFontSize, float fontSize,
            [MarshalAs(UnmanagedType.U1)] bool flag2, [MarshalAs(UnmanagedType.LPWStr)] string unityFontDir);

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        public static extern void Luna_ConnectProcess(uint pid);

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        [return: MarshalAs(UnmanagedType.U1)]
        public static extern bool Luna_CheckIfNeedInject(uint pid);

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        public static extern void Luna_DetachProcess(uint pid);

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        public static extern void Luna_InsertHookCode(uint pid, [MarshalAs(UnmanagedType.LPWStr)] string code);

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        public static extern void Luna_RemoveHook(uint pid, ulong addr);

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        public static extern void Luna_SyncThread(ThreadParam tp, [MarshalAs(UnmanagedType.U1)] bool sync);

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        public static extern void Luna_UseEmbed(ThreadParam tp, [MarshalAs(UnmanagedType.U1)] bool use);

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        [return: MarshalAs(UnmanagedType.U1)]
        public static extern bool Luna_CheckIsUsingEmbed(ThreadParam tp);

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        public static extern void Luna_EmbedCallback(ThreadParam tp, [MarshalAs(UnmanagedType.LPWStr)] string text, [MarshalAs(UnmanagedType.LPWStr)] string trans);

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        public static extern IntPtr Luna_AllocString([MarshalAs(UnmanagedType.LPWStr)] string s);

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        public static extern void Luna_ResetLang();
    }

    public sealed class EmbedOptions
    {
        public int TimeoutMs = 8000;
        public int DisplayMode;          // 0 translation, 1 original+translation, 2 translation+original, 3 original
        public string FontName = "";
        public bool ClearText;
        public bool ScaleFont;
        public double FontScale = 1.0;
    }

    /// <summary>
    /// Managed wrapper around LunaHost64.dll. Injects LunaHook into the game, reports text threads,
    /// and lets us hand translations back so the hook replaces the text inside the game.
    /// All events fire on LunaHost's own worker threads.
    /// </summary>
    public sealed class LunaHost
    {
        public static string HookDir => Path.Combine(AppSettings.AppDir, "luna");

        public event Action<uint> Connected;
        public event Action<uint> Disconnected;
        public event Action<string, string, ThreadParam, bool> ThreadCreated;   // code, name, tp, embeddable
        public event Action<string, string, ThreadParam> ThreadRemoved;
        public event Action<string, string, ThreadParam, string> Output;      // code, name, tp, text
        public event Action<int, string> HostInfo;                            // type, message
        public event Action<uint, ulong, string> HookInserted;                // pid, addr, code
        public event Action<string, ThreadParam> EmbedRequested;              // original text, tp

        // Delegates must stay referenced for as long as the native side can call them.
        LunaNative.ProcessEvent cbConnect, cbDisconnect;
        LunaNative.ThreadEventMaybeEmbed cbCreate;
        LunaNative.ThreadEvent cbDestroy;
        LunaNative.OutputCallback cbOutput;
        LunaNative.HostInfoHandler cbHostInfo;
        LunaNative.HookInsertHandler cbHookInsert;
        LunaNative.EmbedCallback cbEmbed;
        LunaNative.I18NQueryCallback cbI18n;
        LunaNative.EmuGameInfoCallback cbEmu;
        Dictionary<string, string> i18n = new Dictionary<string, string>(StringComparer.Ordinal);

        public bool Started { get; private set; }

        public static string CheckFiles()
        {
            string[] need = { "LunaHost64.dll", "LunaHook32.dll", "LunaHook64.dll", "LunaSubprocess32.exe", "LunaSubprocess64.exe" };
            var missing = need.Where(f => !File.Exists(Path.Combine(HookDir, f))).ToList();
            return missing.Count == 0 ? null : "Missing in " + HookDir + ": " + string.Join(", ", missing);
        }

        public void Start()
        {
            if (Started) return;
            string missing = CheckFiles();
            if (missing != null) throw new FileNotFoundException(missing);

            Win32.SetDllDirectory(HookDir);
            IntPtr h = Win32.LoadLibraryEx(Path.Combine(HookDir, "LunaHost64.dll"), IntPtr.Zero, Win32.LOAD_WITH_ALTERED_SEARCH_PATH);
            if (h == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not load LunaHost64.dll");

            LoadI18n();

            cbConnect = pid => Safe(() => Connected?.Invoke(pid));
            cbDisconnect = pid => Safe(() => Disconnected?.Invoke(pid));
            cbCreate = (hc, hn, tp, emb) => Safe(() => ThreadCreated?.Invoke(Win32.Uni(hc), Win32.Utf8(hn), tp, emb));
            cbDestroy = (hc, hn, tp) => Safe(() => ThreadRemoved?.Invoke(Win32.Uni(hc), Win32.Utf8(hn), tp));
            cbOutput = (hc, hn, tp, text) => Safe(() => Output?.Invoke(Win32.Uni(hc), Win32.Utf8(hn), tp, Win32.Uni(text)));
            cbHostInfo = (type, text) => Safe(() => HostInfo?.Invoke(type, Win32.Uni(text)));
            cbHookInsert = (pid, addr, hc) => Safe(() => HookInserted?.Invoke(pid, addr, Win32.Uni(hc)));
            cbEmbed = (text, tp) => Safe(() => EmbedRequested?.Invoke(Win32.Uni(text), tp));
            cbI18n = q =>
            {
                string s = Win32.Uni(q);
                try
                {
                    string en;
                    if (i18n.TryGetValue(s, out en) && !string.IsNullOrEmpty(en)) s = en;
                    return LunaNative.Luna_AllocString(s);
                }
                catch { return LunaNative.Luna_AllocString(s); }
            };
            cbEmu = (a, b, c) => { };

            LunaNative.Luna_Start(cbConnect, cbDisconnect, cbCreate, cbDestroy, cbOutput, cbHostInfo, cbHookInsert, cbEmbed, cbI18n, cbEmu);
            LunaNative.Luna_ResetLang();
            Started = true;
        }

        void LoadI18n()
        {
            try
            {
                string p = Path.Combine(HookDir, "en.json");
                if (!File.Exists(p)) return;
                var d = Json.ParseObject(File.ReadAllText(p, Encoding.UTF8));
                foreach (var kv in d)
                    if (kv.Value is string s) i18n[kv.Key] = s;
            }
            catch { }
        }

        static void Safe(Action a)
        {
            try { a(); }
            catch (Exception ex) { Debug.WriteLine(ex); }
        }

        /// <summary>Connects to the process and injects LunaHook if needed. Returns null on success, else an error message.</summary>
        public string Attach(int pid, bool is32Bit)
        {
            LunaNative.Luna_Settings(500, 932, 3000, 1000000, false);
            LunaNative.Luna_ConnectProcess((uint)pid);
            if (!LunaNative.Luna_CheckIfNeedInject((uint)pid)) return null; // hook DLL is already inside the game

            string exe = Path.Combine(HookDir, is32Bit ? "LunaSubprocess32.exe" : "LunaSubprocess64.exe");
            string dll = Path.Combine(HookDir, is32Bit ? "LunaHook32.dll" : "LunaHook64.dll");
            string args = "dllinject " + pid + " " + ClaudeCli.Quote(dll);

            try
            {
                var psi = new ProcessStartInfo(exe, args) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = HookDir };
                using (var p = Process.Start(psi))
                {
                    if (p.WaitForExit(20000) && p.ExitCode != 0) return null; // LunaSubprocess returns non-zero on success
                }
            }
            catch (Exception ex) { Debug.WriteLine(ex); }

            // Plain injection failed (game probably runs as administrator). Retry elevated.
            try
            {
                var psi = new ProcessStartInfo(exe, args) { UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden, WorkingDirectory = HookDir };
                using (var p = Process.Start(psi))
                {
                    if (p != null && p.WaitForExit(30000) && p.ExitCode != 0) return null;
                }
                return "Injection failed. If an antivirus blocked LunaHook, add an exclusion for the 'luna' folder and try again.";
            }
            catch (Win32Exception)
            {
                return "Injection needs administrator rights (the game seems to run elevated) and the prompt was declined.";
            }
        }

        public void Detach(uint pid) { if (Started) LunaNative.Luna_DetachProcess(pid); }

        public void ApplyEmbedOptions(uint pid, EmbedOptions o)
        {
            if (!Started || pid == 0) return;
            LunaNative.Luna_SettingsEx(pid, (uint)Math.Max(0, o.TimeoutMs), 2, false, o.FontName ?? "", (uint)o.DisplayMode, true,
                o.ClearText, o.ScaleFont, (float)o.FontScale, true, "");
        }

        public void UseEmbed(ThreadParam tp, bool use) { if (Started) LunaNative.Luna_UseEmbed(tp, use); }
        public bool IsUsingEmbed(ThreadParam tp) => Started && LunaNative.Luna_CheckIsUsingEmbed(tp);
        public void SyncThread(ThreadParam tp, bool sync) { if (Started) LunaNative.Luna_SyncThread(tp, sync); }
        public void SubmitEmbed(ThreadParam tp, string original, string translation) { if (Started) LunaNative.Luna_EmbedCallback(tp, original, translation ?? ""); }
        public void InsertHookCode(uint pid, string code) { if (Started) LunaNative.Luna_InsertHookCode(pid, code); }
        public void RemoveHook(uint pid, ulong addr) { if (Started) LunaNative.Luna_RemoveHook(pid, addr); }
    }

    public sealed class GameProcess
    {
        public int Pid;
        public string Title = "";
        public string ExePath = "";
        public bool Is32;
        public bool IsKirikiri;

        public string ExeName => Path.GetFileName(ExePath);

        public override string ToString() =>
            Title + "    [" + ExeName + " · PID " + Pid + (Is32 ? " · 32-bit" : "") + (IsKirikiri ? " · KiriKiri" : "") + "]";

        public static List<GameProcess> List()
        {
            int self = Process.GetCurrentProcess().Id;
            var list = new List<GameProcess>();
            foreach (var p in Process.GetProcesses())
            {
                try
                {
                    if (p.Id == self || p.MainWindowHandle == IntPtr.Zero) continue;
                    string title = p.MainWindowTitle;
                    if (string.IsNullOrEmpty(title)) continue;
                    string path = Win32.ProcessPath(p.Id);
                    if (string.IsNullOrEmpty(path)) continue;
                    string lower = path.ToLowerInvariant();
                    if (lower.Contains(@"\windows\") || lower.Contains(@"\windowsapps\")) continue;
                    var g = new GameProcess { Pid = p.Id, Title = title, ExePath = path, Is32 = Win32.Is32BitProcess(p.Id) };
                    try
                    {
                        var vi = FileVersionInfo.GetVersionInfo(path);
                        string info = (vi.ProductName ?? "") + " " + (vi.OriginalFilename ?? "") + " " + (vi.LegalCopyright ?? "");
                        g.IsKirikiri = info.IndexOf("KIRIKIRI", StringComparison.OrdinalIgnoreCase) >= 0
                                    || info.IndexOf("tvpwin", StringComparison.OrdinalIgnoreCase) >= 0;
                    }
                    catch { }
                    list.Add(g);
                }
                catch { }
                finally { p.Dispose(); }
            }
            return list.OrderByDescending(g => g.IsKirikiri)
                       .ThenByDescending(g => TranslationProject.ExistsFor(g.ExeName))
                       .ThenBy(g => g.Title, StringComparer.CurrentCultureIgnoreCase)
                       .ToList();
        }

        public static GameProcess FindByExeName(string exeName)
        {
            if (string.IsNullOrEmpty(exeName)) return null;
            return List().FirstOrDefault(g => string.Equals(g.ExeName, exeName, StringComparison.OrdinalIgnoreCase));
        }
    }
}
