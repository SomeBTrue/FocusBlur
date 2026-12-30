using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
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

    // Falling rainbow squares rendered on a small buffer (1/8 of the screen),
    // then upscaled with bicubic interpolation so the squares blur into soft streaks
    // together with the desktop.
    sealed class SquareRain
    {
        public const int Scale = 8;
        public const int PadPx = 48;
        const double ScrollPerSecond = 0.15;
        const double HueOffset = 0.78; // left edge starts purple

        readonly int sw, sh, cols;
        public int PadSmall;
        readonly int colStep;   // small pixels between columns
        readonly int cellH;     // small pixels per trail step
        readonly Random rng = new Random();
        readonly Column[] columns;
        readonly DateTime start = DateTime.UtcNow;
        DateTime lastTick = DateTime.UtcNow;
        readonly byte[] buf;    // BGRA small buffer
        readonly int stride;

        sealed class Column
        {
            public bool Active;
            public double Head;   // in trail steps
            public double Speed;  // steps per second
            public int Trail;
            public double Wait;
        }

        public int Width { get { return sw; } }
        public int Height { get { return sh; } }
        public byte[] Buffer { get { return buf; } }
        public int Stride { get { return stride; } }

        public SquareRain(int screenW, int screenH)
        {
            PadSmall = Math.Max(2, PadPx / Scale);
            sw = Math.Max(1, screenW / Scale) + PadSmall * 2;
            sh = Math.Max(1, screenH / Scale) + PadSmall * 2;
            stride = sw * 4;
            buf = new byte[stride * sh];
            colStep = Math.Max(2, (int)Math.Round(17.0 / Scale)); // ~17 px columns on screen
            cellH = Math.Max(1, (int)Math.Round(16.0 / Scale));
            cols = (sw - PadSmall * 2) / colStep + 1;
            columns = new Column[cols];
            int rows = (sh - PadSmall * 2) / cellH + 1;
            for (int c = 0; c < cols; c++)
            {
                Column col = new Column();
                columns[c] = col;
                col.Speed = 6.0 + rng.NextDouble() * 12.0;
                col.Trail = 8 + rng.Next(22);
                col.Head = rng.NextDouble() * (rows + col.Trail) - col.Trail;
                col.Active = rng.NextDouble() < 0.62;
                col.Wait = rng.NextDouble() * 3.0;
            }
        }

        public void Update()
        {
            DateTime now = DateTime.UtcNow;
            double dt = (now - lastTick).TotalSeconds;
            lastTick = now;
            if (dt > 0.25) dt = 0.25;
            int rows = (sh - PadSmall * 2) / cellH + 1;
            for (int c = 0; c < cols; c++)
            {
                Column col = columns[c];
                if (!col.Active)
                {
                    col.Wait -= dt;
                    if (col.Wait <= 0)
                    {
                        if (rng.NextDouble() < 0.8)
                        {
                            col.Active = true;
                            col.Speed = 6.0 + rng.NextDouble() * 12.0;
                            col.Trail = 8 + rng.Next(22);
                            col.Head = -rng.Next(4);
                        }
                        else col.Wait = 0.5 + rng.NextDouble() * 2.5;
                    }
                    continue;
                }
                col.Head += col.Speed * dt;
                if (col.Head - col.Trail > rows + 1)
                {
                    col.Active = false;
                    col.Wait = rng.NextDouble() * 2.5;
                }
            }
        }

        static void Hsv(double h, double v, out int r, out int g, out int b)
        {
            h = (h - Math.Floor(h)) * 6.0;
            int i = (int)Math.Floor(h);
            double f = h - i;
            double p = 0, q = v * (1 - f), t = v * f;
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

        void Plot(int x, int y, int w, int h, int r, int g, int b)
        {
            x += PadSmall;
            y += PadSmall;
            int x1 = Math.Min(sw, x + w);
            int y1 = Math.Min(sh, y + h);
            if (x < 0) x = 0;
            if (y < 0) y = 0;
            for (int yy = y; yy < y1; yy++)
            {
                int o = yy * stride + x * 4;
                for (int xx = x; xx < x1; xx++, o += 4)
                {
                    // keep the brighter value if trails overlap
                    if (b > buf[o]) buf[o] = (byte)b;
                    if (g > buf[o + 1]) buf[o + 1] = (byte)g;
                    if (r > buf[o + 2]) buf[o + 2] = (byte)r;
                    buf[o + 3] = 255;
                }
            }
        }

        public void RenderSmall()
        {
            Array.Clear(buf, 0, buf.Length);
            for (int i = 3; i < buf.Length; i += 4) buf[i] = 255;
            double t = (DateTime.UtcNow - start).TotalSeconds;
            double shift = t * ScrollPerSecond;
            int rows = (sh - PadSmall * 2) / cellH + 1;
            for (int c = 0; c < cols; c++)
            {
                Column col = columns[c];
                if (!col.Active) continue;
                int x = c * colStep;
                double hue = HueOffset + (x + 0.5) / Math.Max(1, sw - PadSmall * 2) - shift;
                int head = (int)Math.Floor(col.Head);
                for (int i = 0; i <= col.Trail; i++)
                {
                    int row = head - i;
                    if (row < -1) break;
                    if (row > rows + 1) continue;
                    double f = i == 0 ? 1.0 : Math.Pow(1.0 - (double)i / (col.Trail + 1), 1.2) * 0.85;
                    if (f < 0.03) continue;
                    int r, g, b;
                    Hsv(hue, Math.Min(1.0, f * 1.05), out r, out g, out b);
                    if (i == 0)
                    {
                        // brighter head, slightly toward white
                        r = Math.Min(255, r + 50); g = Math.Min(255, g + 50); b = Math.Min(255, b + 50);
                    }
                    int y = row * cellH;
                    Plot(x, y, colStep - 1, cellH, r, g, b);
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
        const float RainStrength = 0.85f;

        Bitmap[] levels;
        Bitmap frame;
        Bitmap holdBackground;
        Bitmap rainBig;
        Bitmap smallDesktop;
        Bitmap smallComposite;
        Bitmap tinyBuf;
        float holdDriftX = float.NaN, holdDriftY = float.NaN;
        SquareRain rain;
        readonly Timer animTimer;
        readonly Timer driftTimer;
        readonly Timer watchdog;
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
        readonly int screenW, screenH;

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
            screenW = Math.Max(1, vs.Width);
            screenH = Math.Max(1, vs.Height);
            levels = BuildLevels(vs);
            frame = new Bitmap(screenW, screenH, PixelFormat.Format32bppArgb);
            rainBig = new Bitmap(Math.Max(1, (screenW + Pad * 2) / 2), Math.Max(1, (screenH + Pad * 2) / 2), PixelFormat.Format32bppArgb);
            rain = new SquareRain(screenW, screenH);
            smallDesktop = BuildSmallDesktop(levels[0], rain.Width, rain.Height);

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

        // Downscale the padded sharp capture to the padded rain-buffer size, so drift has edge pixels.
        static Bitmap BuildSmallDesktop(Bitmap sharpPadded, int sw, int sh)
        {
            Bitmap small = new Bitmap(sw, sh, PixelFormat.Format32bppArgb);
            using (Graphics g = Graphics.FromImage(small))
            {
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.DrawImage(sharpPadded, new Rectangle(0, 0, sw, sh));
            }
            return small;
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

        // Small buffer: dimmed downscaled desktop + colored squares.
        // Upscaled with bicubic to the padded full size, which blurs both together.
        void BuildBlurredComposite()
        {
            rain.RenderSmall();
            if (smallComposite == null)
                smallComposite = new Bitmap(rain.Width, rain.Height, PixelFormat.Format32bppArgb);

            int sw = rain.Width, sh = rain.Height;
            BitmapData sd = smallDesktop.LockBits(new Rectangle(0, 0, sw, sh), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            BitmapData cd = smallComposite.LockBits(new Rectangle(0, 0, sw, sh), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
            byte[] desk = new byte[sd.Stride * sh];
            Marshal.Copy(sd.Scan0, desk, 0, desk.Length);
            byte[] rainBuf = rain.Buffer;
            byte[] outBuf = new byte[cd.Stride * sh];
            double rainAmt = progress * RainStrength;
            const double deskDim = 0.20;
            for (int y = 0; y < sh; y++)
            {
                int srow = y * sd.Stride;
                int drow = y * cd.Stride;
                int rrow = y * rain.Stride;
                for (int x = 0; x < sw; x++)
                {
                    int si = srow + x * 4;
                    int di = drow + x * 4;
                    int ri = rrow + x * 4;
                    for (int k = 0; k < 3; k++)
                    {
                        int v = (int)(desk[si + k] * deskDim) + (int)(rainBuf[ri + k] * rainAmt);
                        if (v > 255) v = 255;
                        outBuf[di + k] = (byte)v;
                    }
                    outBuf[di + 3] = 255;
                }
            }
            Marshal.Copy(outBuf, 0, cd.Scan0, outBuf.Length);
            smallDesktop.UnlockBits(sd);
            smallComposite.UnlockBits(cd);

            // Extra blur on the small buffer, then a manual bilinear upscale to the padded screen.
            BoxBlurSmall(smallComposite, 2);
            UpscaleBilinear(smallComposite, rainBig);
        }

        static void BoxBlurSmall(Bitmap bmp, int radius)
        {
            int w = bmp.Width, h = bmp.Height;
            BitmapData d = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadWrite, PixelFormat.Format32bppArgb);
            int stride = d.Stride;
            byte[] src = new byte[stride * h];
            Marshal.Copy(d.Scan0, src, 0, src.Length);
            byte[] tmp = new byte[src.Length];
            for (int pass = 0; pass < 2; pass++)
            {
                for (int y = 0; y < h; y++)
                {
                    for (int x = 0; x < w; x++)
                    {
                        int sb = 0, sg = 0, sr = 0, n = 0;
                        for (int k = -radius; k <= radius; k++)
                        {
                            int xx = x + k;
                            if (xx < 0) xx = 0;
                            if (xx >= w) xx = w - 1;
                            int i = y * stride + xx * 4;
                            sb += src[i]; sg += src[i + 1]; sr += src[i + 2]; n++;
                        }
                        int o = y * stride + x * 4;
                        tmp[o] = (byte)(sb / n); tmp[o + 1] = (byte)(sg / n); tmp[o + 2] = (byte)(sr / n); tmp[o + 3] = 255;
                    }
                }
                for (int y = 0; y < h; y++)
                {
                    for (int x = 0; x < w; x++)
                    {
                        int sb = 0, sg = 0, sr = 0, n = 0;
                        for (int k = -radius; k <= radius; k++)
                        {
                            int yy = y + k;
                            if (yy < 0) yy = 0;
                            if (yy >= h) yy = h - 1;
                            int i = yy * stride + x * 4;
                            sb += tmp[i]; sg += tmp[i + 1]; sr += tmp[i + 2]; n++;
                        }
                        int o = y * stride + x * 4;
                        src[o] = (byte)(sb / n); src[o + 1] = (byte)(sg / n); src[o + 2] = (byte)(sr / n); src[o + 3] = 255;
                    }
                }
            }
            Marshal.Copy(src, 0, d.Scan0, src.Length);
            bmp.UnlockBits(d);
        }

        int[] mapX0, mapX1, mapWX;
        int mapDW;

        unsafe void UpscaleBilinear(Bitmap srcBmp, Bitmap dstBmp)
        {
            int sw = srcBmp.Width, sh = srcBmp.Height;
            int dw = dstBmp.Width, dh = dstBmp.Height;
            if (mapX0 == null || mapDW != dw)
            {
                mapDW = dw;
                mapX0 = new int[dw];
                mapX1 = new int[dw];
                mapWX = new int[dw];
                for (int x = 0; x < dw; x++)
                {
                    float fx = (x + 0.5f) * sw / dw - 0.5f;
                    int x0 = (int)Math.Floor(fx);
                    float wx = fx - x0;
                    int x1 = x0 + 1;
                    if (x0 < 0) { x0 = 0; wx = 0; }
                    if (x1 >= sw) x1 = sw - 1;
                    if (x0 >= sw) x0 = sw - 1;
                    mapX0[x] = x0 * 4;
                    mapX1[x] = x1 * 4;
                    mapWX[x] = (int)(wx * 256f + 0.5f);
                }
            }
            BitmapData sd = srcBmp.LockBits(new Rectangle(0, 0, sw, sh), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            BitmapData dd = dstBmp.LockBits(new Rectangle(0, 0, dw, dh), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
            byte* sp = (byte*)sd.Scan0.ToPointer();
            byte* dp = (byte*)dd.Scan0.ToPointer();
            int ss = sd.Stride, ds = dd.Stride;
            fixed (int* px0 = mapX0, px1 = mapX1, pwx = mapWX)
            {
                for (int y = 0; y < dh; y++)
                {
                    float fy = (y + 0.5f) * sh / dh - 0.5f;
                    int y0 = (int)Math.Floor(fy);
                    float wyf = fy - y0;
                    int y1 = y0 + 1;
                    if (y0 < 0) { y0 = 0; wyf = 0; }
                    if (y1 >= sh) y1 = sh - 1;
                    if (y0 >= sh) y0 = sh - 1;
                    int wy = (int)(wyf * 256f + 0.5f);
                    byte* row0 = sp + y0 * ss;
                    byte* row1 = sp + y1 * ss;
                    byte* dst = dp + y * ds;
                    for (int x = 0; x < dw; x++, dst += 4)
                    {
                        int i00 = px0[x];
                        int i10 = px1[x];
                        int wx = pwx[x];
                        int iw = 256 - wx;
                        for (int k = 0; k < 3; k++)
                        {
                            int top = (row0[i00 + k] * iw + row0[i10 + k] * wx) >> 8;
                            int bot = (row1[i00 + k] * iw + row1[i10 + k] * wx) >> 8;
                            dst[k] = (byte)((top * (256 - wy) + bot * wy) >> 8);
                        }
                        dst[3] = 255;
                    }
                }
            }
            srcBmp.UnlockBits(sd);
            dstBmp.UnlockBits(dd);
        }

        [DllImport("gdi32.dll")]
        static extern bool StretchBlt(IntPtr hdcDest, int xDest, int yDest, int wDest, int hDest, IntPtr hdcSrc, int xSrc, int ySrc, int wSrc, int hSrc, int rop);
        [DllImport("gdi32.dll")]
        static extern IntPtr CreateCompatibleDC(IntPtr hdc);
        [DllImport("gdi32.dll")]
        static extern bool DeleteDC(IntPtr hdc);
        [DllImport("gdi32.dll")]
        static extern IntPtr SelectObject(IntPtr hdc, IntPtr hgdiobj);
        [DllImport("gdi32.dll")]
        static extern bool DeleteObject(IntPtr hObject);
        [DllImport("gdi32.dll")]
        static extern int SetStretchBltMode(IntPtr hdc, int mode);
        const int SRCCOPY = 0x00CC0020;
        const int COLORONCOLOR = 3;
        const int HALFTONE = 4;

        static void StretchBitmap(Graphics dest, Bitmap src, int x, int y, int w, int h)
        {
            IntPtr hbmp = src.GetHbitmap();
            IntPtr hdcDest = dest.GetHdc();
            IntPtr hdcSrc = CreateCompatibleDC(hdcDest);
            IntPtr old = SelectObject(hdcSrc, hbmp);
            SetStretchBltMode(hdcDest, HALFTONE);
            StretchBlt(hdcDest, x, y, w, h, hdcSrc, 0, 0, src.Width, src.Height, SRCCOPY);
            SelectObject(hdcSrc, old);
            DeleteDC(hdcSrc);
            dest.ReleaseHdc(hdcDest);
            DeleteObject(hbmp);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            if (levels == null || frame == null) { g.Clear(Color.Black); return; }
            UpdateDrift();

            using (Graphics fg = Graphics.FromImage(frame))
            {
                fg.Clear(Color.Black);
                fg.InterpolationMode = InterpolationMode.HighQualityBicubic;
                fg.PixelOffsetMode = PixelOffsetMode.HighQuality;
                float x = -Pad + driftX;
                float y = -Pad + driftY;

                if (progress <= 0.001)
                {
                    DrawLevel(fg, levels[0], x, y, 1f);
                }
                else if (progress >= 0.999)
                {
                    BuildBlurredComposite();
                    StretchBitmap(fg, rainBig, (int)Math.Round(x), (int)Math.Round(y), rainBig.Width * 2, rainBig.Height * 2);
                }
                else
                {
                    // Original transition: sharp desktop fading through blur levels, dimming toward 20%.
                    double pos = progress * (LevelCount - 1);
                    int i0 = (int)Math.Floor(pos);
                    if (i0 >= LevelCount - 1) i0 = LevelCount - 2;
                    if (i0 < 0) i0 = 0;
                    float frac = (float)(pos - i0);
                    DrawLevel(fg, levels[i0], x, y, 1f);
                    if (frac > 0.01f)
                        DrawLevel(fg, levels[i0 + 1], x, y, frac);
                    int dim = (int)Math.Round(progress * 0.80 * 255.0);
                    if (dim > 0)
                    {
                        using (SolidBrush b = new SolidBrush(Color.FromArgb(dim, 0, 0, 0)))
                            fg.FillRectangle(b, new Rectangle(0, 0, frame.Width, frame.Height));
                    }

                    // Blurred desktop+rain composite, already dimmed, fades in with progress.
                    BuildBlurredComposite();
                    DrawImageScaledAlpha(fg, rainBig, x, y, (float)progress);
                }
            }

            g.CompositingMode = CompositingMode.SourceCopy;
            g.DrawImageUnscaled(frame, 0, 0);
        }

        static void DrawImageScaledAlpha(Graphics g, Bitmap bmp, float x, float y, float alpha)
        {
            if (alpha <= 0.01f) return;
            int dw = bmp.Width * 2;
            int dh = bmp.Height * 2;
            g.InterpolationMode = InterpolationMode.Bilinear;
            if (alpha >= 0.99f)
            {
                g.DrawImage(bmp, new Rectangle((int)Math.Round(x), (int)Math.Round(y), dw, dh));
                return;
            }
            ColorMatrix cm = new ColorMatrix();
            cm.Matrix33 = alpha;
            using (ImageAttributes attr = new ImageAttributes())
            {
                attr.SetColorMatrix(cm, ColorMatrixFlag.Default, ColorAdjustType.Bitmap);
                g.DrawImage(bmp, new Rectangle((int)Math.Round(x), (int)Math.Round(y), dw, dh), 0, 0, bmp.Width, bmp.Height, GraphicsUnit.Pixel, attr);
            }
        }

        static void DrawImageAlpha(Graphics g, Bitmap bmp, float x, float y, float alpha)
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
            if (rainBig != null) rainBig.Dispose();
            if (smallDesktop != null) smallDesktop.Dispose();
            if (smallComposite != null) smallComposite.Dispose();
            if (tinyBuf != null) tinyBuf.Dispose();
            base.OnFormClosed(e);
        }
    }
}
