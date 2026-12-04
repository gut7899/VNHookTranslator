using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Threading;

namespace VNHook
{
    /// <summary>
    /// Finds where the game draws its dialogue, so the overlay can sit right on top of the game's own text box.
    /// It looks at the game window a few times a second and learns which parts of the picture change whenever
    /// a new line arrives (the text) but stay still the rest of the time (backgrounds, menus, animations).
    /// Works with any engine: no OCR, no knowledge of the game.
    /// </summary>
    sealed class TextBoxFinder : IDisposable
    {
        [DllImport("user32.dll")] static extern bool PrintWindow(IntPtr h, IntPtr dc, uint flags);
        [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h, out RECT r);
        [DllImport("user32.dll")] static extern bool GetClientRect(IntPtr h, out RECT r);
        [DllImport("user32.dll")] static extern bool ClientToScreen(IntPtr h, ref POINT p);
        [DllImport("user32.dll")] static extern bool IsWindow(IntPtr h);
        [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
        [DllImport("user32.dll")] static extern bool IsIconic(IntPtr h);
        [StructLayout(LayoutKind.Sequential)] struct RECT { public int Left, Top, Right, Bottom; }
        [StructLayout(LayoutKind.Sequential)] struct POINT { public int X, Y; }

        const int Cols = 64;                  // cells across the game window
        const int Sub = 8;                    // brightness samples per cell, each way
        const double Before = 1.0;            // a line's text may change the picture from this long before the line arrives…
        const double After = 1.6;             // …until this long after it (typing effect, fades)
        const double MinGap = 0.5;            // lines closer than this (e.g. the name and the dialogue) count as one
        const int NeedLines = 5;              // lines to watch before the first guess
        const float CellChanged = 5f;         // mean brightness difference (0-255) for a cell to count as changed
        const float Tau = 0.3f;               // a cell belongs to the text box if it changes with at least ~30% of lines

        sealed class Pair { public double T0, T1; public bool[] Changed; public bool Classified; }

        readonly object sync = new object();
        readonly List<Pair> pairs = new List<Pair>();
        readonly List<double> pendingLines = new List<double>(), doneLines = new List<double>();
        readonly Stopwatch clock = Stopwatch.StartNew();
        int rows;
        byte[] prevLum;
        double prevTime;
        float[] lineHits, baseHits;
        float lineN, baseN;
        int linesSeen;
        double lastLine = -10;

        RectangleF? found, candidate, foundName, nameCandidate;
        float foundQuality, guessQuality;
        int candidateVotes;
        string status = "";

        Thread worker;
        volatile bool running;
        readonly AutoResetEvent wake = new AutoResetEvent(false);
        Func<IntPtr> target;
        IntPtr lastTarget;
        Bitmap shot;

        /// <summary>Raised (on a worker thread) when <see cref="Found"/> or <see cref="Status"/> changes.</summary>
        public event Action Changed;

        /// <summary>Where the game's text is, as fractions (0-1) of the game window's client area; null until found.</summary>
        public RectangleF? Found { get { lock (sync) return found; } }

        public string Status { get { lock (sync) return status; } }

        /// <summary>The game's name box (just above the text), as fractions of the client area; null if there's none or not found yet.</summary>
        public RectangleF? FoundName { get { lock (sync) return foundName; } }

        /// <summary>Where the current line's text actually is (it grows while the game types it out); null until measured.</summary>
        public RectangleF? CurrentText { get { lock (sync) return textVisible ? currentText : null; } }

        /// <summary>False while the game shows no dialogue where its text usually is (a choice menu, a full-screen picture…).</summary>
        public bool TextVisible { get { lock (sync) return textVisible; } }

        /// <summary>The options of a choice menu on screen, top to bottom (fractions of the client area); empty when there's none.</summary>
        public RectangleF[] Options { get { lock (sync) return options; } }

        RectangleF? currentText, accumText;
        bool textVisible = true;
        int textMissing, measuredOk;

        /// <summary>
        /// True while the game shows no dialogue where its text usually is (only once measuring the text has proven to
        /// work for this game, so a game whose text can't be measured never loses its box).
        /// </summary>
        public bool GameTextHidden { get { lock (sync) return found != null && measuredOk >= 5 && !textVisible; } }
        double lineStart = -10, lastChoiceCheck = -10;
        RectangleF[] options = new RectangleF[0];

        public TextBoxFinder() { status = Learning(0); }

        double Now => clock.Elapsed.TotalSeconds;

        static string Learning(int seen) =>
            "Watching the game to find its text box — advance " + Math.Max(1, NeedLines - seen) + " more line" + (NeedLines - seen == 1 ? "" : "s") + "…";

        // ------------------------------------------------------------------ public API

        public void Start(Func<IntPtr> target)
        {
            this.target = target;
            if (running) return;
            running = true;
            worker = new Thread(Loop) { IsBackground = true, Name = "Text box finder", Priority = ThreadPriority.BelowNormal };
            worker.Start();
        }

        public void Stop()
        {
            running = false;
            wake.Set();
        }

        /// <summary>Forget what was learned and learn again from the next lines (and, with forgetBox, where the box was).</summary>
        public void Reset(bool forgetBox = true)
        {
            lock (sync)
            {
                pairs.Clear(); pendingLines.Clear(); doneLines.Clear();
                prevLum = null; lineHits = baseHits = null; lineN = baseN = 0; linesSeen = 0;
                candidate = null; candidateVotes = 0;
                nameCandidate = null;
                accumText = null; currentText = null; textVisible = true;
                if (forgetBox) { found = null; foundName = null; status = Learning(0); }
            }
            Changed?.Invoke();
        }

        /// <summary>Starts from the text box found in an earlier session (it keeps checking and moves it if needed).</summary>
        public void Seed(RectangleF area, RectangleF? nameBox = null)
        {
            lock (sync)
            {
                found = area;
                foundName = nameBox;
                foundQuality = 0.5f;
                status = "Using the text box found last time — it keeps checking as you read.";
            }
        }

        /// <summary>A new line of game text just arrived. Thread-safe.</summary>
        public void NoteLine() => NoteLine(Now);

        int lineRows = 3;

        /// <summary>A new line arrived, with its text: how many rows it can take on screen is known from it.</summary>
        public void NoteLine(string text)
        {
            text = (text ?? "").Replace("\r", "");
            var parts = text.Split('\n');
            int rowsInText = Math.Max(1, parts.Length);
            // A long row may still be wrapped by the game itself: allow one more.
            bool longRow = false;
            foreach (var p in parts) if (p.Length > 26) longRow = true;
            lock (sync) lineRows = Math.Min(6, rowsInText + (longRow ? 1 : 0));
            NoteLine(Now);
        }

        public void NoteLine(double t)
        {
            bool hadOptions;
            lock (sync)
            {
                if (t - lastLine < MinGap) return;
                lastLine = t;
                pendingLines.Add(t);
                lineStart = t;
                accumText = null;
                textMissing = 0;
                textVisible = true;
                hadOptions = options.Length > 0;
                options = new RectangleF[0];   // a new line means the menu (if any) is gone
            }
            if (hadOptions) Changed?.Invoke();
            wake.Set(); // look right away: the picture just before the new text shows is useful too
        }

        /// <summary>Looks for a choice menu right now (automation asks when the game stops giving lines).</summary>
        public RectangleF[] FindOptionsNow()
        {
            lastChoiceCheck = -10;
            wake.Set();
            Thread.Sleep(400);
            return Options;
        }

        public void Dispose()
        {
            Stop();
            try { worker?.Join(1000); } catch { }
            shot?.Dispose();
        }

        // ------------------------------------------------------------------ capture loop

        void Loop()
        {
            while (running)
            {
                try { CaptureOnce(); }
                catch { lock (sync) prevLum = null; }
                double since;
                lock (sync) since = Now - lastLine;
                // Quick looks while a line is appearing, slow ones otherwise (they only teach what changes by itself).
                wake.WaitOne(since < After + 0.3 ? 180 : 500);
            }
        }

        void CaptureOnce()
        {
            IntPtr h = target == null ? IntPtr.Zero : target();
            if (h != lastTarget)
            {
                // The game restarted (new window): learn again, but keep the box where it was meanwhile.
                if (lastTarget != IntPtr.Zero && h != IntPtr.Zero) Reset(false);
                if (h != IntPtr.Zero) lastTarget = h;
            }
            if (h == IntPtr.Zero || !IsWindow(h) || !IsWindowVisible(h) || IsIconic(h) || Win32.IsCtrlDown())
            {
                // Skipping with Ctrl changes the text with no lines arriving: that would teach the wrong thing.
                lock (sync) prevLum = null;
                return;
            }
            RECT wr, cr;
            if (!GetWindowRect(h, out wr) || !GetClientRect(h, out cr)) return;
            int ww = wr.Right - wr.Left, wh = wr.Bottom - wr.Top;
            if (ww <= 0 || wh <= 0 || cr.Right < 64 || cr.Bottom < 64) return;
            var p = new POINT();
            ClientToScreen(h, ref p);

            if (shot == null || shot.Width != ww || shot.Height != wh)
            {
                shot?.Dispose();
                shot = new Bitmap(ww, wh, PixelFormat.Format32bppRgb);
            }
            bool ok;
            using (var g = Graphics.FromImage(shot))
            {
                IntPtr dc = g.GetHdc();
                try { ok = PrintWindow(h, dc, 2 /* PW_RENDERFULLCONTENT */); }
                finally { g.ReleaseHdc(dc); }
            }
            if (!ok) { lock (sync) prevLum = null; return; }
            var client = new Rectangle(p.X - wr.Left, p.Y - wr.Top, cr.Right, cr.Bottom);
            client.Intersect(new Rectangle(0, 0, ww, wh));
            double now = Now;
            Feed(now, shot, client);

            // A choice menu shows up when the game stops giving lines: look for one now and then meanwhile.
            double quiet, checkedAgo;
            RectangleF? f, fn;
            lock (sync) { quiet = now - lastLine; checkedAgo = now - lastChoiceCheck; f = found; fn = foundName; }
            if (quiet > 1.2 && checkedAgo > 0.9)
            {
                lastChoiceCheck = now;
                var opts = ChoiceDetector.Find(shot, client, f, fn).ToArray();
                bool changed;
                lock (sync)
                {
                    changed = !SameOptions(opts, options);
                    if (changed) options = opts;
                }
                if (changed) Changed?.Invoke();
            }
        }

        static bool SameOptions(RectangleF[] a, RectangleF[] b)
        {
            if (a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++)
                if (Math.Abs(a[i].Top - b[i].Top) > 0.02f || Math.Abs(a[i].Left - b[i].Left) > 0.03f || Math.Abs(a[i].Width - b[i].Width) > 0.05f) return false;
            return true;
        }

        // ------------------------------------------------------------------ learning

        /// <summary>Adds one picture of the game (the client area of <paramref name="bmp"/>) taken at time <paramref name="t"/>.</summary>
        public void Feed(double t, Bitmap bmp, Rectangle client)
        {
            if (client.Width < 64 || client.Height < 64) return;
            int r = Math.Max(12, Math.Min(64, (int)Math.Round(Cols * (double)client.Height / client.Width)));
            byte[] lum = Sample(bmp, client, r);
            bool notify = false;
            lock (sync)
            {
                if (r != rows) { rows = r; prevLum = null; lineHits = baseHits = null; lineN = baseN = 0; pairs.Clear(); }
                if (lineHits == null) { lineHits = new float[Cols * rows]; baseHits = new float[Cols * rows]; }
                if (prevLum != null && prevLum.Length == lum.Length)
                    pairs.Add(new Pair { T0 = prevTime, T1 = t, Changed = Diff(prevLum, lum, rows) });
                prevLum = lum;
                prevTime = t;
                notify = Process(t);
                if (found != null) TrackText(t, MeasureText(lum, r, found.Value, lineRows));
            }
            if (notify) Changed?.Invoke();
        }

        // The current line's text: everything seen since the line started (the game may still be typing it out).
        void TrackText(double t, RectangleF? m)
        {
            if (m != null)
            {
                if (measuredOk < 1000) measuredOk++;
                textMissing = 0;
                textVisible = true;
                if (t >= lineStart + 0.1) accumText = accumText == null ? m : RectangleF.Union(accumText.Value, m.Value);
            }
            else if (++textMissing >= 3 && t >= lineStart + 1.0) textVisible = false;
            if (accumText != null && t >= lineStart + 0.35) currentText = accumText;
            if (!string.IsNullOrEmpty(DumpPath))
                try { System.IO.File.AppendAllText(DumpPath, "T " + (t - lineStart).ToString("0.00") + " " + (m == null ? "none" : m.Value.ToString()) + " visible=" + textVisible + " missing=" + textMissing + " options=" + options.Length + "\r\n"); } catch { }
        }

        // Where the current line's text is drawn: the game's text colour (very bright or very dark strokes against
        // what's around them) in runs along a row, starting at the dialogue area and continuing row after row.
        static RectangleF? MeasureText(byte[] lum, int rows, RectangleF area, int maxRows = 3)
        {
            int sw = Cols * Sub, sh = rows * Sub;
            float right = Math.Min(1f, Math.Max(area.Right, 1f - area.Left) + 0.02f);
            // The text starts where the area does (lines are left-aligned); it may reach further right and further
            // down (long lines, an extra row) than the lines seen so far.
            int x0 = Math.Max(0, (int)((area.Left - 0.012f) * sw)), x1 = Math.Min(sw, (int)(right * sw));
            int y0 = Math.Max(0, (int)((area.Top - 0.6f / rows) * sh)), y1 = Math.Min(sh, (int)((area.Bottom + 2.5f / rows) * sh));
            int w = x1 - x0, h = y1 - y0;
            if (w < 16 || h < 8) return null;
            var integral = new int[(w + 1) * (h + 1)];
            for (int y = 0; y < h; y++)
            {
                int run = 0;
                for (int x = 0; x < w; x++) { run += lum[(y0 + y) * sw + x0 + x]; integral[(y + 1) * (w + 1) + x + 1] = integral[y * (w + 1) + x + 1] + run; }
            }
            const int R = 3, C = 4;
            int cw = w / C, ch = h / C;
            var bright = new byte[cw * ch];
            var dark = new byte[cw * ch];
            int brightAll = 0, darkAll = 0;
            for (int cy = 0; cy < ch; cy++)
                for (int cx = 0; cx < cw; cx++)
                {
                    int nb = 0, nd = 0;
                    for (int j = 0; j < C; j++)
                        for (int i = 0; i < C; i++)
                        {
                            int x = cx * C + i, y = cy * C + j;
                            int ax = Math.Max(0, x - R), bx = Math.Min(w, x + R + 1), ay = Math.Max(0, y - R), by = Math.Min(h, y + R + 1);
                            int sum = integral[by * (w + 1) + bx] - integral[ay * (w + 1) + bx] - integral[by * (w + 1) + ax] + integral[ay * (w + 1) + ax];
                            int mean = sum / ((bx - ax) * (by - ay));
                            int v = lum[(y0 + y) * sw + x0 + x];
                            if (v - mean > 40 && v >= 170) nb++;
                            else if (mean - v > 40 && v <= 85) nd++;
                        }
                    bright[cy * cw + cx] = (byte)nb;
                    dark[cy * cw + cx] = (byte)nd;
                    brightAll += nb; darkAll += nd;
                }
            var ink = brightAll >= darkAll ? bright : dark;   // light text on a dark box, or the other way round

            // Runs of text cells along each cell row (small gaps joined). A line of dialogue starts at the left of the
            // text area, so only a run starting near there counts, with the runs that carry straight on from it: a
            // bright, busy picture further along the box (a character's frills, a sparkle) is not text.
            int leftLimit = (int)((0.012f + 0.06f) * sw / C), maxGap = Math.Max(3, (int)(0.04f * sw / C));
            var rowMin = new int[ch];
            var rowMax = new int[ch];
            for (int cy = 0; cy < ch; cy++)
            {
                rowMin[cy] = int.MaxValue; rowMax[cy] = -1;
                int start = -1, last = -10;
                for (int cx = 0; cx <= cw; cx++)
                {
                    bool on = cx < cw && ink[cy * cw + cx] >= 2;
                    if (on && start < 0) start = cx;
                    if (on) last = cx;
                    if (start >= 0 && (cx == cw || (!on && cx - last > 2)))
                    {
                        if (last - start + 1 >= 4)
                        {
                            if (rowMax[cy] < 0) { if (start <= leftLimit) { rowMin[cy] = start; rowMax[cy] = last; } }
                            else if (start - rowMax[cy] <= maxGap) rowMax[cy] = last;
                        }
                        start = -1;
                    }
                }
            }
            // The text: rows of glyphs ("bands" of cell rows with runs). The first band is the first row of text; the
            // next bands count only while the line has that many rows and they follow at about a line's distance, so
            // a menu bar or the box's decorations further down don't count.
            int top = -1, bottom = -1, minX = int.MaxValue, maxX = -1, bands = 0, bandHeight = 1;
            for (int cy = 0; cy < ch; cy++)
            {
                if (rowMax[cy] < 0) continue;
                bool newBand = top < 0 || cy - bottom > 1;
                if (newBand)
                {
                    if (top >= 0 && (bands >= maxRows || cy - bottom - 1 > Math.Max(1, bandHeight))) break;
                    bands++;
                    if (top < 0) top = cy;
                }
                bottom = cy;
                if (bands == 1) bandHeight = bottom - top + 1;
                minX = Math.Min(minX, rowMin[cy]); maxX = Math.Max(maxX, rowMax[cy]);
            }
            if (top < 0) return null;
            // Thin strokes at the very top or bottom (「, ー, dots) don't make runs: take in the rows touching the text.
            Func<int, bool> inkRow = cy =>
            {
                if (cy < 0 || cy >= ch) return false;
                for (int cx = minX; cx <= maxX; cx++) if (ink[cy * cw + cx] >= 1) return true;
                return false;
            };
            if (inkRow(top - 1)) top--;
            if (inkRow(bottom + 1)) bottom++;
            return new RectangleF((float)(x0 + minX * C) / sw, (float)(y0 + top * C) / sh,
                                  (float)((maxX - minX + 1) * C) / sw, (float)((bottom - top + 1) * C) / sh);
        }

        static byte[] Sample(Bitmap bmp, Rectangle client, int rows)
        {
            int sw = Cols * Sub, sh = rows * Sub;
            var lum = new byte[sw * sh];
            var data = bmp.LockBits(client, ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
            try
            {
                int stride = data.Stride;
                var xs = new int[sw];
                for (int i = 0; i < sw; i++) xs[i] = Math.Min(client.Width - 1, (int)((i + 0.5) * client.Width / sw)) * 4;
                var line = new byte[client.Width * 4];
                for (int j = 0; j < sh; j++)
                {
                    int y = Math.Min(client.Height - 1, (int)((j + 0.5) * client.Height / sh));
                    Marshal.Copy(data.Scan0 + y * stride, line, 0, line.Length);
                    int o = j * sw;
                    for (int i = 0; i < sw; i++)
                    {
                        int x = xs[i];
                        lum[o + i] = (byte)((line[x] * 29 + line[x + 1] * 150 + line[x + 2] * 77) >> 8);
                    }
                }
            }
            finally { bmp.UnlockBits(data); }
            return lum;
        }

        static bool[] Diff(byte[] a, byte[] b, int rows)
        {
            int sw = Cols * Sub;
            var changed = new bool[Cols * rows];
            for (int cy = 0; cy < rows; cy++)
                for (int cx = 0; cx < Cols; cx++)
                {
                    int sum = 0;
                    for (int j = 0; j < Sub; j++)
                    {
                        int o = (cy * Sub + j) * sw + cx * Sub;
                        for (int i = 0; i < Sub; i++) sum += Math.Abs(a[o + i] - b[o + i]);
                    }
                    changed[cy * Cols + cx] = sum > CellChanged * Sub * Sub;
                }
            return changed;
        }

        bool InLineWindow(Pair p)
        {
            foreach (var e in pendingLines) if (p.T1 > e - Before && p.T0 < e + After) return true;
            foreach (var e in doneLines) if (p.T1 > e - Before && p.T0 < e + After) return true;
            return false;
        }

        // Called with the lock held. Returns true when Found/Status changed.
        bool Process(double now)
        {
            bool learned = false;
            int n = Cols * rows;

            // Lines whose time window has passed: which cells changed around them?
            for (int k = pendingLines.Count - 1; k >= 0; k--)
            {
                double e = pendingLines[k];
                if (e + After > now) continue;
                bool any = false;
                var mask = new bool[n];
                foreach (var p in pairs)
                {
                    if (!(p.T1 > e - Before && p.T0 < e + After)) continue;
                    any = true;
                    for (int i = 0; i < n; i++) if (p.Changed[i]) mask[i] = true;
                }
                pendingLines.RemoveAt(k);
                doneLines.Add(e);
                if (!any) continue;  // no pictures around this line (window hidden, Ctrl held…)
                int changedCells = 0;
                for (int i = 0; i < n; i++) if (mask[i]) changedCells++;
                if (changedCells > n * 0.35) continue;   // a new scene or picture: says nothing about where the text is
                for (int i = 0; i < n; i++) lineHits[i] = lineHits[i] * 0.97f + (mask[i] ? 1 : 0);
                lineN = lineN * 0.97f + 1;
                linesSeen++;
                learned = true;
            }

            // Pictures far enough from every line: what changes on its own (animations, blinking cursors…)?
            foreach (var p in pairs)
            {
                if (p.Classified || p.T1 > now - Before) continue;
                p.Classified = true;
                if (InLineWindow(p)) continue;
                int moved = 0;
                for (int i = 0; i < n; i++) if (p.Changed[i]) moved++;
                if (moved > n * 0.35) continue;          // a scene change or fade
                for (int i = 0; i < n; i++) baseHits[i] = baseHits[i] * 0.995f + (p.Changed[i] ? 1 : 0);
                baseN = baseN * 0.995f + 1;
            }

            double keep = now - (Before + After + 3);
            pairs.RemoveAll(p => p.T1 < keep);
            doneLines.RemoveAll(e => e < keep);

            if (!learned) return false;
            string before = status;
            var oldFound = found;
            var oldName = foundName;
            Evaluate();
            return before != status || !Equals(oldFound, found) || !Equals(oldName, foundName);
        }

        void Evaluate()
        {
            if (linesSeen < NeedLines) { if (found == null) status = Learning(linesSeen); return; }
            // Without a few pictures between lines it can't tell text from animations yet, unless lines come very fast.
            if (baseN < 3 && linesSeen < NeedLines * 2) return;
            int n = Cols * rows;
            var score = new float[n];
            bool useBase = baseN >= 3;
            for (int i = 0; i < n; i++)
            {
                float rl = lineHits[i] / lineN;
                float rb = useBase ? baseHits[i] / baseN : 0;
                score[i] = rl - 1.5f * rb;
            }

            var best = BestRectangle(score, rows, Tau);
            RectangleF? guess = null, nameGuess = null;
            if (best.Width > 0)
            {
                float peak = 0;
                for (int y = best.Top; y < best.Bottom; y++)
                    for (int x = best.Left; x < best.Right; x++) peak = Math.Max(peak, score[y * Cols + x]);
                if (peak >= 0.85f)
                {
                    best = SharpLeft(TrimTall(Extend(best, score, rows), score, rows), score);
                    // A dialogue area is never most of the window: a huge block means it hasn't seen enough yet.
                    if (best.Height <= rows * 0.22f && best.Width >= Cols * 0.12f)
                    {
                        float q = 0;
                        for (int y = best.Top; y < best.Bottom; y++)
                            for (int x = best.Left; x < best.Right; x++) q += Math.Max(0, score[y * Cols + x]);
                        guessQuality = q / (best.Width * best.Height);   // how clearly this block changes with the lines
                        guess = new RectangleF((float)best.X / Cols, (float)best.Y / rows, (float)best.Width / Cols, (float)best.Height / rows);
                        var nb = NameBox(score, rows, best);
                        nameGuess = nb.Width == 0 ? (RectangleF?)null
                            : new RectangleF((float)nb.X / Cols, (float)nb.Y / rows, (float)nb.Width / Cols, (float)nb.Height / rows);
                    }
                }
            }

            if (guess == null)
            {
                candidate = null; candidateVotes = 0;
                if (found == null) status = "Still looking for the game's text box — keep reading (the box stays where you put it until then).";
                return;
            }
            // Only move the box when two guesses in a row agree, so it doesn't jump around.
            if (candidate != null && Overlap(candidate.Value, guess.Value) >= 0.8f) candidateVotes++;
            else { candidate = guess; candidateVotes = 1; }
            candidate = guess;
            float quality = guessQuality;
            if (candidateVotes >= 2 && (found == null || (Moved(found.Value, guess.Value) && quality >= foundQuality * 0.8f)))
            {
                found = guess;
                foundQuality = quality;
            }
            if (candidateVotes >= 2 && found != null)
            {
                // The name box: kept once seen twice in a row in about the same place.
                if (nameGuess != null && nameCandidate != null && Overlap(nameCandidate.Value, nameGuess.Value) >= 0.6f) foundName = nameGuess;
                nameCandidate = nameGuess;
            }
            Dump(score, guess);
            if (DumpPath != null && DumpPath.Length > 0) try { System.IO.File.AppendAllText(DumpPath, "name " + (nameGuess == null ? "-" : nameGuess.Value.ToString()) + " foundName " + (foundName == null ? "-" : foundName.Value.ToString()) + "\r\n"); } catch { }
            if (found != null) status = "Found the game's text box (" + linesSeen + " lines watched) — the overlay sits on it.";
        }

        // Diagnostics: set VNHOOK_FINDER_DUMP to a file path to get the score map after every line.
        static readonly string DumpPath = Environment.GetEnvironmentVariable("VNHOOK_FINDER_DUMP");

        void Dump(float[] score, RectangleF? guess)
        {
            if (string.IsNullOrEmpty(DumpPath)) return;
            try
            {
                var sb = new System.Text.StringBuilder();
                sb.AppendLine(DateTime.Now.ToString("HH:mm:ss") + " lines " + linesSeen + " lineN " + lineN.ToString("0.0") + " baseN " + baseN.ToString("0.0") +
                              " guess " + (guess == null ? "-" : guess.Value.ToString()) + " found " + (found == null ? "-" : found.Value.ToString()));
                for (int y = 0; y < rows; y++)
                {
                    sb.Append(y.ToString("00")).Append(' ');
                    for (int x = 0; x < Cols; x++)
                    {
                        float v = score[y * Cols + x];
                        sb.Append(v >= 0.9f ? '#' : v >= 0.7f ? '8' : v >= 0.5f ? '5' : v >= 0.3f ? '3' : v >= 0.12f ? '.' : v < -0.2f ? '-' : ' ');
                    }
                    sb.AppendLine();
                }
                System.IO.File.AppendAllText(DumpPath, sb.ToString());
            }
            catch { }
        }

        // Largest-sum rectangle of (score - tau): the block of cells that change with most lines. Text boxes are wide,
        // so only blocks at least three times as wide as tall (and 12% of the window wide) count; this keeps out character
        // sprites, whose faces often change together with the lines.
        static Rectangle BestRectangle(float[] score, int rows, float tau)
        {
            int w1 = Cols + 1;
            var sum = new float[(rows + 1) * w1];
            for (int y = 0; y < rows; y++)
            {
                float run = 0;
                for (int x = 0; x < Cols; x++)
                {
                    // Most games put their text box in the lower part of the window: favour it a little.
                    float v = score[y * Cols + x] - tau;
                    if (v > 0) v *= 0.7f + 0.5f * (y + 0.5f) / rows;
                    run += v;
                    sum[(y + 1) * w1 + x + 1] = sum[y * w1 + x + 1] + run;
                }
            }
            int minW = Math.Max(4, (int)Math.Ceiling(Cols * 0.12));
            float bestSum = 0;
            var best = Rectangle.Empty;
            for (int top = 0; top < rows; top++)
                for (int bottom = top + 1; bottom <= rows; bottom++)
                {
                    int h = bottom - top, needW = Math.Max(minW, h * 3);
                    if (needW > Cols) break;
                    int a = top * w1, b = bottom * w1;
                    for (int left = 0; left + needW <= Cols; left++)
                        for (int right = left + needW; right <= Cols; right++)
                        {
                            float s = sum[b + right] - sum[a + right] - sum[b + left] + sum[a + left];
                            if (s <= bestSum) continue;
                            // One block of text rows: no (nearly) still row in between, so the name box above or
                            // something below with a gap in between never joins the dialogue.
                            bool gap = false;
                            for (int y = top; y < bottom && !gap; y++)
                            {
                                float row = sum[(y + 1) * w1 + right] - sum[y * w1 + right] - sum[(y + 1) * w1 + left] + sum[y * w1 + left];
                                if (row < (0.12f - tau) * (right - left)) gap = true;
                            }
                            if (!gap) { bestSum = s; best = new Rectangle(left, top, right - left, h); }
                        }
                }
            return best;
        }

        // Grows the block over neighbouring rows/columns that change with fewer lines: the second and third rows
        // of the text, and the right end that only long lines reach.
        static Rectangle Extend(Rectangle r, float[] score, int rows)
        {
            const float Weak = 0.3f, WeakCol = 0.3f;
            Func<int, int, int, float> rowShare = (y, x0, x1) =>
            {
                int n = 0;
                for (int x = x0; x < x1; x++) if (score[y * Cols + x] >= Weak) n++;
                return (float)n / Math.Max(1, x1 - x0);
            };
            Func<int, int, int, float> colShare = (x, y0, y1) =>
            {
                int n = 0;
                for (int y = y0; y < y1; y++) if (score[y * Cols + x] >= WeakCol) n++;
                return (float)n / Math.Max(1, y1 - y0);
            };
            int addedRows = 0, addedCols = 0;
            bool grew = true;
            while (grew)
            {
                grew = false;
                bool roomForRow = (r.Height + 1) * 3 <= r.Width;
                // Only the core is needed: each line's own text is measured in the picture (further right, further down).
                if (roomForRow && addedRows < 1 && r.Bottom < rows && rowShare(r.Bottom, r.Left, r.Right) >= 0.4f) { r.Height++; addedRows++; grew = true; }
                if (addedCols < 0 && colShare(r.Right, r.Top, r.Bottom) >= 1f) { r.Width++; addedCols++; grew = true; }
            }
            return r;
        }

        // Pictures next to the text that change with the lines too (the speaker's face in the corner of the text box)
        // reach well above AND below the text rows; text doesn't. Such columns are cut off the sides.
        static Rectangle TrimTall(Rectangle r, float[] score, int rows)
        {
            Func<int, int, int, float> mean = (x, y0, y1) =>
            {
                y0 = Math.Max(0, y0); y1 = Math.Min(rows, y1);
                if (y1 <= y0) return 0;
                float sum = 0;
                for (int y = y0; y < y1; y++) sum += Math.Max(0, score[y * Cols + x]);
                return sum / (y1 - y0);
            };
            Func<int, bool> tall = x =>
            {
                float inside = mean(x, r.Top, r.Bottom);
                float outside = Math.Min(mean(x, r.Top - 5, r.Top), mean(x, r.Bottom, r.Bottom + 5));
                return outside >= 0.25f && outside >= inside * 0.6f;
            };
            // Cut the longest run of columns at each side that is mostly (60%) such a picture.
            int cut = 0, n = 0;
            for (int k = 0; k < r.Width - 4; k++)
            {
                bool t = tall(r.Left + k);
                if (t) n++;
                if (t && n >= (k + 1) * 0.6f) cut = k + 1;
            }
            r.X += cut; r.Width -= cut;
            cut = 0; n = 0;
            for (int k = 0; k < r.Width - 4; k++)
            {
                bool t = tall(r.Right - 1 - k);
                if (t) n++;
                if (t && n >= (k + 1) * 0.6f) cut = k + 1;
            }
            r.Width -= cut;
            return r;
        }

        // Every line starts at the same place, so the text's first columns change with nearly every line while
        // whatever is to their left changes less: the left edge is where that jump is.
        static Rectangle SharpLeft(Rectangle r, float[] score)
        {
            Func<int, float> inside = x =>
            {
                float sum = 0;
                for (int y = r.Top; y < r.Bottom; y++) sum += Math.Max(0, score[y * Cols + x]);
                return sum / Math.Max(1, r.Height);
            };
            int bestX = r.Left;
            float bestJump = 0;
            for (int x = r.Left + 1; x < r.Left + r.Width / 2; x++)
            {
                float here = inside(x), jump = here - inside(x - 1);
                if (here >= 0.6f && jump >= 0.25f && jump > bestJump) { bestJump = jump; bestX = x; }
            }
            if (bestX > r.Left) { r.Width -= bestX - r.Left; r.X = bestX; }
            return r;
        }

        // The best small block just above the dialogue (up to 6 rows up) that changes with most lines: the name box,
        // in games that show the speaker's name over the text box.
        static Rectangle NameBox(float[] score, int rows, Rectangle text)
        {
            const float tau = 0.4f;
            int top = Math.Max(0, text.Top - 6), bottom = text.Top;   // rows [top, bottom)
            float bestSum = 0;
            var best = Rectangle.Empty;
            for (int y0 = top; y0 < bottom; y0++)
                for (int y1 = y0 + 1; y1 <= Math.Min(bottom, y0 + 3); y1++)
                    for (int x0 = Math.Max(0, text.Left - 1); x0 < Math.Min(Cols, text.Right); x0++)
                    {
                        float sum = 0;
                        for (int x1 = x0 + 1; x1 <= Math.Min(Cols, x0 + Cols / 3); x1++)
                        {
                            for (int y = y0; y < y1; y++) sum += score[y * Cols + x1 - 1] - tau;
                            int w = x1 - x0, h = y1 - y0;
                            if (w >= 2 && w * 2 >= h * 3 && sum > bestSum) { bestSum = sum; best = new Rectangle(x0, y0, w, h); }
                        }
                    }
            if (best.Width == 0) return best;
            float peak = 0;
            for (int y = best.Top; y < best.Bottom; y++)
                for (int x = best.Left; x < best.Right; x++) peak = Math.Max(peak, score[y * Cols + x]);
            return peak >= 0.65f && bestSum >= 1.0f ? best : Rectangle.Empty;
        }

        static float Overlap(RectangleF a, RectangleF b)
        {
            var i = RectangleF.Intersect(a, b);
            if (i.Width <= 0 || i.Height <= 0) return 0;
            float u = a.Width * a.Height + b.Width * b.Height - i.Width * i.Height;
            return u <= 0 ? 0 : i.Width * i.Height / u;
        }

        // More than about one cell of difference on any edge.
        static bool Moved(RectangleF a, RectangleF b)
        {
            float tol = 1.2f / Cols;
            return Math.Abs(a.Left - b.Left) > tol || Math.Abs(a.Right - b.Right) > tol ||
                   Math.Abs(a.Top - b.Top) > tol * 1.8f || Math.Abs(a.Bottom - b.Bottom) > tol * 1.8f;
        }
    }
}
