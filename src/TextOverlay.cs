using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace VNHook
{
    /// <summary>
    /// "Overlay" display mode: a click-through box drawn over the game window with the current line's translation.
    /// The game keeps its own text and never waits. Per-pixel alpha (UpdateLayeredWindow), so the box can be
    /// see-through while the text stays solid. Follows the game window and stays just above it in the window stack.
    /// </summary>
    sealed class TextOverlay : Form
    {
        [DllImport("user32.dll")] static extern bool GetClientRect(IntPtr h, out RECT r);
        [DllImport("user32.dll")] static extern bool ClientToScreen(IntPtr h, ref POINT p);
        [DllImport("user32.dll")] static extern IntPtr GetWindow(IntPtr h, uint cmd);
        [DllImport("user32.dll")] static extern bool IsWindow(IntPtr h);
        [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
        [DllImport("user32.dll")] static extern bool IsIconic(IntPtr h);
        [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
        [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr h);
        [DllImport("user32.dll")] static extern int ReleaseDC(IntPtr h, IntPtr dc);
        [DllImport("user32.dll")] static extern bool UpdateLayeredWindow(IntPtr h, IntPtr dstDc, ref POINT dst, ref SIZE size, IntPtr srcDc, ref POINT src, int key, ref BLEND blend, int flags);
        [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleDC(IntPtr dc);
        [DllImport("gdi32.dll")] static extern bool DeleteDC(IntPtr dc);
        [DllImport("gdi32.dll")] static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
        [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr obj);
        [StructLayout(LayoutKind.Sequential)] struct RECT { public int Left, Top, Right, Bottom; }
        [StructLayout(LayoutKind.Sequential)] struct POINT { public int X, Y; }
        [StructLayout(LayoutKind.Sequential)] struct SIZE { public int CX, CY; }
        [StructLayout(LayoutKind.Sequential, Pack = 1)] struct BLEND { public byte Op, Flags, Alpha, Format; }

        const uint GW_HWNDPREV = 3;
        const uint SWP_NOSIZE = 0x1, SWP_NOMOVE = 0x2, SWP_NOACTIVATE = 0x10, SWP_SHOWWINDOW = 0x40, SWP_NOOWNERZORDER = 0x200;
        static readonly IntPtr HWND_TOP = IntPtr.Zero, HWND_TOPMOST = new IntPtr(-1), HWND_NOTOPMOST = new IntPtr(-2);

        public static readonly string[] ColorNames = { "White", "Cream", "Light yellow", "Light blue", "Pink", "Light green" };
        static readonly Color[] Colors =
        {
            Color.White, Color.FromArgb(255, 244, 228), Color.FromArgb(255, 240, 150),
            Color.FromArgb(170, 215, 255), Color.FromArgb(255, 185, 215), Color.FromArgb(175, 240, 180),
        };
        public static readonly string[] PositionNames = { "Bottom", "Middle", "Top" };

        readonly Timer follow = new Timer { Interval = 50 };
        readonly Func<IntPtr> target;
        readonly Func<AppSettings> settings;
        string original = "", translation = "";
        bool hidden;           // spoiler protection, or no line yet
        Bitmap frame;          // the rendered box, redrawn only when the text, layout or size changes
        string frameKey = "";
        Rectangle lastBounds;
        bool topmost;

        public TextOverlay(Func<IntPtr> target, Func<AppSettings> settings)
        {
            this.target = target;
            this.settings = settings;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            Text = "VN Hook Translator — overlay";
            follow.Tick += (s, e) => Follow();
        }

        protected override bool ShowWithoutActivation => true;

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= 0x80000 /* LAYERED */ | 0x20 /* TRANSPARENT: clicks go to the game */ | 0x80 /* TOOLWINDOW */ | 0x08000000 /* NOACTIVATE */;
                return cp;
            }
        }

        /// <summary>The line on screen. An empty translation means it's still being translated.</summary>
        public void SetLine(string original, string translation)
        {
            this.original = original ?? "";
            this.translation = translation ?? "";
            Follow();
        }

        public void Clear() => SetLine("", "");

        public bool Hidden
        {
            get { return hidden; }
            set { if (hidden == value) return; hidden = value; Follow(); }
        }

        /// <summary>Re-reads the overlay settings (size, colour…).</summary>
        public void ReloadSettings() { frameKey = ""; Follow(); }

        public void Start()
        {
            follow.Start();
            Follow();
        }

        public void Stop()
        {
            follow.Stop();
            if (Visible) Hide();
        }

        void Follow()
        {
            if (IsDisposed) return;
            IntPtr game = target();
            if (hidden || (original.Length == 0 && translation.Length == 0) || game == IntPtr.Zero ||
                !IsWindow(game) || !IsWindowVisible(game) || IsIconic(game))
            {
                if (Visible) Hide();
                return;
            }
            RECT rc;
            if (!GetClientRect(game, out rc) || rc.Right <= 0 || rc.Bottom <= 0) return;
            var p = new POINT();
            ClientToScreen(game, ref p);
            int gw = rc.Right, gh = rc.Bottom;

            var s = settings();
            int w = Math.Max(120, (int)(gw * Clamp(s.OverlayWidth, 20, 100) / 100));
            string key = string.Join("\u0001", original, translation, w, gh, s.OverlayFontSize, s.OverlayFont, s.OverlayColor,
                                     s.OverlayBgOpacity, s.OverlayShowOriginal, s.OverlayOutline);
            if (key != frameKey || frame == null)
            {
                frameKey = key;
                frame?.Dispose();
                frame = Render(s, w, gh);
            }
            int h = frame.Height;
            int edge = (int)(gh * Clamp(s.OverlayOffset, 0, 45) / 100);
            int y = s.OverlayPosition == 2 ? edge : s.OverlayPosition == 1 ? (gh - h) / 2 : gh - h - edge;
            y = Math.Max(0, Math.Min(gh - h, y));
            var bounds = new Rectangle(p.X + (gw - w) / 2, p.Y + y, w, h);

            if (!Visible) { Show(); lastBounds = Rectangle.Empty; }
            if (bounds != lastBounds || key != shownKey) Present(bounds);
            KeepAbove(game);
        }

        string shownKey = "";

        void Present(Rectangle bounds)
        {
            IntPtr screen = GetDC(IntPtr.Zero), mem = CreateCompatibleDC(screen), bmp = IntPtr.Zero, old = IntPtr.Zero;
            try
            {
                bmp = frame.GetHbitmap(Color.FromArgb(0));
                old = SelectObject(mem, bmp);
                var size = new SIZE { CX = frame.Width, CY = frame.Height };
                var src = new POINT();
                var dst = new POINT { X = bounds.X, Y = bounds.Y };
                var blend = new BLEND { Op = 0, Flags = 0, Alpha = 255, Format = 1 /* AC_SRC_ALPHA */ };
                UpdateLayeredWindow(Handle, screen, ref dst, ref size, mem, ref src, 0, ref blend, 2 /* ULW_ALPHA */);
                lastBounds = bounds;
                shownKey = frameKey;
            }
            finally
            {
                if (old != IntPtr.Zero) SelectObject(mem, old);
                if (bmp != IntPtr.Zero) DeleteObject(bmp);
                DeleteDC(mem);
                ReleaseDC(IntPtr.Zero, screen);
            }
        }

        // Same rule as the dimming layer: always-on-top while the game is active, otherwise just above the game.
        void KeepAbove(IntPtr game)
        {
            const uint keep = SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_NOOWNERZORDER;
            IntPtr fg = GetForegroundWindow();
            if (fg == game || fg == Handle)
            {
                if (!topmost) { SetWindowPos(Handle, HWND_TOPMOST, 0, 0, 0, 0, keep); topmost = true; }
                return;
            }
            if (topmost) { SetWindowPos(Handle, HWND_NOTOPMOST, 0, 0, 0, 0, keep); topmost = false; }
            IntPtr above = GetWindow(game, GW_HWNDPREV);
            if (above != Handle) SetWindowPos(Handle, above == IntPtr.Zero ? HWND_TOP : above, 0, 0, 0, 0, keep);
        }

        static double Clamp(double v, double lo, double hi) => v < lo ? lo : v > hi ? hi : v;

        Bitmap Render(AppSettings s, int width, int gameHeight)
        {
            float scale = Math.Max(0.5f, gameHeight / 720f);
            float size = (float)Clamp(s.OverlayFontSize, 8, 96) * scale;
            float pad = Math.Max(8, size * 0.55f);
            float textW = width - pad * 2;
            var color = Colors[Math.Max(0, Math.Min(Colors.Length - 1, s.OverlayColor))];
            var dim = Color.FromArgb(200, 200, 205);

            FontFamily family;
            try { family = string.IsNullOrWhiteSpace(s.OverlayFont) ? new FontFamily("Segoe UI") : new FontFamily(s.OverlayFont.Trim()); }
            catch { family = new FontFamily("Segoe UI"); }

            var fmt = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Center };
            fmt.FormatFlags &= ~StringFormatFlags.LineLimit;

            // Lines of the box: (text, size, colour, bold)
            var parts = new System.Collections.Generic.List<Tuple<string, float, Color, bool>>();
            if (translation.Length > 0)
            {
                if (s.OverlayShowOriginal && original.Length > 0) parts.Add(Tuple.Create(original, size * 0.72f, dim, false));
                parts.Add(Tuple.Create(translation, size, color, true));
            }
            else if (original.Length > 0)
            {
                // Still translating: the original, dimmed, so the box doesn't jump around when the translation lands.
                parts.Add(Tuple.Create(original, size * (s.OverlayShowOriginal ? 0.72f : 1f), dim, false));
            }

            var paths = new System.Collections.Generic.List<Tuple<GraphicsPath, Color>>();
            float y = pad;
            foreach (var part in parts)
            {
                var path = new GraphicsPath();
                var style = part.Item4 && family.IsStyleAvailable(FontStyle.Bold) ? FontStyle.Bold : FontStyle.Regular;
                path.AddString(part.Item1.Replace("\r\n", "\n"), family, (int)style, part.Item2, new RectangleF(pad, y, textW, 100000), fmt);
                var b = path.GetBounds();
                float bottom = b.Height > 0 ? b.Bottom : y + part.Item2;
                paths.Add(Tuple.Create(path, part.Item3));
                y = bottom + size * 0.35f;
            }
            int height = (int)Math.Ceiling(y - size * 0.35f + pad);
            height = Math.Max(height, (int)(size + pad * 2));

            var bmp = new Bitmap(width, height, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                g.Clear(Color.Transparent);
                int a = (int)Math.Round(Clamp(s.OverlayBgOpacity, 0, 1) * 255);
                if (a > 0)
                    using (var box = RoundRect(new RectangleF(0.5f, 0.5f, width - 1, height - 1), Math.Min(14 * scale, height / 2f)))
                    using (var fill = new SolidBrush(Color.FromArgb(a, 12, 10, 18)))
                        g.FillPath(fill, box);
                foreach (var pc in paths)
                {
                    if (s.OverlayOutline)
                        using (var pen = new Pen(Color.FromArgb(230, 0, 0, 0), Math.Max(2f, size / 7f)) { LineJoin = LineJoin.Round })
                            g.DrawPath(pen, pc.Item1);
                    using (var brush = new SolidBrush(pc.Item2)) g.FillPath(brush, pc.Item1);
                    pc.Item1.Dispose();
                }
            }
            family.Dispose();
            return bmp;
        }

        static GraphicsPath RoundRect(RectangleF r, float radius)
        {
            var p = new GraphicsPath();
            float d = radius * 2;
            if (d <= 0) { p.AddRectangle(r); return p; }
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) { follow.Dispose(); frame?.Dispose(); }
            base.Dispose(disposing);
        }
    }
}
