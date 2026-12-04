using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace VNHook
{
    /// <summary>
    /// The word card shown over the game when the mouse is on a word of the overlay box ("Apply to game" on the
    /// Learning page): reading, word type, dictionary form and meaning, drawn in the overlay box's own style (its
    /// colour, background, blur and outline). Click-through like the box; never takes the focus from the game.
    /// </summary>
    sealed class WordCard : Form
    {
        [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
        static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);
        const uint SWP_NOSIZE = 0x1, SWP_NOMOVE = 0x2, SWP_NOACTIVATE = 0x10;

        readonly Func<AppSettings> settings;
        readonly Timer fade = new Timer { Interval = 15 };
        Bitmap frame;
        Rectangle bounds;
        DateTime fadeStart;
        bool blurOn, blurSet;
        string shownKey = "";

        public WordCard(Func<AppSettings> settings)
        {
            this.settings = settings;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            Text = "VN Hook Translator — word";
            fade.Tick += (s, e) => Fade();
        }

        protected override bool ShowWithoutActivation => true;

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= 0x80000 /* LAYERED */ | 0x20 /* TRANSPARENT */ | 0x80 /* TOOLWINDOW */ | 0x08000000 /* NOACTIVATE */ | 0x8 /* TOPMOST */;
                return cp;
            }
        }

        /// <summary>Testing: saves the card as drawn to a PNG file.</summary>
        public bool SaveFrame(string path)
        {
            if (frame == null || !Visible) return false;
            frame.Save(path, ImageFormat.Png);
            return true;
        }

        public void HideCard()
        {
            fade.Stop();
            shownKey = "";
            if (Visible) Hide();
        }

        /// <summary>Shows the card for a word. <paramref name="meaning"/> or <paramref name="note"/> (waiting, no AI…) may be null.</summary>
        public void ShowWord(LearnWord w, string meaning, string note, Rectangle word, Rectangle game)
        {
            var s = settings();
            string key = string.Join("\u0001", w.Text, w.Reading, w.Pos, meaning, note, word, game, s.OverlayFontSize, s.OverlayColor,
                                     s.OverlayBgOpacity, s.OverlayBlur, s.OverlayOutline, s.OverlayFont);
            if (key == shownKey && Visible) return;
            bool wasShown = Visible && shownKey.Length > 0;
            shownKey = key;

            frame?.Dispose();
            frame = Draw(s, w, meaning, note, game.Height, Math.Max(200, game.Width * 0.42f));

            // Above the word (the dialogue box is usually at the bottom of the game, and the translation is under the
            // Japanese); below it when there's no room above. Always inside the game window and the screen.
            var screen = Screen.FromRectangle(game).WorkingArea;
            var area = Rectangle.Intersect(game, screen);
            if (area.IsEmpty) area = screen;
            int gap = Math.Max(6, (int)(game.Height * 0.008f));
            int x = word.Left + word.Width / 2 - frame.Width / 2;
            x = Math.Max(area.Left + 4, Math.Min(area.Right - frame.Width - 4, x));
            int y = word.Top - gap - frame.Height;
            if (y < area.Top + 4)
            {
                y = word.Bottom + gap;
                if (y + frame.Height > area.Bottom - 4) y = Math.Max(area.Top + 4, area.Bottom - 4 - frame.Height);
            }
            bounds = new Rectangle(x, y, frame.Width, frame.Height);

            if (!blurSet || s.OverlayBlur != blurOn)
            {
                blurOn = s.OverlayBlur;
                blurSet = true;
                TextOverlay.ApplyBlur(Handle, blurOn);
            }
            if (wasShown)
            {
                TextOverlay.PresentLayered(Handle, frame, bounds, 255);
                return;
            }
            fadeStart = DateTime.Now;
            TextOverlay.PresentLayered(Handle, frame, bounds, 0);
            if (!Visible) Show();
            SetWindowPos(Handle, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
            fade.Start();
        }

        void Fade()
        {
            if (frame == null || !Visible) { fade.Stop(); return; }
            double t = Math.Min(1, (DateTime.Now - fadeStart).TotalMilliseconds / 120);
            TextOverlay.PresentLayered(Handle, frame, bounds, (byte)Math.Round(255 * (1 - Math.Pow(1 - t, 2))));
            if (t >= 1) fade.Stop();
        }

        static double Clamp(double v, double lo, double hi) => v < lo ? lo : v > hi ? hi : v;

        // Drawn once per word: the box (the overlay's own style) and its lines of text.
        static Bitmap Draw(AppSettings s, LearnWord w, string meaning, string note, int gameHeight, float maxWidth)
        {
            float scale = Math.Max(0.5f, gameHeight / 720f);
            float size = (float)Clamp(s.OverlayFontSize, 8, 96) * scale;
            float pad = Math.Max(10, size * 0.6f);
            var color = TextOverlay.Colors[Math.Max(0, Math.Min(TextOverlay.Colors.Length - 1, s.OverlayColor))];
            var dim = Color.FromArgb(206, 202, 220);
            var accent = Color.FromArgb(212, 202, 255);
            var items = new List<Tuple<GraphicsPath, Color, float, bool>>();   // path, colour, text size, outlined
            float y = pad, right = 0;
            var fmt = new StringFormat(StringFormat.GenericTypographic) { FormatFlags = StringFormatFlags.NoWrap };
            var wrap = new StringFormat(StringFormat.GenericTypographic);
            using (var jp = TextOverlay.JpFamily(s))
            using (fmt)
            using (wrap)
            {
                var bold = jp.IsStyleAvailable(FontStyle.Bold) ? FontStyle.Bold : FontStyle.Regular;
                Func<string, float, float, float, FontStyle, Color, RectangleF> add = (text, sz, px, py, style, col) =>
                {
                    var p = new GraphicsPath();
                    p.AddString(text, jp, (int)style, sz, new PointF(px, py), fmt);
                    items.Add(Tuple.Create(p, col, sz, true));
                    var b = p.GetBounds();
                    right = Math.Max(right, b.Right);
                    return b;
                };

                // the word, and its reading after it
                float big = size * 1.05f;
                var wb = add(w.Text, big, pad, y, bold, color);
                if (w.Reading.Length > 0) add(w.Reading, size * 0.6f, wb.Right + size * 0.4f, y + big * 0.42f, bold, accent);
                y += big * 1.32f;

                // word type, with its colour
                float small = size * 0.52f;
                if (w.Pos.Length > 0)
                {
                    float sq = small * 0.62f;
                    var dot = TextOverlay.RoundRect(new RectangleF(pad, y + small * 0.34f, sq, sq), sq * 0.3f);
                    items.Add(Tuple.Create(dot, TextOverlay.KindColor(w.Kind, dim), 0f, false));
                    add(w.Pos, small, pad + sq + small * 0.45f, y, FontStyle.Regular, dim);
                    y += small * 1.45f;
                }
                string form = string.Join(" · ", new[] { w.Form, w.Type }).Trim(' ', '·');
                if (form.Length > 0) { add(form, small * 0.94f, pad, y, FontStyle.Regular, Color.FromArgb(170, 166, 190)); y += small * 1.4f; }
                if (w.Base.Length > 0)
                {
                    var lb = add("Dictionary form", small * 0.94f, pad, y + small * 0.05f, FontStyle.Regular, Color.FromArgb(170, 166, 190));
                    var bb = add(w.Base, small * 1.08f, lb.Right + small * 0.5f, y - small * 0.05f, bold, color);
                    if (w.BaseReading.Length > 0) add(w.BaseReading, small, bb.Right + small * 0.5f, y, FontStyle.Regular, accent);
                    y += small * 1.45f;
                }

                // what it means here (or why that isn't known yet)
                string text = meaning ?? note;
                float lineY = 0;
                if (!string.IsNullOrEmpty(text))
                {
                    y += small * 0.45f;
                    lineY = y;
                    y += small * 0.75f;
                    bool isMeaning = meaning != null;
                    float msz = isMeaning ? size * 0.7f : small;
                    float textW = Math.Max(right - pad, Math.Min(maxWidth - pad * 2, size * 14));
                    var p = new GraphicsPath();
                    p.AddString(text, jp, (int)(isMeaning ? bold : FontStyle.Regular), msz, new RectangleF(pad, y, textW, 100000), wrap);
                    items.Add(Tuple.Create(p, isMeaning ? color : dim, msz, true));
                    var b = p.GetBounds();
                    right = Math.Max(right, b.Right);
                    y = (b.Height > 0 ? b.Bottom : y + msz) + small * 0.2f;
                }

                int width = (int)Math.Ceiling(Math.Min(maxWidth, Math.Max(right + pad, size * 7)));
                int height = (int)Math.Ceiling(y + pad * 0.85f);
                var bmp = new Bitmap(width, height, PixelFormat.Format32bppArgb);
                using (var g = Graphics.FromImage(bmp))
                {
                    // the box's own background, a little more solid when it's very see-through so the card stays readable
                    TextOverlay.PaintBox(g, s, width, height, Math.Min(12 * scale, 30), s.OverlayBlur ? 0.3 : 0.6);
                    if (lineY > 0)
                        using (var line = new SolidBrush(Color.FromArgb(60, 255, 255, 255)))
                            g.FillRectangle(line, pad, lineY, width - pad * 2, Math.Max(1, scale));
                    foreach (var it in items)
                    {
                        if (it.Item4) TextOverlay.PaintText(g, s, it.Item1, it.Item2, it.Item3);
                        else using (var b = new SolidBrush(it.Item2)) g.FillPath(b, it.Item1);
                        it.Item1.Dispose();
                    }
                }
                return bmp;
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) { fade.Dispose(); frame?.Dispose(); }
            base.Dispose(disposing);
        }
    }
}
