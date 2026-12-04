using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace VNHook
{
    /// <summary>
    /// "Overlay" display mode: a click-through box drawn over the game window. The game keeps its own text and never
    /// waits. Per-pixel alpha (UpdateLayeredWindow), so the box can be see-through (or blur the game behind it) while
    /// the text stays solid. Follows the game window and stays just above it in the window stack.
    /// One box shows the dialogue; small "label" boxes cover the game's name box and its choices.
    /// The box can glide to its new place and size (instead of snapping), and the translation can type itself out.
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
        [DllImport("user32.dll")] static extern bool GetCursorPos(out POINT p);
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

        // Blur behind the box: the same (undocumented but long-standing) call Windows uses for its own blurred surfaces.
        [DllImport("user32.dll")] static extern int SetWindowCompositionAttribute(IntPtr h, ref CompositionData data);
        [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr h, int attr, ref int value, int size);
        [StructLayout(LayoutKind.Sequential)] struct AccentPolicy { public int State, Flags, GradientColor, AnimationId; }
        [StructLayout(LayoutKind.Sequential)] struct CompositionData { public int Attribute; public IntPtr Data; public int Size; }

        const uint GW_HWNDPREV = 3;
        const uint SWP_NOSIZE = 0x1, SWP_NOMOVE = 0x2, SWP_NOACTIVATE = 0x10, SWP_SHOWWINDOW = 0x40, SWP_NOOWNERZORDER = 0x200;
        static readonly IntPtr HWND_TOP = IntPtr.Zero, HWND_TOPMOST = new IntPtr(-1), HWND_NOTOPMOST = new IntPtr(-2);

        public static readonly string[] ColorNames = { "White", "Cream", "Light yellow", "Light blue", "Pink", "Light green" };
        internal static readonly Color[] Colors =
        {
            Color.White, Color.FromArgb(255, 244, 228), Color.FromArgb(255, 240, 150),
            Color.FromArgb(170, 215, 255), Color.FromArgb(255, 185, 215), Color.FromArgb(175, 240, 180),
        };
        public static readonly string[] PositionNames = { "Bottom", "Middle", "Top" };
        public static readonly string[] AlignNames = { "Left", "Centre", "Right" };

        const double GlideMs = 220;   // how long the box takes to move/resize to its new place

        /// <summary>One box ready to draw: its size, the text (placed inside it) and where each typed-out character is.</summary>
        sealed class BoxLayout : IDisposable
        {
            public int Width, Height;
            public float Radius, Size;
            public bool Label;   // covers the game's own text exactly (name box, choice): always opaque enough to hide it
            public readonly List<Tuple<GraphicsPath, Color, bool>> Items = new List<Tuple<GraphicsPath, Color, bool>>();   // path, colour, types out
            public RectangleF[] Chars = new RectangleF[0];
            public readonly Dictionary<GraphicsPath, float> Sizes = new Dictionary<GraphicsPath, float>();   // text size of a path, when not Size
            public bool Learn;                  // the Learning page's reading aids: the Japanese with furigana and colours
            public RectangleF[] Words;          // learn: where each word of the line is (index = word number; empty = not drawn)
            public RectangleF TlArea;           // learn: where the translation (or its "hover to show" note) is
            public void Dispose() { foreach (var i in Items) i.Item1.Dispose(); }
        }

        readonly Timer follow = new Timer { Interval = 50 };
        readonly Func<IntPtr> target;
        readonly Func<AppSettings> settings;
        readonly Func<RectangleF?> autoArea;   // dialogue: the game's text area (fractions), when found; label: where to sit
        readonly bool label;                   // a name-box or choice label instead of the dialogue box
        readonly Func<RectangleF?> textArea;   // dialogue: where the current line's own text is (fractions), when measured
        readonly Func<bool> autoHide;          // true while the game shows no text where this box sits
        string original = "", translation = "";
        string rawOriginal = "";        // the line as the game sent it (the Learning page numbers its words the same way)
        bool tlRevealed;                // learn + hide the translation: the player hovered it
        int hoverWord = -1;
        Rectangle hoverRect;

        /// <summary>Learn mode: the mouse moved onto a word of the line (word number), or off it (-1). With the word's and the game's place on screen.</summary>
        public event Action<string, int, Rectangle, Rectangle> WordHover;

        /// <summary>Testing: where the mouse is taken to be (null: the real mouse).</summary>
        public static Point? FakeCursor;
        bool hidden;           // spoiler protection, or no line yet
        bool topmost;

        BoxLayout layout;
        string layoutKey = "";
        Rectangle goal;                 // where the box should be (client coordinates of the game)
        RectangleF shown, glideFrom;    // where it is now, and where the current glide started
        DateTime glideStart;
        bool gliding;
        string typedFor = "";           // the translation being typed out
        DateTime typeStart;
        string presentedKey = "";
        Rectangle presentedBounds;

        public TextOverlay(Func<IntPtr> target, Func<AppSettings> settings, Func<RectangleF?> autoArea = null, bool label = false,
                           Func<RectangleF?> textArea = null, Func<bool> autoHide = null)
        {
            this.target = target;
            this.settings = settings;
            this.autoArea = autoArea;
            this.label = label;
            this.textArea = textArea;
            this.autoHide = autoHide;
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
            if ((original ?? "") != rawOriginal) { rawOriginal = original ?? ""; tlRevealed = false; }
            this.original = OneParagraph(original, true);
            this.translation = OneParagraph(translation, false);
            if (this.translation.Length == 0) typedFor = "";
            else if (this.translation != typedFor) { typedFor = this.translation; typeStart = DateTime.Now; }   // types out from the start
            Follow();
        }

        /// <summary>Label boxes: the text to show (empty hides the label).</summary>
        public void SetText(string text) => SetLine("", text);

        public void Clear() => SetLine("", "");

        // The game's own line breaks fit the game's text box, not this one: the box wraps the text itself.
        static string OneParagraph(string s, bool japanese)
        {
            if (string.IsNullOrEmpty(s)) return "";
            s = s.Replace("\r", "");
            if (s.IndexOf('\n') < 0) return s.Trim();
            var sb = new System.Text.StringBuilder();
            foreach (var raw in s.Split('\n'))
            {
                string p = raw.Trim(' ', '\t', '　');
                if (p.Length == 0) continue;
                if (sb.Length > 0 && !japanese) sb.Append(' ');
                sb.Append(p);
            }
            return sb.ToString();
        }

        public bool Hidden
        {
            get { return hidden; }
            set { if (hidden == value) return; hidden = value; Follow(); }
        }

        /// <summary>Testing: saves the box as it looks now (without the game behind it) to a PNG file.</summary>
        public bool SaveFrame(string path)
        {
            var l = layout;
            if (l == null || !Visible) return false;
            var s = settings();
            using (var bmp = Compose(s, l, Math.Max(1, (int)Math.Round(shown.Width)), Math.Max(1, (int)Math.Round(shown.Height)), int.MaxValue))
                bmp.Save(path, ImageFormat.Png);
            return true;
        }

        /// <summary>Re-reads the overlay settings (size, colour…).</summary>
        public void ReloadSettings() { layoutKey = ""; presentedKey = ""; Follow(); }

        public void Start()
        {
            follow.Start();
            Follow();
        }

        public void Stop()
        {
            follow.Stop();
            if (Visible) Hide();
            EndHover();
        }

        void EndHover()
        {
            if (hoverWord < 0) return;
            hoverWord = -1;
            WordHover?.Invoke(rawOriginal, -1, Rectangle.Empty, Rectangle.Empty);
        }

        bool LearnMode(AppSettings s) => !label && s.LearnInGame && rawOriginal.Length > 0 && Learning.Ready() == null;

        // Learn mode: which word the mouse is on (the box is click-through, so the mouse is watched instead). Only
        // while the game (or one of these boxes) is in front, so a window over the game doesn't trigger it.
        void PollHover(AppSettings s, IntPtr game, Rectangle bounds, Rectangle gameRect)
        {
            int idx = -1;
            var rect = Rectangle.Empty;
            var lay = layout;
            if (lay != null && lay.Learn && lay.Words != null)
            {
                Point cur;
                POINT c;
                if (FakeCursor.HasValue) cur = FakeCursor.Value;
                else if (GetCursorPos(out c)) cur = new Point(c.X, c.Y);
                else cur = new Point(-99999, -99999);
                IntPtr fg = GetForegroundWindow();
                bool front = fg == game || FakeCursor.HasValue;
                if (!front) lock (Boxes) front = Boxes.Contains(fg);
                if (front && bounds.Contains(cur))
                {
                    var local = new PointF(cur.X - bounds.X, cur.Y - bounds.Y);
                    for (int i = 0; i < lay.Words.Length; i++)
                        if (!lay.Words[i].IsEmpty && lay.Words[i].Contains(local))
                        {
                            idx = i;
                            rect = Rectangle.Round(lay.Words[i]);
                            rect.Offset(bounds.X, bounds.Y);
                            break;
                        }
                    if (s.LearnHideTl && !tlRevealed && !lay.TlArea.IsEmpty && lay.TlArea.Contains(local)) { tlRevealed = true; layoutKey = ""; }
                }
            }
            bool moved = idx >= 0 && (Math.Abs(rect.X - hoverRect.X) > 2 || Math.Abs(rect.Y - hoverRect.Y) > 2);
            if (idx == hoverWord && !moved) return;
            hoverWord = idx;
            hoverRect = rect;
            WordHover?.Invoke(rawOriginal, idx, rect, gameRect);
        }

        void Follow()
        {
            if (IsDisposed) return;
            IntPtr game = target();
            RectangleF? area = autoArea != null ? autoArea() : null;
            if (hidden || (original.Length == 0 && translation.Length == 0) || game == IntPtr.Zero ||
                !IsWindow(game) || !IsWindowVisible(game) || IsIconic(game) || (label && area == null) || (autoHide != null && autoHide()))
            {
                if (Visible) Hide();
                gliding = false;
                follow.Interval = 50;
                EndHover();
                return;
            }
            RECT rc;
            if (!GetClientRect(game, out rc) || rc.Right <= 0 || rc.Bottom <= 0) return;
            var p = new POINT();
            ClientToScreen(game, ref p);
            int gw = rc.Right, gh = rc.Bottom;

            var s = settings();
            Rectangle want = label ? LabelGoal(s, area.Value, gw, gh) : DialogueGoal(s, s.OverlayAutoPlace ? area : null, gw, gh);
            DateTime now = DateTime.Now;

            // Glide to the new place and size, or snap there.
            if (!Visible)
            {
                goal = want;
                shown = want;
                gliding = false;
            }
            else if (want != goal)
            {
                goal = want;
                if (s.OverlayAnimate) { glideFrom = shown; glideStart = now; gliding = true; }
                else { shown = want; gliding = false; }
            }
            if (gliding)
            {
                double t = (now - glideStart).TotalMilliseconds / GlideMs;
                if (t >= 1) { shown = goal; gliding = false; }
                else
                {
                    float e = (float)(1 - Math.Pow(1 - t, 3));   // ease out
                    shown = new RectangleF(glideFrom.X + (goal.X - glideFrom.X) * e, glideFrom.Y + (goal.Y - glideFrom.Y) * e,
                                           glideFrom.Width + (goal.Width - glideFrom.Width) * e, glideFrom.Height + (goal.Height - glideFrom.Height) * e);
                }
            }

            // Type the translation out.
            int typed = int.MaxValue;
            bool typing = false;
            if (!label && s.OverlayTextSpeed > 0 && translation.Length > 0 && layout.Chars.Length > 0)
            {
                typed = (int)((now - typeStart).TotalSeconds * s.OverlayTextSpeed);
                typing = typed < layout.Chars.Length;
                if (!typing) typed = int.MaxValue;
            }

            var r = new Rectangle((int)Math.Round(shown.X), (int)Math.Round(shown.Y),
                                  Math.Max(1, (int)Math.Round(shown.Width)), Math.Max(1, (int)Math.Round(shown.Height)));
            var bounds = new Rectangle(p.X + r.X, p.Y + r.Y, r.Width, r.Height);
            string key = layoutKey + "\u0002" + r.Width + "x" + r.Height + "\u0002" + typed;
            bool showNow = !Visible;
            if (showNow) presentedKey = "";
            if (s.OverlayBlur != blurOn) SetBlur(s.OverlayBlur);
            if (key != presentedKey || bounds != presentedBounds)
            {
                using (var bmp = Compose(s, layout, r.Width, r.Height, typed)) Present(bmp, bounds);
                presentedKey = key;
                presentedBounds = bounds;
            }
            if (showNow) Show();
            KeepAbove(game);
            if (s.LearnInGame || hoverWord >= 0) PollHover(s, game, bounds, new Rectangle(p.X, p.Y, gw, gh));
            follow.Interval = gliding || typing ? 15 : 50;   // smooth while something moves
        }

        Rectangle DialogueGoal(AppSettings s, RectangleF? area, int gw, int gh)
        {
            int w, x, minH = 0, minW = 0, areaY = 0, areaH = 0;
            RectangleF? jp = area != null && textArea != null ? textArea() : null;
            if (jp != null)
            {
                // Sized to the game's own text of this line (so it covers it, and no more), as wide as the translation
                // needs but never past the right end of the game's text area.
                var a = area.Value;
                var t = jp.Value;
                float right = Math.Max(a.Right, 1f - a.Left);
                int padX = Math.Max(6, (int)(gw * 0.012f)), padY = Math.Max(4, (int)(gh * 0.01f));
                x = Math.Max(0, (int)(t.Left * gw) - padX);
                int jw = (int)(t.Width * gw) + padX * 2;
                minW = jw;   // always covers the game's own text
                int maxW = Math.Max(jw, (int)(right * gw) + padX - x);
                w = Math.Max(jw, Math.Min(maxW, NaturalWidth(s, gh)));
                w = Math.Min(w, gw - x);
                areaY = (int)(t.Top * gh) - padY;
                areaH = (int)(t.Height * gh) + padY * 2;
                minH = Math.Min(gh, areaH);
            }
            else if (area != null)
            {
                // On the game's own text box. Text boxes are nearly always centred, while the text found so far may not
                // reach the right end (only long lines do), so the box is widened to mirror the text's left edge.
                var a = area.Value;
                float l = a.Left, r = a.Right;
                if (l < 0.5f && r > 0.5f) { float half = Math.Max(0.5f - l, r - 0.5f); l = 0.5f - half; r = 0.5f + half; }
                int padX = Math.Max(6, (int)(gw * 0.015f)), padY = Math.Max(4, (int)(gh * 0.012f));
                int ax = (int)(l * gw) - padX, aw = (int)((r - l) * gw) + padX * 2;
                areaY = (int)(a.Top * gh) - padY;
                areaH = (int)(a.Height * gh) + padY * 2;
                w = Math.Min(gw, Math.Max(Math.Max(120, gw / 4), aw));
                x = Math.Max(0, Math.Min(gw - w, ax + (aw - w) / 2));
                minH = Math.Min(gh, areaH);
            }
            else
            {
                w = Math.Max(120, (int)(gw * Clamp(s.OverlayWidth, 20, 100) / 100));
                x = (gw - w) / 2;
            }
            bool learn = LearnMode(s);
            string key = string.Join("\u0001", "d", original, translation, w, gh, minH, s.OverlayFontSize, s.OverlayFont, s.OverlayColor,
                                     s.OverlayBgOpacity, s.OverlayShowOriginal, s.OverlayOutline, s.OverlayBlur, s.OverlayAlign,
                                     learn ? "L" + s.LearnFurigana + s.LearnColors + s.LearnHideTl + tlRevealed + rawOriginal : "");
            if (key != layoutKey || layout == null)
            {
                layout?.Dispose();
                layout = learn ? BuildLearn(s, w, gh, minH, minW) : BuildDialogue(s, w, gh, minH, minW);
                layoutKey = key;
            }
            int h = layout.Height, y;
            if (jp != null) y = areaY;                            // over the game's text, growing downwards if it needs more room
            else if (area != null) y = areaY + (areaH - h) / 2;   // centred on the text area (a long translation grows both ways)
            else
            {
                int edge = (int)(gh * Clamp(s.OverlayOffset, 0, 45) / 100);
                y = s.OverlayPosition == 2 ? edge : s.OverlayPosition == 1 ? (gh - h) / 2 : gh - h - edge;
            }
            y = Math.Max(0, Math.Min(gh - h, y));
            if (jp == null) x += (w - layout.Width) / 2;   // centred boxes stay centred after trimming
            w = layout.Width;   // trimmed to the wrapped text, so the gap is the same on both sides
            return new Rectangle(x, y, w, h);
        }

        // A name box or a choice: exactly over the game's own, the text centred and sized to fit it.
        Rectangle LabelGoal(AppSettings s, RectangleF a, int gw, int gh)
        {
            int padX = Math.Max(4, (int)(gw * 0.008f)), padY = Math.Max(2, (int)(gh * 0.006f));
            int y = Math.Max(0, (int)(a.Top * gh) - padY);
            int h = Math.Max(16, Math.Min(gh - y, (int)(a.Height * gh) + padY * 2));
            // As wide as the translation needs at full size (English runs longer than the Japanese it covers),
            // centred on the game's text, at most three quarters of the window; only then is the text made smaller.
            int w = Math.Max(24, (int)(a.Width * gw) + padX * 2);
            w = Math.Max(w, Math.Min((int)(gw * 0.75f), LabelWidth(s, h, gh)));
            int x = Math.Max(0, Math.Min(gw - w, (int)((a.Left + a.Width / 2) * gw) - w / 2));
            string key = string.Join("\u0001", "l", translation, w, h, gh, s.OverlayFontSize, s.OverlayFont, s.OverlayColor,
                                     s.OverlayBgOpacity, s.OverlayOutline, s.OverlayBlur);
            if (key != layoutKey || layout == null)
            {
                layout?.Dispose();
                layout = BuildLabel(s, w, h, gh);
                layoutKey = key;
            }
            return new Rectangle(x, y, w, h);
        }

        // The label's width with its text on one line at full size.
        int LabelWidth(AppSettings s, int height, int gameHeight)
        {
            float scale = Math.Max(0.5f, gameHeight / 720f);
            float size = LabelSize(s, height, scale);
            using (var family = Family(s))
            using (var fmt = new StringFormat(StringFormat.GenericTypographic) { FormatFlags = StringFormatFlags.NoWrap })
            using (var p = new GraphicsPath())
            {
                var style = family.IsStyleAvailable(FontStyle.Bold) ? FontStyle.Bold : FontStyle.Regular;
                p.AddString(translation, family, (int)style, size, new PointF(0, 0), fmt);
                return (int)Math.Ceiling(p.GetBounds().Width + Math.Max(4, height * 0.18f) * 2 + size * 0.8f);
            }
        }

        // As big as the dialogue text, but never much taller than the game's own text there.
        static float LabelSize(AppSettings s, int height, float scale) => Math.Min((float)Clamp(s.OverlayFontSize, 8, 96) * scale, height * 0.85f);

        bool blurOn;

        void SetBlur(bool on)
        {
            blurOn = on;
            ApplyBlur(Handle, on);
        }

        internal static void ApplyBlur(IntPtr handle, bool on)
        {
            try
            {
                var accent = new AccentPolicy { State = on ? 3 /* ACCENT_ENABLE_BLURBEHIND */ : 0 };
                int size = Marshal.SizeOf(accent);
                IntPtr mem = Marshal.AllocHGlobal(size);
                try
                {
                    Marshal.StructureToPtr(accent, mem, false);
                    var data = new CompositionData { Attribute = 19 /* WCA_ACCENT_POLICY */, Data = mem, Size = size };
                    SetWindowCompositionAttribute(handle, ref data);
                }
                finally { Marshal.FreeHGlobal(mem); }
                // Windows 11 rounds the blurred area's corners like the box's own (older Windows ignores this).
                int round = on ? 2 /* DWMWCP_ROUND */ : 1 /* DWMWCP_DONOTROUND */;
                DwmSetWindowAttribute(handle, 33 /* DWMWA_WINDOW_CORNER_PREFERENCE */, ref round, sizeof(int));
            }
            catch { }
        }

        void Present(Bitmap frame, Rectangle bounds) => PresentLayered(Handle, frame, bounds, 255);

        internal static void PresentLayered(IntPtr handle, Bitmap frame, Rectangle bounds, byte alpha)
        {
            IntPtr screen = GetDC(IntPtr.Zero), mem = CreateCompatibleDC(screen), bmp = IntPtr.Zero, old = IntPtr.Zero;
            try
            {
                bmp = frame.GetHbitmap(Color.FromArgb(0));
                old = SelectObject(mem, bmp);
                var size = new SIZE { CX = frame.Width, CY = frame.Height };
                var src = new POINT();
                var dst = new POINT { X = bounds.X, Y = bounds.Y };
                var blend = new BLEND { Op = 0, Flags = 0, Alpha = alpha, Format = 1 /* AC_SRC_ALPHA */ };
                UpdateLayeredWindow(handle, screen, ref dst, ref size, mem, ref src, 0, ref blend, 2 /* ULW_ALPHA */);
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
        // Every overlay box (dialogue, name, choices): they stack together right above the game.
        static readonly System.Collections.Generic.HashSet<IntPtr> Boxes = new System.Collections.Generic.HashSet<IntPtr>();

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            lock (Boxes) Boxes.Add(Handle);
        }

        protected override void OnHandleDestroyed(EventArgs e)
        {
            lock (Boxes) Boxes.Remove(Handle);
            base.OnHandleDestroyed(e);
        }

        void KeepAbove(IntPtr game)
        {
            const uint keep = SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_NOOWNERZORDER;
            IntPtr fg = GetForegroundWindow();
            bool fgOurs;
            lock (Boxes) fgOurs = Boxes.Contains(fg);
            if (fg == game || fgOurs)
            {
                if (!topmost) { SetWindowPos(Handle, HWND_TOPMOST, 0, 0, 0, 0, keep); topmost = true; }
                return;
            }
            if (topmost) { SetWindowPos(Handle, HWND_NOTOPMOST, 0, 0, 0, 0, keep); topmost = false; }
            // Already in the group of boxes sitting right above the game? Then leave the order alone: moving one box
            // under another every few milliseconds is what made them flash.
            IntPtr w = GetWindow(game, GW_HWNDPREV);
            for (int i = 0; i < 16 && w != IntPtr.Zero; i++)
            {
                bool ours;
                lock (Boxes) ours = Boxes.Contains(w);
                if (!ours) break;
                if (w == Handle) return;
                w = GetWindow(w, GW_HWNDPREV);
            }
            // Otherwise go just above that group (under whatever window is above it).
            SetWindowPos(Handle, w == IntPtr.Zero ? HWND_TOP : w, 0, 0, 0, 0, keep);
        }

        static double Clamp(double v, double lo, double hi) => v < lo ? lo : v > hi ? hi : v;

        string naturalKey;
        int naturalWidth;

        // How wide the box would be with the translation on one line (it wraps when the box is narrower).
        int NaturalWidth(AppSettings s, int gameHeight)
        {
            string text = translation.Length > 0 ? translation : original;
            bool learn = LearnMode(s);
            string key = string.Join("\u0001", text, original, gameHeight, s.OverlayFontSize, s.OverlayFont, s.OverlayShowOriginal, learn);
            if (key == naturalKey) return naturalWidth;
            float scale = Math.Max(0.5f, gameHeight / 720f);
            float size = (float)Clamp(s.OverlayFontSize, 8, 96) * scale;
            float pad = Math.Max(8, size * 0.55f);
            float widest = 0;
            using (var family = Family(s))
            using (var fmt = new StringFormat(StringFormat.GenericTypographic) { FormatFlags = StringFormatFlags.NoWrap })
            {
                var style = family.IsStyleAvailable(FontStyle.Bold) ? FontStyle.Bold : FontStyle.Regular;
                using (var p = new GraphicsPath())
                {
                    p.AddString(text, family, (int)style, size, new PointF(0, 0), fmt);
                    widest = p.GetBounds().Width;
                }
                if (learn)
                {
                    using (var jp = JpFamily(s))
                    using (var p = new GraphicsPath())
                    {
                        p.AddString(original, jp, (int)(jp.IsStyleAvailable(FontStyle.Bold) ? FontStyle.Bold : FontStyle.Regular), size, new PointF(0, 0), fmt);
                        widest = Math.Max(widest * 0.8f, p.GetBounds().Width * 1.04f);
                    }
                }
                else if (s.OverlayShowOriginal && translation.Length > 0 && original.Length > 0)
                    using (var p = new GraphicsPath())
                    {
                        p.AddString(original, family, (int)FontStyle.Regular, size * 0.72f, new PointF(0, 0), fmt);
                        widest = Math.Max(widest, p.GetBounds().Width);
                    }
            }
            naturalKey = key;
            naturalWidth = (int)Math.Ceiling(widest + pad * 2 + size * 0.6f);   // a little slack: wrapping measures a bit wider
            return naturalWidth;
        }

        internal static FontFamily Family(AppSettings s)
        {
            try { return string.IsNullOrWhiteSpace(s.OverlayFont) ? new FontFamily("Segoe UI") : new FontFamily(s.OverlayFont.Trim()); }
            catch { return new FontFamily("Segoe UI"); }
        }

        BoxLayout BuildDialogue(AppSettings s, int width, int gameHeight, int minHeight, int minWidth = 0)
        {
            float scale = Math.Max(0.5f, gameHeight / 720f);
            float size = (float)Clamp(s.OverlayFontSize, 8, 96) * scale;
            float pad = Math.Max(8, size * 0.55f);
            float textW = width - pad * 2;
            var color = Colors[Math.Max(0, Math.Min(Colors.Length - 1, s.OverlayColor))];
            var dim = Color.FromArgb(200, 200, 205);
            var lay = new BoxLayout { Width = width, Size = size, Radius = Math.Min(14 * scale, 40) };

            using (var family = Family(s))
            using (var fmt = new StringFormat(StringFormat.GenericTypographic))
            {
                fmt.Alignment = s.OverlayAlign == 1 ? StringAlignment.Center : s.OverlayAlign == 2 ? StringAlignment.Far : StringAlignment.Near;
                fmt.FormatFlags &= ~StringFormatFlags.LineLimit;

                // Lines of the box: (text, size, colour, bold, types out)
                var parts = new List<Tuple<string, float, Color, bool, bool>>();
                if (translation.Length > 0)
                {
                    if (s.OverlayShowOriginal && original.Length > 0) parts.Add(Tuple.Create(original, size * 0.72f, dim, false, false));
                    parts.Add(Tuple.Create(translation, size, color, true, true));
                }
                else if (original.Length > 0)
                {
                    // Still translating: the original, dimmed, so the box doesn't jump around when the translation lands.
                    parts.Add(Tuple.Create(original, size * (s.OverlayShowOriginal ? 0.72f : 1f), dim, false, false));
                }

                float y = pad;
                foreach (var part in parts)
                {
                    var path = new GraphicsPath();
                    var style = part.Item4 && family.IsStyleAvailable(FontStyle.Bold) ? FontStyle.Bold : FontStyle.Regular;
                    var rect = new RectangleF(pad, y, textW, 100000);
                    path.AddString(part.Item1, family, (int)style, part.Item2, rect, fmt);
                    if (part.Item5) lay.Chars = CharBoxes(part.Item1, family, style, part.Item2, rect, fmt);
                    var b = path.GetBounds();
                    float bottom = b.Height > 0 ? b.Bottom : y + part.Item2;
                    lay.Items.Add(Tuple.Create(path, part.Item3, part.Item5));
                    y = bottom + size * 0.35f;
                }
                int height = (int)Math.Ceiling(y - size * 0.35f + pad);
                height = Math.Max(height, (int)(size + pad * 2));
                if (minHeight > height)
                {
                    // Taller box (covering the game's text box): keep the text in the middle of it.
                    float dy = (minHeight - height) / 2f;
                    using (var m = new Matrix())
                    {
                        m.Translate(0, dy);
                        foreach (var it in lay.Items) it.Item1.Transform(m);
                    }
                    for (int i = 0; i < lay.Chars.Length; i++) lay.Chars[i].Offset(0, dy);
                    height = minHeight;
                }
                lay.Height = height;

                // Wrapped lines rarely fill the width they were wrapped in: trim the box to the text so the space
                // on the right matches the space on the left (the text moves with it for centred/right alignment).
                RectangleF ink = RectangleF.Empty;
                foreach (var it in lay.Items) { var b = it.Item1.GetBounds(); if (b.Width > 0) ink = ink.IsEmpty ? b : RectangleF.Union(ink, b); }
                if (!ink.IsEmpty)
                {
                    int trimmed = Math.Max(minWidth, (int)Math.Ceiling(ink.Width + pad * 2));
                    if (trimmed < width)
                    {
                        float dx = pad - ink.X;
                        if (minWidth > ink.Width + pad * 2 && s.OverlayAlign == 0) dx = 0;   // wider than the text only to cover the game's: keep it left
                        using (var m = new Matrix()) { m.Translate(dx, 0); foreach (var it in lay.Items) it.Item1.Transform(m); }
                        for (int i = 0; i < lay.Chars.Length; i++) lay.Chars[i].Offset(dx, 0);
                        lay.Width = width = trimmed;
                    }
                }
                lay.Radius = Math.Min(lay.Radius, height / 2f);
            }
            return lay;
        }

        // ------------------------------------------------------------------ learn mode ("Apply to game")

        /// <summary>A font with Japanese in it for the Japanese line (the overlay font is often a Latin one).</summary>
        internal static FontFamily JpFamily(AppSettings s)
        {
            foreach (var name in new[] { "Yu Gothic UI", "Meiryo UI", "Meiryo", "MS UI Gothic" })
                try { return new FontFamily(name); } catch { }
            return Family(s);
        }

        // The Learning page's word colours (a little brighter where the page's are dim: the game is behind them).
        internal static Color KindColor(string kind, Color text)
        {
            switch (kind)
            {
                case "noun": case "num": case "prefix": case "suffix": return Color.FromArgb(143, 195, 255);
                case "name": return Color.FromArgb(255, 210, 122);
                case "pron": return Color.FromArgb(127, 219, 230);
                case "verb": return Color.FromArgb(255, 143, 179);
                case "adj": case "prenoun": return Color.FromArgb(255, 178, 125);
                case "adjn": return Color.FromArgb(247, 197, 139);
                case "adv": return Color.FromArgb(168, 224, 127);
                case "part": return Color.FromArgb(178, 171, 208);
                case "aux": return Color.FromArgb(198, 171, 255);
                case "conj": case "interj": return Color.FromArgb(111, 224, 194);
                case "sym": return Color.FromArgb(185, 180, 205);
            }
            return text;
        }

        static readonly string NoLineStart = "、。，．・：；？！」』）】〉》…‥ーゃゅょっぁぃぅぇぉャュョッァィゥェォ～";

        // The Japanese line word by word (furigana over the kanji, each word in its type's colour), the translation
        // under it. Every word's place is kept so the mouse can be matched to it.
        BoxLayout BuildLearn(AppSettings s, int width, int gameHeight, int minHeight, int minWidth)
        {
            float scale = Math.Max(0.5f, gameHeight / 720f);
            float size = (float)Clamp(s.OverlayFontSize, 8, 96) * scale;
            float pad = Math.Max(8, size * 0.55f);
            float textW = width - pad * 2;
            var color = Colors[Math.Max(0, Math.Min(Colors.Length - 1, s.OverlayColor))];
            var lay = new BoxLayout { Width = width, Size = size, Radius = Math.Min(14 * scale, 40), Learn = true };
            var words = Learning.Analyze(rawOriginal);
            lay.Words = new RectangleF[words.Count];
            bool furi = s.LearnFurigana;
            float rubySize = size * 0.46f;
            float rubyH = furi ? rubySize * 1.12f : 0;
            float lineH = size * 1.32f + rubyH;
            var rubyColor = Color.FromArgb(226, 220, 244);
            GraphicsPath note = null;   // "hover here to show the translation"
            float y = pad;

            using (var jp = JpFamily(s))
            using (var family = Family(s))
            using (var tmp = new Bitmap(1, 1))
            using (var g = Graphics.FromImage(tmp))
            using (var fmt = new StringFormat(StringFormat.GenericTypographic))
            {
                fmt.FormatFlags |= StringFormatFlags.MeasureTrailingSpaces | StringFormatFlags.NoWrap;
                var jpStyle = jp.IsStyleAvailable(FontStyle.Bold) ? FontStyle.Bold : FontStyle.Regular;
                using (var font = new Font(jp, size, jpStyle, GraphicsUnit.Pixel))
                using (var rubyFont = new Font(jp, rubySize, jpStyle, GraphicsUnit.Pixel))
                {
                    Func<string, Font, float> measure = (t, f) => t.Length == 0 ? 0 : g.MeasureString(t, f, PointF.Empty, fmt).Width;

                    // Each word as pieces: (text, reading); a piece is as wide as the wider of the two.
                    var pieces = new List<string[]>[words.Count];
                    var widths = new float[words.Count];
                    for (int i = 0; i < words.Count; i++)
                    {
                        var w = words[i];
                        if (w.Break || w.Kind == "space" || w.Text.Trim().Length == 0) continue;
                        pieces[i] = furi && w.Ruby != null ? w.Ruby : new List<string[]> { new[] { w.Text, "" } };
                        foreach (var pc in pieces[i]) widths[i] += Math.Max(measure(pc[0], font), measure(pc[1], rubyFont));
                    }

                    // Lines: words never split; punctuation and small kana never start a line.
                    var lines = new List<List<int>>();
                    var cur = new List<int>();
                    float x = 0;
                    for (int i = 0; i < words.Count; i++)
                    {
                        if (pieces[i] == null) continue;
                        bool stick = NoLineStart.IndexOf(words[i].Text[0]) >= 0;
                        if (cur.Count > 0 && x + widths[i] > textW && !stick) { lines.Add(cur); cur = new List<int>(); x = 0; }
                        cur.Add(i);
                        x += widths[i];
                    }
                    if (cur.Count > 0) lines.Add(cur);

                    var ruby = new GraphicsPath();
                    foreach (var line in lines)
                    {
                        float lw = line.Sum(i => widths[i]);
                        float lx = pad + (s.OverlayAlign == 1 ? (textW - lw) / 2 : s.OverlayAlign == 2 ? textW - lw : 0);
                        foreach (int i in line)
                        {
                            var w = words[i];
                            var path = new GraphicsPath();
                            float wx = lx;
                            foreach (var pc in pieces[i])
                            {
                                float bw = measure(pc[0], font), rw = pc[1].Length > 0 ? measure(pc[1], rubyFont) : 0, pw = Math.Max(bw, rw);
                                path.AddString(pc[0], jp, (int)jpStyle, size, new PointF(wx + (pw - bw) / 2, y + rubyH), fmt);
                                if (rw > 0) ruby.AddString(pc[1], jp, (int)jpStyle, rubySize, new PointF(wx + (pw - rw) / 2, y + rubyH * 0.02f), fmt);
                                wx += pw;
                            }
                            lay.Items.Add(Tuple.Create(path, s.LearnColors ? KindColor(w.Kind, color) : color, false));
                            lay.Words[i] = new RectangleF(lx, y, wx - lx, lineH);
                            lx = wx;
                        }
                        y += lineH;
                    }
                    if (ruby.PointCount > 0) { lay.Items.Add(Tuple.Create(ruby, rubyColor, false)); lay.Sizes[ruby] = rubySize; }
                    else ruby.Dispose();

                    // The translation, smaller, under it (or a note to hover it, when it's hidden).
                    if (translation.Length > 0)
                    {
                        y += size * 0.12f;
                        float tlSize = size * 0.8f;
                        using (var tfmt = new StringFormat(StringFormat.GenericTypographic))
                        {
                            tfmt.Alignment = s.OverlayAlign == 1 ? StringAlignment.Center : s.OverlayAlign == 2 ? StringAlignment.Far : StringAlignment.Near;
                            tfmt.FormatFlags &= ~StringFormatFlags.LineLimit;
                            var tp = new GraphicsPath();
                            if (s.LearnHideTl && !tlRevealed)
                            {
                                float noteSize = size * 0.52f;
                                tp.AddString("hover here to show the translation", family, (int)FontStyle.Regular, noteSize, new RectangleF(pad, y, textW, 100000), tfmt);
                                lay.Items.Add(Tuple.Create(tp, Color.FromArgb(205, 198, 230), false));
                                lay.Sizes[tp] = noteSize;
                                note = tp;
                                y += tlSize * 1.4f;
                            }
                            else
                            {
                                var tstyle = family.IsStyleAvailable(FontStyle.Bold) ? FontStyle.Bold : FontStyle.Regular;
                                var rect = new RectangleF(pad, y, textW, 100000);
                                tp.AddString(translation, family, (int)tstyle, tlSize, rect, tfmt);
                                lay.Chars = CharBoxes(translation, family, tstyle, tlSize, rect, tfmt);
                                lay.Items.Add(Tuple.Create(tp, color, true));
                                lay.Sizes[tp] = tlSize;
                                var b = tp.GetBounds();
                                lay.TlArea = b;
                                y = (b.Height > 0 ? b.Bottom : y + tlSize) + size * 0.1f;
                            }
                        }
                    }
                    else y += size * 0.05f;
                }
            }

            int height = Math.Max((int)Math.Ceiling(y + pad * 0.8f), (int)(size + pad * 2));
            if (minHeight > height)
            {
                float dy = (minHeight - height) / 2f;
                Shift(lay, 0, dy);
                height = minHeight;
            }
            lay.Height = height;

            // Trimmed to the text, like the plain box, so the gaps either side match.
            RectangleF ink = RectangleF.Empty;
            foreach (var it in lay.Items) { var b = it.Item1.GetBounds(); if (b.Width > 0) ink = ink.IsEmpty ? b : RectangleF.Union(ink, b); }
            if (!ink.IsEmpty)
            {
                int trimmed = Math.Max(minWidth, (int)Math.Ceiling(ink.Width + pad * 2));
                if (trimmed < width)
                {
                    float dx = pad - ink.X;
                    if (minWidth > ink.Width + pad * 2 && s.OverlayAlign == 0) dx = 0;
                    Shift(lay, dx, 0);
                    lay.Width = trimmed;
                }
            }
            if (note != null)
            {
                // the whole width of the box, from the end of the Japanese down to the bottom
                var nb = note.GetBounds();
                lay.TlArea = RectangleF.FromLTRB(0, nb.Top - size * 0.35f, lay.Width, height);
            }
            lay.Radius = Math.Min(lay.Radius, height / 2f);
            return lay;
        }

        static void Shift(BoxLayout lay, float dx, float dy)
        {
            if (dx == 0 && dy == 0) return;
            using (var m = new Matrix())
            {
                m.Translate(dx, dy);
                foreach (var it in lay.Items) it.Item1.Transform(m);
            }
            for (int i = 0; i < lay.Chars.Length; i++) lay.Chars[i].Offset(dx, dy);
            if (lay.Words != null) for (int i = 0; i < lay.Words.Length; i++) if (!lay.Words[i].IsEmpty) lay.Words[i].Offset(dx, dy);
            if (!lay.TlArea.IsEmpty) { var t = lay.TlArea; t.Offset(dx, dy); lay.TlArea = t; }
        }

        // Where each character of the text lands, so it can be typed out one character at a time without the
        // lines re-wrapping as they grow.
        static RectangleF[] CharBoxes(string text, FontFamily family, FontStyle style, float size, RectangleF rect, StringFormat fmt)
        {
            var boxes = new RectangleF[text.Length];
            try
            {
                using (var font = new Font(family, size, style, GraphicsUnit.Pixel))
                using (var tmp = new Bitmap(1, 1))
                using (var g = Graphics.FromImage(tmp))
                using (var f = (StringFormat)fmt.Clone())
                {
                    for (int i = 0; i < text.Length; i += 32)
                    {
                        int n = Math.Min(32, text.Length - i);
                        f.SetMeasurableCharacterRanges(Enumerable.Range(i, n).Select(k => new CharacterRange(k, 1)).ToArray());
                        var regions = g.MeasureCharacterRanges(text, font, rect, f);
                        for (int k = 0; k < regions.Length; k++)
                        {
                            var b = regions[k].GetBounds(g);
                            // room for the outline, accents and descenders
                            boxes[i + k] = b.Width > 0 ? RectangleF.FromLTRB(b.Left - size * 0.12f, b.Top - size * 0.25f, b.Right + size * 0.12f, b.Bottom + size * 0.25f) : RectangleF.Empty;
                            regions[k].Dispose();
                        }
                    }
                }
            }
            catch { return new RectangleF[0]; }
            return boxes;
        }

        BoxLayout BuildLabel(AppSettings s, int width, int height, int gameHeight)
        {
            float scale = Math.Max(0.5f, gameHeight / 720f);
            // As big as the dialogue text, but never taller than the game's own box allows.
            float size = LabelSize(s, height, scale);
            var color = Colors[Math.Max(0, Math.Min(Colors.Length - 1, s.OverlayColor))];
            var lay = new BoxLayout { Width = width, Height = height, Radius = Math.Min(10 * scale, height / 2f), Label = true };
            using (var family = Family(s))
            using (var fmt = new StringFormat(StringFormat.GenericTypographic) { FormatFlags = StringFormatFlags.NoWrap })
            {
                var style = family.IsStyleAvailable(FontStyle.Bold) ? FontStyle.Bold : FontStyle.Regular;
                GraphicsPath path = null;
                float pad = Math.Max(4, height * 0.18f);
                for (int tries = 0; tries < 12; tries++)
                {
                    path?.Dispose();
                    path = new GraphicsPath();
                    path.AddString(translation, family, (int)style, size, new PointF(0, 0), fmt);
                    var b0 = path.GetBounds();
                    if (b0.Width <= width - pad * 2 || size <= 9) break;
                    size = Math.Max(9, size * (width - pad * 2) / Math.Max(1, b0.Width) * 0.97f);   // shrink to fit
                }
                var b = path.GetBounds();
                using (var m = new Matrix())
                {
                    m.Translate((width - b.Width) / 2f - b.X, (height - b.Height) / 2f - b.Y);
                    path.Transform(m);
                }
                lay.Size = size;
                lay.Items.Add(Tuple.Create(path, color, false));
            }
            return lay;
        }

        // One picture of the box at its current (possibly gliding) size, with the first `typed` characters shown.
        static Bitmap Compose(AppSettings s, BoxLayout lay, int width, int height, int typed)
        {
            var bmp = new Bitmap(Math.Max(1, width), Math.Max(1, height), PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(bmp))
            {
                PaintBox(g, s, width, height, Math.Min(lay.Radius, height / 2f), lay.Label ? 0.85 : 0);
                g.SetClip(new Rectangle(0, 0, width, height));   // while gliding the text keeps its place; the box crops it
                foreach (var it in lay.Items)
                {
                    if (it.Item3 && typed < lay.Chars.Length)
                    {
                        using (var shownChars = new Region(RectangleF.Empty))
                        {
                            for (int i = 0; i < typed && i < lay.Chars.Length; i++)
                                if (!lay.Chars[i].IsEmpty) shownChars.Union(lay.Chars[i]);
                            g.SetClip(shownChars, CombineMode.Intersect);
                            PaintText(g, s, it.Item1, it.Item2, SizeOf(lay, it.Item1));
                            g.SetClip(new Rectangle(0, 0, width, height));
                        }
                    }
                    else PaintText(g, s, it.Item1, it.Item2, SizeOf(lay, it.Item1));
                }
            }
            return bmp;
        }

        static float SizeOf(BoxLayout lay, GraphicsPath p) { float z; return lay.Sizes.TryGetValue(p, out z) ? z : lay.Size; }

        internal static void PaintBox(Graphics g, AppSettings s, int width, int height, float radius, double minOpacity = 0)
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            g.Clear(Color.Transparent);
            int a = (int)Math.Round(Clamp(Math.Max(minOpacity, s.OverlayBgOpacity), 0, 1) * 255);
            // With blur, Windows draws the blurred area with its own fixed (8 px) corners: match them.
            if (s.OverlayBlur) radius = 8f;
            if (a > 0 && width > 1 && height > 1)
                using (var box = RoundRect(new RectangleF(0.5f, 0.5f, width - 1, height - 1), radius))
                using (var fill = new SolidBrush(Color.FromArgb(a, 12, 10, 18)))
                    g.FillPath(fill, box);
        }

        internal static void PaintText(Graphics g, AppSettings s, GraphicsPath path, Color color, float size)
        {
            if (s.OverlayOutline)
                using (var pen = new Pen(Color.FromArgb(230, 0, 0, 0), Math.Max(2f, size / 7f)) { LineJoin = LineJoin.Round })
                    g.DrawPath(pen, path);
            using (var brush = new SolidBrush(color)) g.FillPath(brush, path);
        }

        internal static GraphicsPath RoundRect(RectangleF r, float radius)
        {
            var p = new GraphicsPath();
            radius = Math.Min(radius, Math.Min(r.Width, r.Height) / 2f);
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
            if (disposing) { follow.Dispose(); layout?.Dispose(); }
            base.Dispose(disposing);
        }
    }
}
