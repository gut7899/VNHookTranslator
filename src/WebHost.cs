using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace VNHook
{
    /// <summary>
    /// The window is a frameless host for the HTML interface in the ui folder, shown with Edge WebView2.
    /// This half of MainForm holds the window chrome and the message bridge; MainForm.cs holds what the
    /// interface's buttons and settings do.
    /// Messages to the page: {type, data}. Messages from the page: {cmd, data, id} (id &gt; 0 wants a reply).
    /// </summary>
    public sealed partial class MainForm
    {
        const string UiHost = "app.vnhook";
        static readonly Color WindowBack = Color.FromArgb(11, 10, 17);   // the page's background, shown while it loads

        WebView2 web;
        bool uiReady, nativeDrag;
        int nextDialog = 1;
        readonly Dictionary<int, TaskCompletionSource<int>> dialogs = new Dictionary<int, TaskCompletionSource<int>>();

        static string UiDir => Path.Combine(AppSettings.AppDir, "ui");

        void CreateWebView()
        {
            web = new WebView2 { Dock = DockStyle.Fill, DefaultBackgroundColor = WindowBack };
            Controls.Add(web);
        }

        async void InitWebView()
        {
            if (!File.Exists(Path.Combine(UiDir, "index.html")))
            {
                MessageBox.Show(this, "The interface files are missing (" + UiDir + ").\r\n\r\nCopy the whole program folder again, including the “ui” folder.",
                    Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
                Close();
                return;
            }
            try
            {
                var env = await CoreWebView2Environment.CreateAsync(null, Path.Combine(AppSettings.DataDir, "webview"));
                await web.EnsureCoreWebView2Async(env);
            }
            catch (WebView2RuntimeNotFoundException)
            {
                if (MessageBox.Show(this, "This program needs the Microsoft Edge WebView2 Runtime, which isn't installed on this PC.\r\n\r\n" +
                                          "Open the download page now? (Choose “Evergreen Bootstrapper”, install it, then start the program again.)",
                        Text, MessageBoxButtons.YesNo, MessageBoxIcon.Warning) == DialogResult.Yes)
                    OpenUrl("https://developer.microsoft.com/microsoft-edge/webview2/");
                Close();
                return;
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "The window's interface couldn't start:\r\n\r\n" + ex.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
                Close();
                return;
            }

            var core = web.CoreWebView2;
            var st = core.Settings;
            // No F5, Ctrl+P, Ctrl+F... it's an app, not a browser. With --devtools F5 reloads and F12 inspects.
            bool devtools = Environment.GetCommandLineArgs().Contains("--devtools");
            st.AreBrowserAcceleratorKeysEnabled = devtools;
            st.AreDevToolsEnabled = devtools;
            st.IsStatusBarEnabled = false;
            st.IsZoomControlEnabled = false;
            st.IsPinchZoomEnabled = false;
            st.IsSwipeNavigationEnabled = false;
            st.IsGeneralAutofillEnabled = false;
            st.IsPasswordAutosaveEnabled = false;
            // The title bar is marked "app-region: drag" in the page: Windows then moves the window, snaps it to the
            // screen edges, maximizes it on double-click and shows the window menu on right-click. Older runtimes
            // don't have this; the page then asks us to start the move instead.
            try { st.IsNonClientRegionSupportEnabled = true; nativeDrag = true; } catch { nativeDrag = false; }
            core.SetVirtualHostNameToFolderMapping(UiHost, UiDir, CoreWebView2HostResourceAccessKind.Deny);
            core.WebMessageReceived += OnWebMessage;
            core.NewWindowRequested += (s, e) => { e.Handled = true; OpenUrl(e.Uri); };
            core.NavigationStarting += (s, e) =>
            {
                if (e.Uri.StartsWith("https://" + UiHost + "/", StringComparison.OrdinalIgnoreCase)) return;
                e.Cancel = true;
                OpenUrl(e.Uri);
            };
            core.ProcessFailed += (s, e) =>
            {
                uiReady = false;
                if (e.ProcessFailedKind == CoreWebView2ProcessFailedKind.BrowserProcessExited) return;
                try { core.Reload(); } catch { }
            };
            core.Navigate("https://" + UiHost + "/index.html");
        }

        static void OpenUrl(string url)
        {
            if (string.IsNullOrEmpty(url) || !(url.StartsWith("https://") || url.StartsWith("http://"))) return;
            try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch { }
        }

        // =================================================================== bridge

        void Send(string type, object data)
        {
            if (IsDisposed) return;
            if (InvokeRequired) { Ui(() => Send(type, data)); return; }
            if (!uiReady || web?.CoreWebView2 == null) return;
            try { web.CoreWebView2.PostWebMessageAsJson(Json.Serialize(new Dictionary<string, object> { ["type"] = type, ["data"] = data }, false)); }
            catch { }
        }

        void Reply(int id, object result)
        {
            if (id > 0) Send("reply", new Dictionary<string, object> { ["id"] = id, ["result"] = result });
        }

        void OnWebMessage(object sender, CoreWebView2WebMessageReceivedEventArgs e)
        {
            Dictionary<string, object> msg;
            try { msg = Json.ParseObject(e.WebMessageAsJson); }
            catch { return; }
            string cmd = msg.Str("cmd") ?? "";
            var data = msg.Obj("data") ?? new Dictionary<string, object>();
            int id = (int)msg.Num("id", 0);
            try
            {
                if (cmd == "ready") { uiReady = true; PushAll(); }
                else HandleCommand(cmd, data, id);
            }
            catch (Exception ex) { AppendLog("Interface command “" + cmd + "” failed: " + ex.Message); }
        }

        /// <summary>A dialog inside the window. Returns the index of the button pressed, or -1 if it was dismissed.</summary>
        Task<int> Ask(string title, string text, string kind, params string[] buttons)
        {
            if (!uiReady)
            {
                // Before the interface is up there's nowhere to draw it; fall back to Windows' own box.
                var r = MessageBox.Show(this, text, title, buttons.Length > 1 ? MessageBoxButtons.OKCancel : MessageBoxButtons.OK);
                return Task.FromResult(r == DialogResult.OK ? 0 : -1);
            }
            var tcs = new TaskCompletionSource<int>();
            int id = nextDialog++;
            dialogs[id] = tcs;
            Send("dialog", new Dictionary<string, object>
            {
                ["id"] = id, ["title"] = title ?? Text, ["text"] = text ?? "", ["kind"] = kind ?? "info",
                ["buttons"] = (buttons.Length == 0 ? new[] { "OK" } : buttons).Cast<object>().ToList(),
            });
            return tcs.Task;
        }

        void Info(string text, string kind = "info", string title = null) { var _ = Ask(title ?? Text, text, kind, "OK"); }

        void DialogClosed(int id, int button)
        {
            TaskCompletionSource<int> tcs;
            if (!dialogs.TryGetValue(id, out tcs)) return;
            dialogs.Remove(id);
            tcs.TrySetResult(button);
        }

        void Toast(string text, string kind = "info") => Send("toast", new Dictionary<string, object> { ["text"] = text, ["kind"] = kind });

        // =================================================================== frameless window

        [DllImport("user32.dll")] static extern bool ReleaseCapture();
        [DllImport("user32.dll")] static extern IntPtr SendMessage(IntPtr h, int msg, IntPtr w, IntPtr l);
        [DllImport("user32.dll")] static extern bool IsZoomed(IntPtr h);
        [DllImport("user32.dll")] static extern IntPtr MonitorFromWindow(IntPtr h, uint flags);
        [DllImport("user32.dll")] static extern bool GetMonitorInfo(IntPtr mon, ref MONITORINFO mi);
        [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
        [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr h, int attr, ref int value, int size);
        [StructLayout(LayoutKind.Sequential)] struct RECT { public int Left, Top, Right, Bottom; }
        [StructLayout(LayoutKind.Sequential)] struct MONITORINFO { public int cbSize; public RECT rcMonitor, rcWork; public uint dwFlags; }
        [StructLayout(LayoutKind.Sequential)] struct NCCALCSIZE_PARAMS { public RECT r0, r1, r2; public IntPtr lppos; }

        const int WM_NCCALCSIZE = 0x0083, WM_NCLBUTTONDOWN = 0x00A1, HTCAPTION = 2;

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            int on = 1, round = 2, border = 0x0040252B;   // dark title bar for system menus, round corners, quiet edge (Windows 11)
            DwmSetWindowAttribute(Handle, 20, ref on, 4);
            DwmSetWindowAttribute(Handle, 33, ref round, 4);
            DwmSetWindowAttribute(Handle, 34, ref border, 4);
            // Re-measure the frame so WM_NCCALCSIZE below takes effect right away.
            SetWindowPos(Handle, IntPtr.Zero, 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0004 | 0x0010 | 0x0020);
        }

        protected override void WndProc(ref Message m)
        {
            // The window keeps its sizing frame (snapping, minimize animation, the taskbar menu) but the page
            // draws the whole window, title bar included.
            if (m.Msg == WM_NCCALCSIZE && m.WParam != IntPtr.Zero)
            {
                if (IsZoomed(Handle))
                {
                    // Maximized windows hang over the screen edge by the frame width; keep the page on screen.
                    var p = (NCCALCSIZE_PARAMS)Marshal.PtrToStructure(m.LParam, typeof(NCCALCSIZE_PARAMS));
                    var mi = new MONITORINFO { cbSize = Marshal.SizeOf(typeof(MONITORINFO)) };
                    if (GetMonitorInfo(MonitorFromWindow(Handle, 2), ref mi))
                    {
                        p.r0 = mi.rcWork;
                        Marshal.StructureToPtr(p, m.LParam, false);
                    }
                }
                m.Result = IntPtr.Zero;
                return;
            }
            base.WndProc(ref m);
        }

        // There is no frame around the page, so the client area is the whole window. Without this WinForms
        // adds a title bar's worth of height every time it re-applies the client size.
        protected override void SetClientSizeCore(int x, int y) { Size = new Size(x, y); }

        // WinForms also grows the window by a frame when it comes back from maximized or minimized, so put back
        // the size it had before.
        Size normalSize;
        FormWindowState lastWindowState = FormWindowState.Normal;
        bool restoring;

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            if (WindowState == FormWindowState.Normal)
            {
                if (lastWindowState != FormWindowState.Normal && normalSize.Width > 0)
                {
                    // WinForms resizes again right after this; fix the size once it's done.
                    restoring = true;
                    var size = normalSize;
                    BeginInvoke(new Action(() =>
                    {
                        restoring = false;
                        if (WindowState == FormWindowState.Normal && Size != size) Size = size;
                    }));
                }
                else if (!restoring) normalSize = Size;
            }
            lastWindowState = WindowState;
            Send("win", new Dictionary<string, object> { ["max"] = WindowState == FormWindowState.Maximized });
        }

        void WindowCommand(string what, Dictionary<string, object> d)
        {
            switch (what)
            {
                case "min": WindowState = FormWindowState.Minimized; break;
                case "max": WindowState = WindowState == FormWindowState.Maximized ? FormWindowState.Normal : FormWindowState.Maximized; break;
                case "close": Close(); break;
                case "drag":
                    if (WindowState == FormWindowState.Minimized) return;
                    BeginInvoke(new Action(() => { ReleaseCapture(); SendMessage(Handle, WM_NCLBUTTONDOWN, (IntPtr)HTCAPTION, IntPtr.Zero); }));
                    break;
                case "resize":
                    if (WindowState != FormWindowState.Normal) return;
                    int ht;
                    switch (d.Str("edge"))
                    {
                        case "l": ht = 10; break;
                        case "r": ht = 11; break;
                        case "t": ht = 12; break;
                        case "tl": ht = 13; break;
                        case "tr": ht = 14; break;
                        case "b": ht = 15; break;
                        case "bl": ht = 16; break;
                        case "br": ht = 17; break;
                        default: return;
                    }
                    BeginInvoke(new Action(() => { ReleaseCapture(); SendMessage(Handle, WM_NCLBUTTONDOWN, (IntPtr)ht, IntPtr.Zero); }));
                    break;
            }
        }
    }
}
