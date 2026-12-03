using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace VNHook
{
    /// <summary>
    /// A dark, click-through layer kept exactly over the game's picture (and right above it in the window
    /// stack, so other windows still go on top of it). Hides the game so automation doesn't spoil anything.
    /// </summary>
    sealed class DimOverlay : Form
    {
        [DllImport("user32.dll")] static extern bool GetClientRect(IntPtr h, out RECT r);
        [DllImport("user32.dll")] static extern bool ClientToScreen(IntPtr h, ref POINT p);
        [DllImport("user32.dll")] static extern IntPtr GetWindow(IntPtr h, uint cmd);
        [DllImport("user32.dll")] static extern bool IsWindow(IntPtr h);
        [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
        [DllImport("user32.dll")] static extern bool IsIconic(IntPtr h);
        [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
        [DllImport("user32.dll")] static extern bool SetLayeredWindowAttributes(IntPtr h, uint colorKey, byte alpha, uint flags);
        [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
        [StructLayout(LayoutKind.Sequential)] struct RECT { public int Left, Top, Right, Bottom; }
        [StructLayout(LayoutKind.Sequential)] struct POINT { public int X, Y; }

        const uint GW_HWNDPREV = 3;
        const uint SWP_NOZORDER = 0x0004, SWP_NOACTIVATE = 0x0010, SWP_SHOWWINDOW = 0x0040, SWP_NOOWNERZORDER = 0x0200;
        static readonly IntPtr HWND_TOP = IntPtr.Zero, HWND_TOPMOST = new IntPtr(-1), HWND_NOTOPMOST = new IntPtr(-2);

        readonly Timer follow = new Timer { Interval = 100 };
        readonly Func<IntPtr> target;
        string message = "";
        readonly Font big = new Font("Segoe UI", 16f, FontStyle.Bold);
        readonly Font small = new Font("Segoe UI", 11f);
        double dimness = 1.0;
        bool topmost;

        public DimOverlay(Func<IntPtr> target, double dimness)
        {
            this.target = target;
            this.dimness = Clamp(dimness);
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            BackColor = Color.Black;
            DoubleBuffered = true;
            Text = "VN Hook Translator — game hidden";
            follow.Tick += (s, e) => Follow();
        }

        static double Clamp(double v) => v < 0 ? 0 : v > 1 ? 1 : v;

        /// <summary>0 = see-through, 1 = completely black.</summary>
        public double Dimness
        {
            get { return dimness; }
            set { dimness = Clamp(value); ApplyAlpha(); }
        }

        void ApplyAlpha()
        {
            if (!IsHandleCreated) return;
            // Set the layered alpha ourselves (WinForms' Opacity can't reach a solid 1.0 on a layered window).
            SetLayeredWindowAttributes(Handle, 0, (byte)Math.Round(dimness * 255), 0x2 /* LWA_ALPHA */);
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            ApplyAlpha();
        }

        protected override bool ShowWithoutActivation => true;

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= 0x80000 /* LAYERED */ | 0x20 /* TRANSPARENT: clicks go through */ | 0x80 /* TOOLWINDOW */ | 0x08000000 /* NOACTIVATE */;
                return cp;
            }
        }

        public void SetMessage(string text)
        {
            if (text == message) return;
            message = text ?? "";
            Invalidate();
        }

        public void Start()
        {
            if (!Visible) Show();
            follow.Start();
            Follow();
        }

        public void Stop()
        {
            follow.Stop();
            Hide();
        }

        void Follow()
        {
            IntPtr game = target();
            if (game == IntPtr.Zero || !IsWindow(game) || !IsWindowVisible(game) || IsIconic(game))
            {
                if (Visible) Hide();
                return;
            }
            RECT rc;
            if (!GetClientRect(game, out rc) || rc.Right <= 0 || rc.Bottom <= 0) return;
            var p = new POINT();
            ClientToScreen(game, ref p);
            var bounds = new Rectangle(p.X, p.Y, rc.Right, rc.Bottom);
            const uint flags = SWP_NOACTIVATE | SWP_SHOWWINDOW | SWP_NOOWNERZORDER;

            // While the game is the active window, stay "always on top" so the game can never draw over us.
            IntPtr fg = GetForegroundWindow();
            if (fg == game || fg == Handle)
            {
                if (!topmost || Bounds != bounds || !Visible)
                {
                    SetWindowPos(Handle, HWND_TOPMOST, bounds.X, bounds.Y, bounds.Width, bounds.Height, flags);
                    topmost = true;
                }
                return;
            }
            if (topmost)
            {
                SetWindowPos(Handle, HWND_NOTOPMOST, bounds.X, bounds.Y, bounds.Width, bounds.Height, flags);
                topmost = false;
            }

            // Otherwise sit directly above the game: behind whatever window is in front of it,
            // so other apps still cover it normally.
            IntPtr above = GetWindow(game, GW_HWNDPREV);
            if (above == Handle)
            {
                if (Bounds != bounds || !Visible)
                    SetWindowPos(Handle, IntPtr.Zero, bounds.X, bounds.Y, bounds.Width, bounds.Height, SWP_NOACTIVATE | SWP_SHOWWINDOW | SWP_NOZORDER | SWP_NOOWNERZORDER);
                return;
            }
            SetWindowPos(Handle, above == IntPtr.Zero ? HWND_TOP : above, bounds.X, bounds.Y, bounds.Width, bounds.Height,
                SWP_NOACTIVATE | SWP_SHOWWINDOW | SWP_NOOWNERZORDER);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            var g = e.Graphics;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
            var area = ClientRectangle;
            var fmt = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
            var top = new Rectangle(area.X, area.Y, area.Width, area.Height / 2 + 10);
            g.DrawString("Game hidden so you don't get spoiled", big, Brushes.Gainsboro, new RectangleF(top.X, top.Bottom - 60, top.Width, 40), fmt);
            if (message.Length > 0)
                g.DrawString(message, small, Brushes.Gray, new RectangleF(area.X + 20, top.Bottom - 10, area.Width - 40, 80), fmt);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) { follow.Dispose(); big.Dispose(); small.Dispose(); }
            base.Dispose(disposing);
        }
    }
}
