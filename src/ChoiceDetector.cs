using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Linq;
using System.Runtime.InteropServices;

namespace VNHook
{
    /// <summary>
    /// Finds a choice menu in a picture of the game: lines of text that sit above each other, centred on the same
    /// spot and the same height (each in its own box, usually). The dialogue's own place is left out. Works on any
    /// engine because it only looks at the picture: no OCR, nothing game specific.
    /// </summary>
    static class ChoiceDetector
    {
        public const int MaxOptions = 5;

        [DllImport("user32.dll")] static extern bool PrintWindow(IntPtr h, IntPtr dc, uint flags);
        [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h, out RECT r);
        [DllImport("user32.dll")] static extern bool GetClientRect(IntPtr h, out RECT r);
        [DllImport("user32.dll")] static extern bool ClientToScreen(IntPtr h, ref POINT p);
        [StructLayout(LayoutKind.Sequential)] struct RECT { public int Left, Top, Right, Bottom; }
        [StructLayout(LayoutKind.Sequential)] struct POINT { public int X, Y; }

        /// <summary>Takes a picture of the game window and looks for a choice menu in it.</summary>
        public static List<RectangleF> FindInWindow(IntPtr hwnd, params RectangleF?[] exclude)
        {
            RECT wr, cr;
            if (hwnd == IntPtr.Zero || !GetWindowRect(hwnd, out wr) || !GetClientRect(hwnd, out cr)) return new List<RectangleF>();
            int ww = wr.Right - wr.Left, wh = wr.Bottom - wr.Top;
            if (ww <= 0 || wh <= 0) return new List<RectangleF>();
            var p = new POINT();
            ClientToScreen(hwnd, ref p);
            using (var shot = new Bitmap(ww, wh, PixelFormat.Format32bppRgb))
            {
                using (var g = Graphics.FromImage(shot))
                {
                    IntPtr dc = g.GetHdc();
                    try { PrintWindow(hwnd, dc, 2 /* PW_RENDERFULLCONTENT */); }
                    finally { g.ReleaseHdc(dc); }
                }
                var client = new Rectangle(p.X - wr.Left, p.Y - wr.Top, cr.Right, cr.Bottom);
                client.Intersect(new Rectangle(0, 0, ww, wh));
                return Find(shot, client, exclude);
            }
        }

        /// <summary>
        /// The options, top to bottom, as rectangles in fractions (0-1) of <paramref name="client"/>; empty when there's no menu.
        /// <paramref name="exclude"/>: areas (fractions) where the dialogue and name are drawn.
        /// </summary>
        public static List<RectangleF> Find(Bitmap bmp, Rectangle client, params RectangleF?[] exclude)
        {
            var result = new List<RectangleF>();
            if (client.Width < 200 || client.Height < 150) return result;

            // 1. Brightness at about 640 pixels across.
            int W = Math.Min(640, client.Width), H = Math.Max(1, (int)Math.Round((double)client.Height * W / client.Width));
            var g = new byte[W * H];
            var data = bmp.LockBits(client, ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
            try
            {
                var line = new byte[client.Width * 4];
                var xs = new int[W];
                for (int i = 0; i < W; i++) xs[i] = Math.Min(client.Width - 1, (int)((i + 0.5) * client.Width / W)) * 4;
                for (int j = 0; j < H; j++)
                {
                    int y = Math.Min(client.Height - 1, (int)((j + 0.5) * client.Height / H));
                    Marshal.Copy(data.Scan0 + y * data.Stride, line, 0, line.Length);
                    for (int i = 0; i < W; i++) { int x = xs[i]; g[j * W + i] = (byte)((line[x] * 29 + line[x + 1] * 150 + line[x + 2] * 77) >> 8); }
                }
            }
            finally { bmp.UnlockBits(data); }

            // 2. Strokes: pixels much brighter or darker than their surroundings (text on a plain box).
            var integral = new long[(W + 1) * (H + 1)];
            for (int y = 0; y < H; y++)
            {
                long run = 0;
                for (int x = 0; x < W; x++) { run += g[y * W + x]; integral[(y + 1) * (W + 1) + x + 1] = integral[y * (W + 1) + x + 1] + run; }
            }
            const int R = 3;
            var stroke = new bool[W * H];
            for (int y = 0; y < H; y++)
            {
                int y0 = Math.Max(0, y - R), y1 = Math.Min(H, y + R + 1);
                for (int x = 0; x < W; x++)
                {
                    int x0 = Math.Max(0, x - R), x1 = Math.Min(W, x + R + 1);
                    long sum = integral[y1 * (W + 1) + x1] - integral[y0 * (W + 1) + x1] - integral[y1 * (W + 1) + x0] + integral[y0 * (W + 1) + x0];
                    int mean = (int)(sum / ((x1 - x0) * (y1 - y0)));
                    stroke[y * W + x] = Math.Abs(g[y * W + x] - mean) > 38;
                }
            }

            // 3. Cells of 4x4: text cells have some strokes, but not a solid mass of them (detailed artwork does).
            const int C = 4;
            int cw = W / C, ch = H / C;
            var text = new bool[cw * ch];
            for (int cy = 0; cy < ch; cy++)
                for (int cx = 0; cx < cw; cx++)
                {
                    int n = 0;
                    for (int j = 0; j < C; j++) for (int i = 0; i < C; i++) if (stroke[(cy * C + j) * W + cx * C + i]) n++;
                    text[cy * cw + cx] = n >= 2 && n <= 11;
                }

            // 4. Join the characters of a line: close small horizontal gaps.
            var joined = (bool[])text.Clone();
            const int Gap = 3;
            for (int cy = 0; cy < ch; cy++)
            {
                int last = -100;
                for (int cx = 0; cx < cw; cx++)
                {
                    if (!text[cy * cw + cx]) continue;
                    if (cx - last > 1 && cx - last <= Gap + 1) for (int k = last + 1; k < cx; k++) joined[cy * cw + k] = true;
                    last = cx;
                }
            }

            // 5. Connected blocks.
            var label = new int[cw * ch];
            var blocks = new List<Rectangle>();
            var fill = new List<int>();
            var stack = new Stack<int>();
            for (int i = 0; i < label.Length; i++)
            {
                if (!joined[i] || label[i] != 0) continue;
                int id = blocks.Count + 1, minX = int.MaxValue, minY = int.MaxValue, maxX = -1, maxY = -1, count = 0, textCount = 0;
                label[i] = id;
                stack.Push(i);
                while (stack.Count > 0)
                {
                    int k = stack.Pop(), x = k % cw, y = k / cw;
                    count++;
                    if (text[k]) textCount++;
                    if (x < minX) minX = x; if (x > maxX) maxX = x; if (y < minY) minY = y; if (y > maxY) maxY = y;
                    if (x > 0 && joined[k - 1] && label[k - 1] == 0) { label[k - 1] = id; stack.Push(k - 1); }
                    if (x < cw - 1 && joined[k + 1] && label[k + 1] == 0) { label[k + 1] = id; stack.Push(k + 1); }
                    if (y > 0 && joined[k - cw] && label[k - cw] == 0) { label[k - cw] = id; stack.Push(k - cw); }
                    if (y < ch - 1 && joined[k + cw] && label[k + cw] == 0) { label[k + cw] = id; stack.Push(k + cw); }
                }
                blocks.Add(Rectangle.FromLTRB(minX, minY, maxX + 1, maxY + 1));
                fill.Add(textCount);
            }

            // 6. Blocks shaped like one line of text.
            var lines = new List<RectangleF>();
            for (int b = 0; b < blocks.Count; b++)
            {
                var r = blocks[b];
                float hFrac = (float)r.Height / ch, wFrac = (float)r.Width / cw;
                if (hFrac < 0.028f || hFrac > 0.085f) continue;           // text height: ~3-8% of the window
                if (r.Width < r.Height * 4f || wFrac < 0.07f || wFrac > 0.8f) continue;   // a line of several characters, not a speck or a band
                if (fill[b] < r.Width * r.Height * 0.3f) continue;          // mostly text cells
                var f = new RectangleF((float)r.X / cw, (float)r.Y / ch, wFrac, hFrac);
                bool skip = false;
                foreach (var ex in exclude) if (ex != null && f.IntersectsWith(Inflate(ex.Value, 0.01f))) skip = true;
                if (!skip) lines.Add(f);
            }

            // 7. Options: 2-5 lines centred on the same spot, about the same height, stacked with even gaps.
            List<RectangleF> best = null;
            float bestScore = 0;
            foreach (var seed in lines)
            {
                float cx = seed.Left + seed.Width / 2;
                var group = lines.Where(l => Math.Abs(l.Left + l.Width / 2 - cx) <= 0.025f &&
                                             l.Height <= seed.Height * 1.4f && seed.Height <= l.Height * 1.4f)
                                 .OrderBy(l => l.Top).ToList();
                group = RemoveOverlaps(group);
                if (group.Count < 2) continue;
                if (group.Count > MaxOptions) group = group.Take(MaxOptions).ToList();
                var gaps = new List<float>();
                for (int i = 1; i < group.Count; i++) gaps.Add(group[i].Top - group[i - 1].Bottom);
                float minGap = gaps.Min(), maxGap = gaps.Max(), avgH = group.Average(l => l.Height);
                float mid = group.Average(l => l.Left + l.Width / 2);
                if (Math.Abs(mid - 0.5f) > 0.1f) continue;                    // menus sit in the middle of the window
                if (group.Max(l => l.Width) < 0.12f) continue;                // at least one option of some length
                if (minGap < avgH * 0.3f || maxGap > avgH * 6f) continue;      // boxes have space between them
                if (maxGap > minGap * 1.8f + avgH * 0.4f) continue;           // evenly spaced
                float centre = Math.Abs(cx - 0.5f);
                float score = group.Count * 10 - centre * 20 + (float)group.Average(l => l.Width) * 5;
                if (score > bestScore) { bestScore = score; best = group; }
            }
            if (best != null) result.AddRange(best);
            return result;
        }

        static List<RectangleF> RemoveOverlaps(List<RectangleF> sorted)
        {
            var outList = new List<RectangleF>();
            foreach (var r in sorted)
                if (outList.Count == 0 || r.Top >= outList[outList.Count - 1].Bottom) outList.Add(r);
            return outList;
        }

        static RectangleF Inflate(RectangleF r, float by) => new RectangleF(r.X - by, r.Y - by, r.Width + by * 2, r.Height + by * 2);
    }
}
