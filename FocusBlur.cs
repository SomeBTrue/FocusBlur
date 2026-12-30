using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace FocusBlur
{
    static class Program
    {
        [DllImport("user32.dll")]
        static extern bool SetProcessDPIAware();

        [STAThread]
        static void Main(string[] args)
        {
            SetProcessDPIAware();
            string arg = args.Length > 0 ? args[0].Trim().ToLowerInvariant() : "/s";
            if (arg.StartsWith("/c") || arg.StartsWith("-c"))
            {
                MessageBox.Show("Focus Blur: no settings", "Focus Blur");
                return;
            }
            if (arg.StartsWith("/p") || arg.StartsWith("-p"))
                return;

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new BlurForm());
        }
    }

    // Matrix-style hex rain. Glyphs are pre-rendered once as white coverage masks and
    // blended straight into the 32bpp frame buffer, so no DrawString/DrawImage per glyph.
    sealed class RainField
    {
        const int CellW = 17;
        const int CellH = 16;
        const int GlyphCount = 16;
        const int HueBuckets = 96;
        const double ScrollPerSecond = 0.15; // fraction of screen width per second, left to right
        const double HueOffset = 0.78;       // left edge starts at purple
        const string Chars = "0123456789ABCDEF";

        readonly int width, height, cols, rows;
        readonly Random rng = new Random();
        readonly byte[][] masks = new byte[GlyphCount][];
        readonly int[][] palette = new int[HueBuckets][]; // [bucket][brightness 0..255] -> BGR packed
        readonly Column[] columns;
        readonly DateTime start = DateTime.UtcNow;
        DateTime lastTick = DateTime.UtcNow;

        sealed class Column
        {
            public bool Active;
            public double Head;      // row index (fractional) of the leading glyph
            public double Speed;     // rows per second
            public int Trail;        // glyphs behind the head
            public byte[] Glyphs;
            public double Wait;      // seconds until (re)spawn
            public double Mutate;
        }

        public RainField(int width, int height)
        {
            this.width = width;
            this.height = height;
            cols = width / CellW + 1;
            rows = height / CellH + 1;
            BuildMasks();
            BuildPalette();
            columns = new Column[cols];
            for (int c = 0; c < cols; c++)
            {
                Column col = new Column();
                columns[c] = col;
                ResetColumn(col, true);
            }
        }

        void BuildMasks()
        {
            using (Font font = new Font("Consolas", 12.5f, FontStyle.Regular, GraphicsUnit.Pixel))
            using (StringFormat sf = (StringFormat)StringFormat.GenericTypographic.Clone())
            {
                sf.Alignment = StringAlignment.Center;
                sf.LineAlignment = StringAlignment.Center;
                for (int i = 0; i < GlyphCount; i++)
                {
                    using (Bitmap b = new Bitmap(CellW, CellH, PixelFormat.Format32bppArgb))
                    {
                        using (Graphics g = Graphics.FromImage(b))
                        {
                            g.Clear(Color.Transparent);
                            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                            g.DrawString(Chars[i].ToString(), font, Brushes.White, new RectangleF(0, 0, CellW, CellH), sf);
                        }
                        byte[] m = new byte[CellW * CellH];
                        BitmapData d = b.LockBits(new Rectangle(0, 0, CellW, CellH), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
                        byte[] buf = new byte[d.Stride * CellH];
                        Marshal.Copy(d.Scan0, buf, 0, buf.Length);
                        b.UnlockBits(d);
                        for (int y = 0; y < CellH; y++)
                            for (int x = 0; x < CellW; x++)
                                m[y * CellW + x] = buf[y * d.Stride + x * 4 + 3];
                        masks[i] = m;
                    }
                }
            }
        }

        static void HsvToRgb(double h, double s, double v, out int r, out int g, out int b)
        {
            h = (h - Math.Floor(h)) * 6.0;
            int i = (int)Math.Floor(h);
            double f = h - i;
            double p = v * (1 - s), q = v * (1 - s * f), t = v * (1 - s * (1 - f));
            double rr, gg, bb;
            switch (i % 6)
            {
                case 0: rr = v; gg = t; bb = p; break;
                case 1: rr = q; gg = v; bb = p; break;
                case 2: rr = p; gg = v; bb = t; break;
                case 3: rr = p; gg = q; bb = v; break;
                case 4: rr = t; gg = p; bb = v; break;
                default: rr = v; gg = p; bb = q; break;
            }
            r = (int)Math.Round(rr * 255); g = (int)Math.Round(gg * 255); b = (int)Math.Round(bb * 255);
        }

        void BuildPalette()
        {
            for (int k = 0; k < HueBuckets; k++)
            {
                int[] pal = new int[256];
                double hue = (double)k / HueBuckets;
                for (int v = 0; v < 256; v++)
                {
                    double bright = v / 255.0;
                    // heads glow slightly toward white
                    double white = bright > 0.85 ? (bright - 0.85) / 0.15 * 0.35 : 0.0;
                    int r, g, b;
                    HsvToRgb(hue, 1.0 - white, Math.Min(1.0, bright * 1.05), out r, out g, out b);
                    pal[v] = (r << 16) | (g << 8) | b;
                }
                palette[k] = pal;
            }
        }

        void ResetColumn(Column col, bool initial)
        {
            col.Active = false;
            col.Wait = initial ? rng.NextDouble() * 4.0 : 0.3 + rng.NextDouble() * 3.5;
            col.Speed = 7.0 + rng.NextDouble() * 13.0;
            col.Trail = 8 + rng.Next(24);
            col.Glyphs = new byte[col.Trail + 1];
            for (int i = 0; i < col.Glyphs.Length; i++) col.Glyphs[i] = (byte)rng.Next(GlyphCount);
            col.Head = initial && rng.NextDouble() < 0.7 ? rng.NextDouble() * (rows + col.Trail) - col.Trail : -rng.Next(6);
            if (initial && rng.NextDouble() < 0.62) { col.Active = true; col.Wait = 0; }
            col.Mutate = rng.NextDouble() * 0.3;
        }

        public void Update()
        {
            DateTime now = DateTime.UtcNow;
            double dt = (now - lastTick).TotalSeconds;
            lastTick = now;
            if (dt > 0.25) dt = 0.25;
            for (int c = 0; c < cols; c++)
            {
                Column col = columns[c];
                if (!col.Active)
                {
                    col.Wait -= dt;
                    if (col.Wait <= 0)
                    {
                        col.Active = rng.NextDouble() < 0.8;
                        if (!col.Active) { col.Wait = 0.5 + rng.NextDouble() * 2.5; continue; }
                        col.Speed = 7.0 + rng.NextDouble() * 13.0;
                        col.Trail = 8 + rng.Next(24);
                        if (col.Glyphs.Length != col.Trail + 1) col.Glyphs = new byte[col.Trail + 1];
                        for (int i = 0; i < col.Glyphs.Length; i++) col.Glyphs[i] = (byte)rng.Next(GlyphCount);
                        col.Head = -rng.Next(4);
                    }
                    continue;
                }
                double prev = col.Head;
                col.Head += col.Speed * dt;
                // new head glyph when the head crosses into a new row
                int steps = (int)Math.Floor(col.Head) - (int)Math.Floor(prev);
                for (int s = 0; s < steps; s++)
                {
                    for (int i = col.Glyphs.Length - 1; i > 0; i--) col.Glyphs[i] = col.Glyphs[i - 1];
                    col.Glyphs[0] = (byte)rng.Next(GlyphCount);
                }
                col.Mutate -= dt;
                if (col.Mutate <= 0)
                {
                    col.Mutate = 0.08 + rng.NextDouble() * 0.2;
                    int n = 1 + rng.Next(2);
                    for (int k = 0; k < n; k++) col.Glyphs[rng.Next(col.Glyphs.Length)] = (byte)rng.Next(GlyphCount);
                }
                if (col.Head - col.Trail > rows + 1)
                {
                    col.Active = false;
                    col.Wait = rng.NextDouble() * 2.5;
                }
            }
        }

        // Blends the rain into a locked 32bpp frame. alpha = overall rain opacity (0..1).
        public unsafe void Draw(BitmapData frame, double alpha)
        {
            if (alpha <= 0.003) return;
            double t = (DateTime.UtcNow - start).TotalSeconds;
            double shift = t * ScrollPerSecond;
            int stride = frame.Stride;
            byte* basePtr = (byte*)frame.Scan0.ToPointer();
            int a256 = (int)Math.Round(Math.Min(1.0, alpha) * 256.0);

            for (int c = 0; c < cols; c++)
            {
                Column col = columns[c];
                if (!col.Active) continue;
                int gx = c * CellW;
                if (gx >= width) break;
                double cx = (gx + CellW * 0.5) / width;
                double hue = HueOffset + cx - shift;
                hue -= Math.Floor(hue);
                int[] pal = palette[(int)(hue * HueBuckets) % HueBuckets];
                int headRow = (int)Math.Floor(col.Head);

                for (int i = 0; i <= col.Trail; i++)
                {
                    int row = headRow - i;
                    if (row < -1) break;
                    int gy = row * CellH;
                    if (gy >= height) continue;
                    if (gy + CellH <= 0) continue;
                    double f;
                    if (i == 0) f = 1.0;
                    else f = Math.Pow(1.0 - (double)i / (col.Trail + 1), 1.25) * 0.88;
                    int bright = (int)Math.Round(f * 255.0);
                    if (bright <= 2) continue;
                    int color = pal[bright];
                    int cr = (color >> 16) & 255, cg = (color >> 8) & 255, cb = color & 255;
                    byte[] m = masks[col.Glyphs[i]];

                    int y0 = Math.Max(0, -gy);
                    int y1 = Math.Min(CellH, height - gy);
                    int x1 = Math.Min(CellW, width - gx);
                    for (int y = y0; y < y1; y++)
                    {
                        byte* dst = basePtr + (gy + y) * stride + gx * 4;
                        int mi = y * CellW;
                        for (int x = 0; x < x1; x++, dst += 4)
                        {
                            int a = (m[mi + x] * a256) >> 8;
                            if (a == 0) continue;
                            int ia = 256 - a;
                            dst[0] = (byte)((cb * a + dst[0] * ia) >> 8);
                            dst[1] = (byte)((cg * a + dst[1] * ia) >> 8);
                            dst[2] = (byte)((cr * a + dst[2] * ia) >> 8);
                        }
                    }
                }
            }
        }
    }

    sealed class BlurForm : Form
    {
        const int Pad = 48;
        const int MoveThreshold = 12;
        const int LevelCount = 6;
        const double IntroSeconds = 1.8;
        const double ExitSeconds = 0.7;

        Bitmap[] levels;
        Bitmap frame;
        Bitmap holdBackground;
        float holdDriftX = float.NaN, holdDriftY = float.NaN;
        RainField rain;
        readonly Timer animTimer;
        readonly Timer driftTimer;
        readonly Timer watchdog;
        readonly DateTime created = DateTime.UtcNow;
        DateTime phaseStart;
        DateTime holdStart;
        Point mouseStart;
        bool mouseArmed;
        bool closingAnim;
        bool finished;
        double progress;
        double exitFrom;
        float driftX;
        float driftY;

        public BlurForm()
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            StartPosition = FormStartPosition.Manual;
            BackColor = Color.Black;
            DoubleBuffered = true;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer, true);
            KeyPreview = true;
            Cursor.Hide();

            Rectangle vs = SystemInformation.VirtualScreen;
            Bounds = vs;
            levels = BuildLevels(vs);
            frame = new Bitmap(Math.Max(1, vs.Width), Math.Max(1, vs.Height), PixelFormat.Format32bppArgb);
            rain = new RainField(frame.Width, frame.Height);

            animTimer = new Timer();
            animTimer.Interval = 33;
            animTimer.Tick += OnAnimTick;

            driftTimer = new Timer();
            driftTimer.Interval = 4000;
            driftTimer.Tick += delegate { if (!closingAnim) Invalidate(); };

            watchdog = new Timer();
            watchdog.Interval = 2500;
            watchdog.Tick += delegate { Finish(); };
        }

        static Bitmap Capture(Rectangle vs)
        {
            Bitmap shot = new Bitmap(Math.Max(1, vs.Width), Math.Max(1, vs.Height), PixelFormat.Format32bppArgb);
            using (Graphics g = Graphics.FromImage(shot))
            {
                g.CopyFromScreen(vs.Left, vs.Top, 0, 0, shot.Size, CopyPixelOperation.SourceCopy);
            }
            return shot;
        }

        static Bitmap PadImage(Bitmap src, int pad)
        {
            int w = src.Width;
            int h = src.Height;
            Bitmap dst = new Bitmap(w + pad * 2, h + pad * 2, PixelFormat.Format32bppArgb);
            using (Graphics g = Graphics.FromImage(dst))
            {
                g.InterpolationMode = InterpolationMode.NearestNeighbor;
                g.PixelOffsetMode = PixelOffsetMode.Half;
                g.DrawImage(src, pad, pad, w, h);
                g.DrawImage(src, new Rectangle(0, pad, pad, h), new Rectangle(0, 0, 1, h), GraphicsUnit.Pixel);
                g.DrawImage(src, new Rectangle(pad + w, pad, pad, h), new Rectangle(w - 1, 0, 1, h), GraphicsUnit.Pixel);
                g.DrawImage(src, new Rectangle(pad, 0, w, pad), new Rectangle(0, 0, w, 1), GraphicsUnit.Pixel);
                g.DrawImage(src, new Rectangle(pad, pad + h, w, pad), new Rectangle(0, h - 1, w, 1), GraphicsUnit.Pixel);
                g.DrawImage(src, new Rectangle(0, 0, pad, pad), new Rectangle(0, 0, 1, 1), GraphicsUnit.Pixel);
                g.DrawImage(src, new Rectangle(pad + w, 0, pad, pad), new Rectangle(w - 1, 0, 1, 1), GraphicsUnit.Pixel);
                g.DrawImage(src, new Rectangle(0, pad + h, pad, pad), new Rectangle(0, h - 1, 1, 1), GraphicsUnit.Pixel);
                g.DrawImage(src, new Rectangle(pad + w, pad + h, pad, pad), new Rectangle(w - 1, h - 1, 1, 1), GraphicsUnit.Pixel);
            }
            return dst;
        }

        static Bitmap BlurLevel(Bitmap sharp, int divisor)
        {
            int sw = Math.Max(1, sharp.Width / divisor);
            int sh = Math.Max(1, sharp.Height / divisor);
            using (Bitmap small = new Bitmap(sw, sh, PixelFormat.Format32bppArgb))
            {
                using (Graphics g = Graphics.FromImage(small))
                {
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    g.DrawImage(sharp, new Rectangle(0, 0, sw, sh));
                }
                Bitmap up = new Bitmap(sharp.Width, sharp.Height, PixelFormat.Format32bppArgb);
                using (Graphics g = Graphics.FromImage(up))
                {
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    g.DrawImage(small, new Rectangle(0, 0, up.Width, up.Height));
                }
                return up;
            }
        }

        static Bitmap[] BuildLevels(Rectangle vs)
        {
            Bitmap shot = Capture(vs);
            Bitmap sharp = PadImage(shot, Pad);
            shot.Dispose();
            Bitmap[] result = new Bitmap[LevelCount];
            result[0] = sharp;
            int[] divisors = new int[] { 2, 4, 8, 16, 32 };
            for (int i = 0; i < divisors.Length; i++)
                result[i + 1] = BlurLevel(sharp, divisors[i]);
            return result;
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            mouseStart = Cursor.Position;
            mouseArmed = true;
            progress = 0;
            phaseStart = DateTime.UtcNow;
            animTimer.Start();
            Activate();
        }

        void OnAnimTick(object sender, EventArgs e)
        {
            double elapsed = (DateTime.UtcNow - phaseStart).TotalSeconds;
            if (!closingAnim)
            {
                progress = Math.Min(1.0, elapsed / IntroSeconds);
                if (progress >= 1.0)
                {
                    progress = 1.0;
                    if (holdStart == DateTime.MinValue) holdStart = DateTime.UtcNow;
                    driftTimer.Start();
                }
            }
            else
            {
                double t = Math.Min(1.0, elapsed / ExitSeconds);
                progress = exitFrom * (1.0 - t);
                if (t >= 1.0)
                {
                    progress = 0;
                    Invalidate();
                    Finish();
                    return;
                }
            }
            rain.Update();
            Invalidate();
        }

        void BeginExit()
        {
            if (finished || closingAnim) return;
            closingAnim = true;
            driftTimer.Stop();
            exitFrom = progress;
            phaseStart = DateTime.UtcNow;
            animTimer.Start();
            watchdog.Start();
        }

        void Finish()
        {
            if (finished) return;
            finished = true;
            animTimer.Stop();
            driftTimer.Stop();
            watchdog.Stop();
            Close();
        }

        void UpdateDrift()
        {
            if (holdStart == DateTime.MinValue)
            {
                driftX = 0;
                driftY = 0;
                return;
            }
            double minutes = (DateTime.UtcNow - holdStart).TotalMinutes;
            double phase = minutes * 0.35;
            driftX = (float)(Math.Sin(phase) * (Pad - 6));
            driftY = (float)(Math.Sin(phase * 0.7) * (Pad - 6));
            if (closingAnim)
            {
                float keep = (float)Math.Max(0.0, Math.Min(1.0, progress));
                driftX *= keep;
                driftY *= keep;
            }
        }

        static void DrawLevel(Graphics g, Bitmap bmp, float x, float y, float alpha)
        {
            if (alpha <= 0.01f) return;
            if (alpha >= 0.99f)
            {
                g.DrawImage(bmp, x, y, bmp.Width, bmp.Height);
                return;
            }
            ColorMatrix cm = new ColorMatrix();
            cm.Matrix33 = alpha;
            using (ImageAttributes attr = new ImageAttributes())
            {
                attr.SetColorMatrix(cm, ColorMatrixFlag.Default, ColorAdjustType.Bitmap);
                g.DrawImage(bmp, new Rectangle((int)Math.Round(x), (int)Math.Round(y), bmp.Width, bmp.Height), 0, 0, bmp.Width, bmp.Height, GraphicsUnit.Pixel, attr);
            }
        }

        // Paints the blurred + dimmed background (same look as v1) into the target.
        void RenderBackground(Graphics g)
        {
            g.Clear(Color.Black);
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;

            double pos = progress * (LevelCount - 1);
            int i0 = (int)Math.Floor(pos);
            if (i0 >= LevelCount - 1) i0 = LevelCount - 2;
            if (i0 < 0) i0 = 0;
            float frac = (float)(pos - i0);
            float x = -Pad + driftX;
            float y = -Pad + driftY;
            DrawLevel(g, levels[i0], x, y, 1f);
            if (frac > 0.01f)
                DrawLevel(g, levels[i0 + 1], x, y, frac);

            int dim = (int)Math.Round(progress * 0.80 * 255.0);
            if (dim > 0)
            {
                using (SolidBrush b = new SolidBrush(Color.FromArgb(dim, 0, 0, 0)))
                    g.FillRectangle(b, new Rectangle(0, 0, frame.Width, frame.Height));
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            if (levels == null || frame == null) { g.Clear(Color.Black); return; }
            UpdateDrift();

            bool holding = !closingAnim && progress >= 1.0;
            if (holding)
            {
                // Pre-rendered dimmed, fully blurred background; rebuilt only when the drift moves it.
                if (holdBackground == null || holdDriftX != driftX || holdDriftY != driftY)
                {
                    if (holdBackground == null)
                        holdBackground = new Bitmap(frame.Width, frame.Height, PixelFormat.Format32bppArgb);
                    using (Graphics bg = Graphics.FromImage(holdBackground))
                        RenderBackground(bg);
                    holdDriftX = driftX;
                    holdDriftY = driftY;
                }
                using (Graphics fg = Graphics.FromImage(frame))
                {
                    fg.CompositingMode = CompositingMode.SourceCopy;
                    fg.DrawImageUnscaled(holdBackground, 0, 0);
                }
            }
            else
            {
                using (Graphics fg = Graphics.FromImage(frame))
                    RenderBackground(fg);
            }

            BitmapData d = frame.LockBits(new Rectangle(0, 0, frame.Width, frame.Height), ImageLockMode.ReadWrite, PixelFormat.Format32bppArgb);
            try { rain.Draw(d, progress); }
            finally { frame.UnlockBits(d); }

            g.CompositingMode = CompositingMode.SourceCopy;
            g.DrawImageUnscaled(frame, 0, 0);
        }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            BeginExit();
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            BeginExit();
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            if (!mouseArmed || closingAnim) return;
            Point now = Cursor.Position;
            if (Math.Abs(now.X - mouseStart.X) > MoveThreshold || Math.Abs(now.Y - mouseStart.Y) > MoveThreshold)
                BeginExit();
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            Cursor.Show();
            if (levels != null)
            {
                for (int i = 0; i < levels.Length; i++)
                    if (levels[i] != null) levels[i].Dispose();
            }
            if (frame != null) frame.Dispose();
            if (holdBackground != null) holdBackground.Dispose();
            base.OnFormClosed(e);
        }
    }
}
