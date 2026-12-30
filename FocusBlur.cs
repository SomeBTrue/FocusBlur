using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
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
            // Hidden off-screen modes: never create a window.
            //   /render <outdir> [desktop.png]   preview frames (intro, hold, exit) + CPU timing
            //   /simulate <outdir> [desktop.png] 10-minute exposure-uniformity simulation
            if (arg == "/render" || arg == "-render" || arg == "/simulate" || arg == "-simulate")
            {
                string outDir = args.Length > 1 ? args[1] : Path.Combine(Path.GetTempPath(), "FocusBlurRender");
                string desktop = args.Length > 2 ? args[2] : null;
                try
                {
                    Directory.CreateDirectory(outDir);
                    if (arg.EndsWith("render")) Offscreen.Render(outDir, desktop);
                    else Offscreen.Simulate(outDir, desktop);
                }
                catch (Exception ex)
                {
                    try { File.WriteAllText(Path.Combine(outDir, "error.txt"), ex.ToString()); } catch { }
                }
                return;
            }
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

    // ----------------------------------------------------------------------------------
    // Falling rainbow squares with a burn-in-balanced schedule.
    //
    // Time is split into 10-minute windows (BalanceWindow). Within each window:
    //  * Every column runs exactly the same multiset of drops (same speeds, trail lengths,
    //    brightness). Only the order of the drops and the phase inside each slot are
    //    shuffled per column (keyed hash), so it looks random but every column gets the
    //    same light.
    //  * Each drop starts fully above the top and ends fully below the bottom, so every
    //    row of a column is passed by the same trail.
    //  * The rainbow hue scroll completes whole cycles per window.
    // Drops that straddle a window boundary belong partly to each window; because the
    // schedule is periodic per window, every window gets the same totals.
    // ----------------------------------------------------------------------------------
    sealed class SquareRain
    {
        public const int Scale = 8;
        public const int PadPx = 96;
        public const double BalanceWindow = 600.0;  // seconds
        const int Slots = 60;                        // drops per column per window (one slot = 10 s)
        const double HueCyclesPerWindow = 90.0;      // 0.15 hue/s, same speed as before
        const double HueOffset = 0.78;               // left edge starts purple
        const int Seed = 0x5EED;

        readonly int sw, sh, cols, rows;
        public int PadSmall;
        readonly int colStep;   // small pixels between columns
        readonly int cellH;     // small pixels per trail step
        readonly byte[] buf;    // BGRA small buffer
        readonly int stride;
        readonly int colOffset; // columns start this many columns left of the visible area (pad coverage)
        readonly int colsVisible;

        // Drop variants: speed (steps/s), trail (steps), brightness.
        static readonly double[] VarSpeed = { 7.0, 9.0, 11.0, 13.0, 15.0, 17.0 };
        static readonly int[] VarTrail = { 10, 22, 14, 26, 18, 12 };
        static readonly double[] VarBright = { 1.0, 0.85, 1.0, 0.9, 0.95, 1.0 };
        static readonly int Variants = 6;

        public int Width { get { return sw; } }
        public int Height { get { return sh; } }
        public byte[] Buffer { get { return buf; } }
        public int Stride { get { return stride; } }
        public int Columns { get { return cols; } }

        public SquareRain(int screenW, int screenH)
        {
            PadSmall = Math.Max(2, PadPx / Scale);
            sw = Math.Max(1, screenW / Scale) + PadSmall * 2;
            sh = Math.Max(1, screenH / Scale) + PadSmall * 2;
            stride = sw * 4;
            buf = new byte[stride * sh];
            colStep = Math.Max(2, (int)Math.Round(17.0 / Scale)); // ~17 px columns on screen
            cellH = Math.Max(1, (int)Math.Round(16.0 / Scale));
            rows = (sh - PadSmall * 2) / cellH + 1;
            colsVisible = (sw - PadSmall * 2) / colStep + 1;
            // extend columns into the padding on both sides (drift moves the image by up to Pad)
            colOffset = PadSmall / colStep + 1;
            cols = colsVisible + colOffset * 2;
        }

        static uint Hash(uint x)
        {
            x ^= x >> 16; x *= 0x7feb352dU;
            x ^= x >> 15; x *= 0x846ca68bU;
            x ^= x >> 16;
            return x;
        }

        static uint Key(int a, int b, int c)
        {
            unchecked
            {
                uint h = (uint)Seed;
                h = Hash(h ^ (uint)(a * 0x9E3779B1));
                h = Hash(h ^ (uint)(b * 0x85EBCA6B) ^ 0x1234567U);
                h = Hash(h ^ (uint)(c * 0xC2B2AE35) ^ 0xABCDEF1U);
                return h;
            }
        }

        static double Unit(uint h) { return (h & 0xFFFFFF) / 16777216.0; }

        // Which variant column c runs in slot s of window w.
        // Slots are dealt in blocks of 'Variants' consecutive slots; inside a block each column
        // gets each variant exactly once, in a per-column shuffled order.
        static int VariantFor(int w, int s, int c)
        {
            int block = s / Variants;
            int pos = s % Variants;
            // order = argsort of keyed values: use a random cyclic shift + random stride coprime to Variants
            uint h = Key(w, block, c);
            int shift = (int)(h % (uint)Variants);
            int[] strides = { 1, 5 };  // coprime to 6
            int stride = strides[(h >> 8) % 2];
            if (((h >> 16) & 1) == 1) stride = Variants - stride;
            return (shift + pos * stride) % Variants;
        }

        // Start offset (seconds) of column c's drop inside slot s.
        static double PhaseFor(int w, int s, int c, double slotLen)
        {
            // stratified: column gets a stratum from a per-slot permutation, plus jitter inside it
            // permutation via keyed rank is expensive; use an affine permutation instead:
            // stratum = (a * c + b) mod cols, with a coprime to cols.
            return 0; // replaced below
        }

        int affineA, affineCols = -1;
        int AffineA()
        {
            if (affineCols == cols) return affineA;
            affineCols = cols;
            int a = Math.Max(1, cols / 3);
            while (Gcd(a, cols) != 1) a++;
            affineA = a;
            return a;
        }
        static int Gcd(int a, int b) { while (b != 0) { int t = a % b; a = b; b = t; } return a; }

        double SlotPhase(int w, int s, int c, double slotLen, double maxPhase)
        {
            int a = AffineA();
            int b = (int)(Key(w, s, 777) % (uint)cols);
            int stratum = (int)(((long)a * c + b) % cols);
            double jitter = Unit(Key(w, s, c + 1000));
            return (stratum + jitter) / cols * maxPhase;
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
                    if (b > buf[o]) buf[o] = (byte)b;
                    if (g > buf[o + 1]) buf[o + 1] = (byte)g;
                    if (r > buf[o + 2]) buf[o + 2] = (byte)r;
                    buf[o + 3] = 255;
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

        struct Drop { public double Start; public int Variant; }

        // Enumerate drops of column c that could be visible at time t (seconds since screensaver start).
        void DropsAt(int c, double t, List<Drop> outDrops)
        {
            outDrops.Clear();
            double slotLen = BalanceWindow / Slots;
            // longest drop duration
            double maxDur = MaxDuration();
            double t0 = t - maxDur;
            int sFirst = (int)Math.Floor(t0 / slotLen) - 1;
            int sLast = (int)Math.Floor(t / slotLen);
            for (int sAbs = sFirst; sAbs <= sLast; sAbs++)
            {
                int w = (int)Math.Floor((double)sAbs / Slots);
                int s = sAbs - w * Slots;
                int v = VariantFor(w, s, c);
                double dur = Duration(v);
                double maxPhase = Math.Max(0.0, slotLen - 0.0);
                double start = sAbs * slotLen + SlotPhase(w, s, c, slotLen, maxPhase);
                if (t >= start && t <= start + dur)
                {
                    Drop d;
                    d.Start = start;
                    d.Variant = v;
                    outDrops.Add(d);
                }
            }
        }

        double Duration(int v)
        {
            // head starts at -(Trail+1) and ends when head - Trail > rows + 1, i.e. head > rows + 1 + Trail
            return (rows + 2 + 2 * VarTrail[v] + 2) / VarSpeed[v];
        }

        double maxDurCache = -1;
        double MaxDuration()
        {
            if (maxDurCache > 0) return maxDurCache;
            double m = 0;
            for (int v = 0; v < Variants; v++) m = Math.Max(m, Duration(v));
            maxDurCache = m;
            return m;
        }

        readonly List<Drop> tmp = new List<Drop>();

        public void RenderSmall(double t)
        {
            Array.Clear(buf, 0, buf.Length);
            for (int i = 3; i < buf.Length; i += 4) buf[i] = 255;
            double shift = t * (HueCyclesPerWindow / BalanceWindow);
            for (int c = 0; c < cols; c++)
            {
                int x = (c - colOffset) * colStep;
                if (x + colStep < -PadSmall || x > sw - PadSmall) continue;
                double hue = HueOffset + (x + 0.5) / Math.Max(1, sw - PadSmall * 2) - shift;
                DropsAt(c, t, tmp);
                for (int di = 0; di < tmp.Count; di++)
                {
                    int v = tmp[di].Variant;
                    int trail = VarTrail[v];
                    double headF = -(trail + 1) + (t - tmp[di].Start) * VarSpeed[v];
                    int head = (int)Math.Floor(headF);
                    double bright = VarBright[v];
                    for (int i = 0; i <= trail; i++)
                    {
                        int row = head - i;
                        if (row < -PadSmall / cellH - 1) break;
                        if (row > rows + PadSmall / cellH + 1) continue;
                        double f = i == 0 ? 1.0 : Math.Pow(1.0 - (double)i / (trail + 1), 1.2) * 0.85;
                        if (f < 0.03) continue;
                        int r, g, b;
                        Hsv(hue, Math.Min(1.0, f * 1.05) * bright, out r, out g, out b);
                        if (i == 0)
                        {
                            r = Math.Min(255, r + 50); g = Math.Min(255, g + 50); b = Math.Min(255, b + 50);
                        }
                        int y = row * cellH;
                        Plot(x, y, colStep - 1, cellH, r, g, b);
                    }
                }
            }
        }
    }

    // Shared renderer: builds the blurred/glass frames into bitmaps, with no window.
    sealed class Renderer : IDisposable
    {
        public const int Pad = 96;
        public const int LevelCount = 6;
        public const double IntroSeconds = 1.8;
        public const double ExitSeconds = 0.7;
        public const float RainStrength = 0.85f;

        // Frosted-glass tuning
        const int GlassDown = 4;          // glass blur works at 1/4 resolution
        const int GlassBoxRadius = 3;     // 3 box passes ~ Gaussian, radius 3 at 1/4 = ~12 px sigma ~10 px on screen... see notes
        const float Saturation = 1.35f;
        const float TintAmount = 0.10f;   // mix toward tint colour
        const float TintR = 0.86f, TintG = 0.90f, TintB = 1.00f; // slight cool tint
        const float Luminosity = 0.10f;   // lift toward a soft grey-white luminosity layer
        const float LumLevel = 0.55f;
        const float GlassDim = 1.0f;     // desktop already dimmed by DeskDim before the rain is added
        const double DeskDim = 0.20;     // overall level; tuned so the result matches the old ~20% dim feel
        const int GrainAmount = 1;        // static grain, +/-1 level on the 1/8 buffer (barely perceptible)

        public Bitmap[] levels;
        public Bitmap frame;
        public Bitmap rainBig;
        public Bitmap smallDesktop;
        public Bitmap smallComposite;
        public SquareRain rain;
        public readonly int screenW, screenH;
        Bitmap glassSmall;
        public Bitmap glassFull;
        byte[] deskCache;
        int deskStride;
        byte[] outBufCache;
        public Bitmap sharpScreen;   // sharp desktop at screen size
        public Bitmap glassStill;    // precomputed full glass frame (rain at t = IntroSeconds, no drift)
        public Bitmap fadeBuf;       // crossfade output
        byte[] noise;      // tile of grain
        const int NoiseSize = 256;
        int[] mapX0, mapX1, mapWX;
        int mapDW;

        public Renderer(Bitmap shot)
        {
            screenW = shot.Width;
            screenH = shot.Height;
            levels = BuildLevels(shot);
            frame = new Bitmap(screenW, screenH, PixelFormat.Format32bppArgb);
            rain = new SquareRain(screenW, screenH);
            smallDesktop = BuildSmallDesktop(levels[0], rain.Width, rain.Height);
            glassSmall = new Bitmap(Math.Max(1, (screenW + Pad * 2) / GlassDown), Math.Max(1, (screenH + Pad * 2) / GlassDown), PixelFormat.Format32bppArgb);
            rainBig = new Bitmap(Math.Max(1, (screenW + Pad * 2) / 2), Math.Max(1, (screenH + Pad * 2) / 2), PixelFormat.Format32bppArgb);
            glassFull = new Bitmap(rainBig.Width * 2, rainBig.Height * 2, PixelFormat.Format32bppArgb);
            sharpScreen = new Bitmap(screenW, screenH, PixelFormat.Format32bppArgb);
            using (Graphics g = Graphics.FromImage(sharpScreen))
                g.DrawImage(levels[0], new Rectangle(0, 0, screenW, screenH), new Rectangle(Pad, Pad, screenW, screenH), GraphicsUnit.Pixel);
            fadeBuf = new Bitmap(screenW, screenH, PixelFormat.Format32bppArgb);
            noise = BuildNoise();
        }

        static byte[] BuildNoise()
        {
            byte[] n = new byte[NoiseSize * NoiseSize];
            uint s = 0x12345678;
            for (int i = 0; i < n.Length; i++)
            {
                s ^= s << 13; s ^= s >> 17; s ^= s << 5;
                n[i] = (byte)(s & 0xFF);
            }
            return n;
        }

        public static Bitmap Capture(Rectangle vs)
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

        static Bitmap[] BuildLevels(Bitmap shot)
        {
            Bitmap sharp = PadImage(shot, Pad);
            Bitmap[] result = new Bitmap[LevelCount];
            result[0] = sharp;
            int[] divisors = new int[] { 2, 4, 8, 16, 32 };
            for (int i = 0; i < divisors.Length; i++)
                result[i + 1] = BlurLevel(sharp, divisors[i]);
            return result;
        }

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

        public static void Drift(double t, out float dx, out float dy)
        {
            // Whole cycles per 10-minute window: X completes 2 cycles (period 300 s), Y completes 3 (period 200 s).
            double amp = 42;
            dx = (float)(Math.Sin(2.0 * Math.PI * t / 300.0) * amp);
            dy = (float)(Math.Sin(2.0 * Math.PI * t / 200.0 + 1.3) * amp);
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

        // Glass composite: desktop + rain behind, Gaussian-like blur, saturation, tint, luminosity, dim.
        public static bool UseDrawImage = Environment.GetEnvironmentVariable("FB_DRAWIMAGE") == "1";
        public static double TPresent;
        public static double TRain, TBlur, TGrade, TUp, TGrain;
        public void BuildGlassComposite(double t, double progress)
        {
            long q0 = Stopwatch.GetTimestamp();
            rain.RenderSmall(t);
            long q1 = Stopwatch.GetTimestamp();
            int sw = rain.Width, sh = rain.Height;
            if (smallComposite == null)
                smallComposite = new Bitmap(sw, sh, PixelFormat.Format32bppArgb);

            if (deskCache == null)
            {
                BitmapData sd0 = smallDesktop.LockBits(new Rectangle(0, 0, sw, sh), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
                deskCache = new byte[sd0.Stride * sh];
                Marshal.Copy(sd0.Scan0, deskCache, 0, deskCache.Length);
                deskStride = sd0.Stride;
                smallDesktop.UnlockBits(sd0);
            }
            BitmapData cd = smallComposite.LockBits(new Rectangle(0, 0, sw, sh), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
            byte[] desk = deskCache;
            byte[] rainBuf = rain.Buffer;
            if (outBufCache == null || outBufCache.Length != cd.Stride * sh) outBufCache = new byte[cd.Stride * sh];
            byte[] outBuf = outBufCache;
            double rainAmt = progress * RainStrength;
            for (int y = 0; y < sh; y++)
            {
                int srow = y * deskStride;
                int drow = y * cd.Stride;
                int rrow = y * rain.Stride;
                for (int x = 0; x < sw; x++)
                {
                    int si = srow + x * 4;
                    int di = drow + x * 4;
                    int ri = rrow + x * 4;
                    for (int k = 0; k < 3; k++)
                    {
                        int v = (int)(desk[si + k] * DeskDim) + (int)(rainBuf[ri + k] * rainAmt);
                        if (v > 255) v = 255;
                        outBuf[di + k] = (byte)v;
                    }
                    outBuf[di + 3] = 255;
                }
            }
            Marshal.Copy(outBuf, 0, cd.Scan0, outBuf.Length);
                        smallComposite.UnlockBits(cd);

            // Downscale the 1/8 composite to... it is already 1/8. Blur at 1/8 with small radius keeps shapes faintly visible.
            BoxBlur(smallComposite, 2, 3);
            long q2 = Stopwatch.GetTimestamp();
            Grade(smallComposite, (float)progress);
            long q3 = Stopwatch.GetTimestamp();
            if (!UseDirect)
            {
                UpscaleBilinear(smallComposite, rainBig);
                Double2x(rainBig, glassFull);
            }
            long q4 = Stopwatch.GetTimestamp();
            AddStaticGrain(smallComposite);
            long q5 = Stopwatch.GetTimestamp();
            double f = 1000.0 / Stopwatch.Frequency;
            TRain += (q1 - q0) * f; TBlur += (q2 - q1) * f; TGrade += (q3 - q2) * f; TUp += (q4 - q3) * f; TGrain += (q5 - q4) * f;
        }

        // Saturation boost, tint, luminosity layer and dim, applied on the small buffer.
        static void Grade(Bitmap bmp, float progress)
        {
            int w = bmp.Width, h = bmp.Height;
            BitmapData d = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadWrite, PixelFormat.Format32bppArgb);
            int stride = d.Stride;
            byte[] px = new byte[stride * h];
            Marshal.Copy(d.Scan0, px, 0, px.Length);
            float dim = GlassDim;
            for (int y = 0; y < h; y++)
            {
                int row = y * stride;
                for (int x = 0; x < w; x++)
                {
                    int i = row + x * 4;
                    float b = px[i], g = px[i + 1], r = px[i + 2];
                    float l = 0.0722f * b + 0.7152f * g + 0.2126f * r;
                    r = l + (r - l) * Saturation;
                    g = l + (g - l) * Saturation;
                    b = l + (b - l) * Saturation;
                    // tint: multiply toward tint colour (keeps darks dark) and mix slightly
                    r = r * (1f - TintAmount) + r * TintR * TintAmount + TintR * 255f * TintAmount * 0.0f;
                    g = g * (1f - TintAmount) + g * TintG * TintAmount;
                    b = b * (1f - TintAmount) + b * TintB * TintAmount;
                    // luminosity layer: lift toward a neutral level proportional to local brightness, frosted look
                    float l2 = 0.0722f * b + 0.7152f * g + 0.2126f * r;
                    float lift = Luminosity * (LumLevel * 255f) * (0.35f + 0.65f * l2 / 255f);
                    r += lift; g += lift; b += lift;
                    r *= dim; g *= dim; b *= dim;
                    px[i] = Clamp(b); px[i + 1] = Clamp(g); px[i + 2] = Clamp(r);
                }
            }
            Marshal.Copy(px, 0, d.Scan0, px.Length);
            bmp.UnlockBits(d);
        }

        static byte Clamp(float v)
        {
            if (v <= 0) return 0;
            if (v >= 255) return 255;
            return (byte)(v + 0.5f);
        }

        // Static, very faint grain on the 1/8 buffer: same pattern every frame, so it never shimmers.
        void AddStaticGrain(Bitmap bmp)
        {
            int w = bmp.Width, h = bmp.Height;
            BitmapData d = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadWrite, PixelFormat.Format32bppArgb);
            int stride = d.Stride;
            byte[] px = new byte[stride * h];
            Marshal.Copy(d.Scan0, px, 0, px.Length);
            for (int y = 0; y < h; y++)
            {
                int row = y * stride;
                for (int x = 0; x < w; x++)
                {
                    int n = noise[(y & (NoiseSize - 1)) * NoiseSize + (x & (NoiseSize - 1))] - 128;
                    int add = n * GrainAmount / 128;
                    if (add == 0) continue;
                    int i = row + x * 4;
                    for (int k = 0; k < 3; k++)
                    {
                        int v = px[i + k] + add;
                        px[i + k] = (byte)(v < 0 ? 0 : (v > 255 ? 255 : v));
                    }
                }
            }
            Marshal.Copy(px, 0, d.Scan0, px.Length);
            bmp.UnlockBits(d);
        }

        // Grain on the half-size output; pattern shifts every frame so it averages out and never sits still.
        unsafe void AddGrain(Bitmap bmp, double t)
        {
            int w = bmp.Width, h = bmp.Height;
            int frameIdx = (int)(t * 30.0);
            int ox = (frameIdx * 37) & (NoiseSize - 1);
            int oy = (frameIdx * 91) & (NoiseSize - 1);
            BitmapData d = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadWrite, PixelFormat.Format32bppArgb);
            byte* p = (byte*)d.Scan0.ToPointer();
            int stride = d.Stride;
            for (int y = 0; y < h; y++)
            {
                byte* row = p + y * stride;
                int ny = ((y >> 1) + oy) & (NoiseSize - 1);
                for (int x = 0; x < w; x++)
                {
                    int nx = ((x >> 1) + ox) & (NoiseSize - 1);
                    int n = noise[ny * NoiseSize + nx] - 128;
                    int add = n * GrainAmount / 128;
                    byte* q = row + x * 4;
                    for (int k = 0; k < 3; k++)
                    {
                        int v = q[k] + add;
                        q[k] = (byte)(v < 0 ? 0 : (v > 255 ? 255 : v));
                    }
                }
            }
            bmp.UnlockBits(d);
        }

        static void BoxBlur(Bitmap bmp, int radius, int passes)
        {
            int w = bmp.Width, h = bmp.Height;
            BitmapData d = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadWrite, PixelFormat.Format32bppArgb);
            int stride = d.Stride;
            byte[] src = new byte[stride * h];
            Marshal.Copy(d.Scan0, src, 0, src.Length);
            byte[] tmp = new byte[src.Length];
            int win = radius * 2 + 1;
            for (int pass = 0; pass < passes; pass++)
            {
                for (int y = 0; y < h; y++)
                {
                    int row = y * stride;
                    for (int k = 0; k < 3; k++)
                    {
                        int sum = 0;
                        for (int j = -radius; j <= radius; j++)
                        {
                            int xx = j < 0 ? 0 : (j >= w ? w - 1 : j);
                            sum += src[row + xx * 4 + k];
                        }
                        for (int x = 0; x < w; x++)
                        {
                            tmp[row + x * 4 + k] = (byte)(sum / win);
                            int xo = x - radius; if (xo < 0) xo = 0;
                            int xa = x + radius + 1; if (xa >= w) xa = w - 1;
                            sum += src[row + xa * 4 + k] - src[row + xo * 4 + k];
                        }
                    }
                    for (int x = 0; x < w; x++) tmp[row + x * 4 + 3] = 255;
                }
                for (int x = 0; x < w; x++)
                {
                    for (int k = 0; k < 3; k++)
                    {
                        int sum = 0;
                        for (int j = -radius; j <= radius; j++)
                        {
                            int yy = j < 0 ? 0 : (j >= h ? h - 1 : j);
                            sum += tmp[yy * stride + x * 4 + k];
                        }
                        for (int y = 0; y < h; y++)
                        {
                            src[y * stride + x * 4 + k] = (byte)(sum / win);
                            int yo = y - radius; if (yo < 0) yo = 0;
                            int ya = y + radius + 1; if (ya >= h) ya = h - 1;
                            sum += tmp[ya * stride + x * 4 + k] - tmp[yo * stride + x * 4 + k];
                        }
                    }
                }
                for (int y = 0; y < h; y++)
                    for (int x = 0; x < w; x++)
                        src[y * stride + x * 4 + 3] = 255;
            }
            Marshal.Copy(src, 0, d.Scan0, src.Length);
            bmp.UnlockBits(d);
        }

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


        // Fast 2x upscale with bilinear-ish weights (0.25/0.75), parallel over rows.
        unsafe void Double2x(Bitmap srcBmp, Bitmap dstBmp)
        {
            int sw = srcBmp.Width, sh = srcBmp.Height;
            int dw = dstBmp.Width, dh = dstBmp.Height;
            BitmapData sd = srcBmp.LockBits(new Rectangle(0, 0, sw, sh), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            BitmapData dd = dstBmp.LockBits(new Rectangle(0, 0, dw, dh), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
            IntPtr sp0 = sd.Scan0, dp0 = dd.Scan0;
            int ss = sd.Stride, ds = dd.Stride;
            Parallel.For(0, dh, y =>
            {
                byte* sp = (byte*)sp0.ToPointer();
                byte* dp = (byte*)dp0.ToPointer();
                // source coordinate: (y + 0.5)/2 - 0.5
                int ya, yb, wy;
                if ((y & 1) == 0) { ya = y / 2 - 1; yb = y / 2; wy = 1; }   // weights 1/4, 3/4 -> use 64/192
                else { ya = y / 2; yb = y / 2 + 1; wy = 3; }
                if (ya < 0) ya = 0;
                if (yb > sh - 1) yb = sh - 1;
                if (ya > sh - 1) ya = sh - 1;
                byte* r0 = sp + ya * ss;
                byte* r1 = sp + yb * ss;
                byte* dst = dp + y * ds;
                int wa = 4 - wy; // quarters
                for (int x = 0; x < dw; x++, dst += 4)
                {
                    int xa, xb, wx;
                    if ((x & 1) == 0) { xa = x / 2 - 1; xb = x / 2; wx = 1; }
                    else { xa = x / 2; xb = x / 2 + 1; wx = 3; }
                    if (xa < 0) xa = 0;
                    if (xb > sw - 1) xb = sw - 1;
                    if (xa > sw - 1) xa = sw - 1;
                    int a = xa * 4, b = xb * 4;
                    int wxx = 4 - wx;
                    for (int k = 0; k < 3; k++)
                    {
                        int top = r0[a + k] * wxx + r0[b + k] * wx;
                        int bot = r1[a + k] * wxx + r1[b + k] * wx;
                        dst[k] = (byte)((top * wa + bot * wy + 8) >> 4);
                    }
                    dst[3] = 255;
                }
            });
            srcBmp.UnlockBits(sd);
            dstBmp.UnlockBits(dd);
        }

        [DllImport("gdi32.dll")]
        static extern bool BitBlt(IntPtr hdcDest, int x, int y, int w, int h, IntPtr hdcSrc, int sx, int sy, int rop);

        IntPtr cachedBmp = IntPtr.Zero, cachedDC = IntPtr.Zero, cachedOld = IntPtr.Zero;

        // Copy a screen-sized region of the padded full glass image into dest, offset by (sx, sy).
        unsafe void CopyGlass(Bitmap dest, int sx, int sy)
        {
            Bitmap src = glassFull;
            int w = screenW, h = screenH;
            if (sx < 0) sx = 0;
            if (sy < 0) sy = 0;
            if (sx > src.Width - w) sx = src.Width - w;
            if (sy > src.Height - h) sy = src.Height - h;
            BitmapData ds = src.LockBits(new Rectangle(0, 0, src.Width, src.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            BitmapData dd = dest.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
            IntPtr ps0 = ds.Scan0, pd0 = dd.Scan0;
            int ss = ds.Stride, sd = dd.Stride;
            Parallel.For(0, h, y =>
            {
                byte* ps = (byte*)ps0.ToPointer() + (y + sy) * ss + sx * 4;
                byte* pd = (byte*)pd0.ToPointer() + y * sd;
                int n = w * 4;
                for (int i = 0; i < n; i++) pd[i] = ps[i];
            });
            src.UnlockBits(ds);
            dest.UnlockBits(dd);
        }

        // Blend a over b by alpha (0..255) into dst, all screen-sized.
        unsafe void Blend(Bitmap a, Bitmap b, int alpha, Bitmap dst)
        {
            int w = screenW, h = screenH;
            BitmapData da = a.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            BitmapData db = b.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            BitmapData dd = dst.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
            IntPtr pa0 = da.Scan0, pb0 = db.Scan0, pd0 = dd.Scan0;
            int sa = da.Stride, sb = db.Stride, sd = dd.Stride;
            int ia = 256 - alpha;
            Parallel.For(0, h, y =>
            {
                byte* pa = (byte*)pa0.ToPointer() + y * sa;
                byte* pb = (byte*)pb0.ToPointer() + y * sb;
                byte* pd = (byte*)pd0.ToPointer() + y * sd;
                int n = w * 4;
                for (int i = 0; i < n; i++)
                    pd[i] = (byte)((pa[i] * ia + pb[i] * alpha) >> 8);
            });
            a.UnlockBits(da);
            b.UnlockBits(db);
            dst.UnlockBits(dd);
        }

        [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleDC2(IntPtr hdc);
        static IntPtr presentBmp = IntPtr.Zero, presentDC = IntPtr.Zero, presentOld = IntPtr.Zero;
        static Bitmap presentSrc;
        public static bool UseBitBlt = Environment.GetEnvironmentVariable("FB_BITBLT") != "0";

        // Present a screen-sized bitmap to a Graphics using BitBlt with a cached HBITMAP refreshed by SetDIBits? 
        public static void Present(Graphics g, Bitmap bmp)
        {
            if (!UseBitBlt) { g.DrawImageUnscaled(bmp, 0, 0); return; }
            IntPtr hb = bmp.GetHbitmap();
            IntPtr hd = g.GetHdc();
            IntPtr hs = CreateCompatibleDC(hd);
            IntPtr old = SelectObject(hs, hb);
            BitBlt(hd, 0, 0, bmp.Width, bmp.Height, hs, 0, 0, SRCCOPY);
            SelectObject(hs, old);
            DeleteDC(hs);
            g.ReleaseHdc(hd);
            DeleteObject(hb);
        }


        int[] dmapX0, dmapX1, dmapWX;
        // Upscale the 1/8 composite straight to the screen-sized frame with bilinear sampling, cropped by (sx, sy) in full-res padded pixels.
        unsafe void UpscaleDirect(Bitmap srcBmp, Bitmap dst, int sx, int sy)
        {
            int sw = srcBmp.Width, sh = srcBmp.Height;
            int dw = screenW, dh = screenH;
            const int F = 8; // full-res pixels per small pixel (Scale)
            if (sx < 0) sx = 0;
            if (sy < 0) sy = 0;
            if (sx > glassFull.Width - dw) sx = glassFull.Width - dw;
            if (sy > glassFull.Height - dh) sy = glassFull.Height - dh;
            if (dmapX0 == null)
            {
                dmapX0 = new int[dw]; dmapX1 = new int[dw]; dmapWX = new int[dw];
            }
            for (int x = 0; x < dw; x++)
            {
                float fx = (x + sx + 0.5f) / F - 0.5f;
                int x0 = (int)Math.Floor(fx);
                float wx = fx - x0;
                int x1 = x0 + 1;
                if (x0 < 0) { x0 = 0; wx = 0; }
                if (x1 >= sw) x1 = sw - 1;
                if (x0 >= sw) { x0 = sw - 1; }
                dmapX0[x] = x0 * 4; dmapX1[x] = x1 * 4; dmapWX[x] = (int)(wx * 256f + 0.5f);
            }
            BitmapData sd = srcBmp.LockBits(new Rectangle(0, 0, sw, sh), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            BitmapData dd = dst.LockBits(new Rectangle(0, 0, dw, dh), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
            IntPtr sp0 = sd.Scan0, dp0 = dd.Scan0;
            int ss = sd.Stride, ds = dd.Stride;
            int[] mx0 = dmapX0, mx1 = dmapX1, mw = dmapWX;
            Parallel.For(0, dh, y =>
            {
                byte* sp = (byte*)sp0.ToPointer();
                byte* dp = (byte*)dp0.ToPointer();
                float fy = (y + sy + 0.5f) / F - 0.5f;
                int y0 = (int)Math.Floor(fy);
                float wyf = fy - y0;
                int y1 = y0 + 1;
                if (y0 < 0) { y0 = 0; wyf = 0; }
                if (y1 >= sh) y1 = sh - 1;
                if (y0 >= sh) y0 = sh - 1;
                int wy = (int)(wyf * 256f + 0.5f);
                byte* row0 = sp + y0 * ss;
                byte* row1 = sp + y1 * ss;
                byte* d = dp + y * ds;
                for (int x = 0; x < dw; x++, d += 4)
                {
                    int i00 = mx0[x];
                    int i10 = mx1[x];
                    int wx = mw[x];
                    int iw = 256 - wx;
                    for (int k = 0; k < 3; k++)
                    {
                        int top = (row0[i00 + k] * iw + row0[i10 + k] * wx) >> 8;
                        int bot = (row1[i00 + k] * iw + row1[i10 + k] * wx) >> 8;
                        d[k] = (byte)((top * (256 - wy) + bot * wy) >> 8);
                    }
                    d[3] = 255;
                }
            });
            srcBmp.UnlockBits(sd);
            dst.UnlockBits(dd);
        }

        public static bool UseDirect = Environment.GetEnvironmentVariable("FB_DIRECT") != "0";

        public void PrepareStills()
        {
            BuildGlassComposite(IntroSeconds, 1.0);
            glassStill = new Bitmap(screenW, screenH, PixelFormat.Format32bppArgb);
            if (UseDirect) UpscaleDirect(smallComposite, glassStill, Pad, Pad);
            else CopyGlass(glassStill, Pad, Pad);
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

        // progress: 0 = sharp desktop, 1 = full glass. t = seconds since start (drives rain, hue, drift).
        // driftAmount: 0..1 scales drift (0 during intro).
        // Hold frames render into 'frame'. Fades write into fadeBuf (crossfade of cached stills).
        public Bitmap RenderFrame(double progress, double t, double driftAmount)
        {
            if (glassStill == null) PrepareStills();
            if (progress >= 0.999)
            {
                BuildGlassComposite(t, 1.0);
                float dx, dy;
                Drift(t, out dx, out dy);
                dx = (float)(dx * driftAmount);
                dy = (float)(dy * driftAmount);
                if (UseDirect) UpscaleDirect(smallComposite, frame, Pad - (int)Math.Round(dx), Pad - (int)Math.Round(dy));
                else CopyGlass(frame, Pad - (int)Math.Round(dx), Pad - (int)Math.Round(dy));
                return frame;
            }
            if (progress <= 0.001)
                return sharpScreen;
            // Fade: crossfade sharp desktop <-> precomputed glass. No rain/blur/upscale per frame.
            int alpha = (int)Math.Round(Math.Max(0.0, Math.Min(1.0, progress)) * 256.0);
            if (alpha > 256) alpha = 256;
            Blend(sharpScreen, glassStill, alpha, fadeBuf);
            return fadeBuf;
        }

        // Exit fade from the exact last displayed frame back to the sharp desktop.
        public Bitmap RenderExit(Bitmap lastShown, double progress, Bitmap dst)
        {
            if (progress <= 0.001) return sharpScreen;
            int alpha = (int)Math.Round(Math.Max(0.0, Math.Min(1.0, progress)) * 256.0);
            if (alpha > 256) alpha = 256;
            Blend(sharpScreen, lastShown, alpha, dst);
            return dst;
        }

        public static Bitmap CloneBitmap(Bitmap b)
        {
            Bitmap c = new Bitmap(b.Width, b.Height, PixelFormat.Format32bppArgb);
            BitmapData s = b.LockBits(new Rectangle(0, 0, b.Width, b.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            BitmapData d = c.LockBits(new Rectangle(0, 0, c.Width, c.Height), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
            int n = Math.Min(Math.Abs(s.Stride), Math.Abs(d.Stride)) * b.Height;
            byte[] buf = new byte[n];
            Marshal.Copy(s.Scan0, buf, 0, n);
            Marshal.Copy(buf, 0, d.Scan0, n);
            b.UnlockBits(s);
            c.UnlockBits(d);
            return c;
        }

        public void Dispose()
        {
            if (levels != null)
            {
                for (int i = 0; i < levels.Length; i++)
                    if (levels[i] != null) levels[i].Dispose();
                levels = null;
            }
            if (frame != null) frame.Dispose();
            if (rainBig != null) rainBig.Dispose();
            if (smallDesktop != null) smallDesktop.Dispose();
            if (smallComposite != null) smallComposite.Dispose();
            if (glassSmall != null) glassSmall.Dispose();
        }
    }

    sealed class BlurForm : Form
    {
        const int MoveThreshold = 12;
        const double IntroSeconds = Renderer.IntroSeconds;
        const double ExitSeconds = Renderer.ExitSeconds;

        [DllImport("winmm.dll")] static extern uint timeBeginPeriod(uint p);
        [DllImport("winmm.dll")] static extern uint timeEndPeriod(uint p);
        [DllImport("dwmapi.dll")] static extern int DwmFlush();

        Renderer renderer;
        readonly Stopwatch clock = Stopwatch.StartNew();
        Point mouseStart;
        bool mouseArmed;
        bool closingAnim;
        bool finished;
        double progress;
        double exitFrom;
        double exitStartT;
        double introStartT;
        double holdStartT = -1;
        Bitmap lastShown;
        Bitmap exitSource;
        Bitmap exitTarget;
        Bitmap presented;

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
            using (Bitmap shot = Renderer.Capture(vs))
            {
                renderer = new Renderer(shot);
            }
            // Precompute the glass still before the window appears, so the first painted frame is the sharp desktop
            // and the fade never waits on the expensive blur.
            renderer.PrepareStills();
            presented = renderer.sharpScreen;
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            mouseStart = Cursor.Position;
            mouseArmed = true;
            progress = 0;
            Activate();
            Update(); // paint the sharp desktop immediately
            introStartT = clock.Elapsed.TotalSeconds;
            timeBeginPeriod(1);
            try { RunLoop(); }
            finally { timeEndPeriod(1); }
        }

        void RunLoop()
        {
            while (!finished && !IsDisposed)
            {
                long frameStart = Stopwatch.GetTimestamp();
                Application.DoEvents();
                if (finished || IsDisposed) break;
                double now = clock.Elapsed.TotalSeconds;
                Bitmap next;
                bool fading;
                if (!closingAnim)
                {
                    double el = now - introStartT;
                    progress = Math.Min(1.0, el / IntroSeconds);
                    if (progress >= 1.0 && holdStartT < 0) holdStartT = now;
                    double driftAmount = 0;
                    if (holdStartT >= 0) driftAmount = Math.Min(1.0, (now - holdStartT) / 3.0);
                    next = renderer.RenderFrame(progress, now - introStartT, driftAmount);
                    fading = progress < 1.0;
                }
                else
                {
                    double tt = Math.Min(1.0, (now - exitStartT) / ExitSeconds);
                    progress = exitFrom * (1.0 - tt);
                    if (tt >= 1.0)
                    {
                        presented = renderer.sharpScreen;
                        Invalidate();
                        Update();
                        Finish();
                        break;
                    }
                    next = renderer.RenderExit(exitSource, progress, exitTarget);
                    fading = true;
                }
                if (!ReferenceEquals(next, presented))
                {
                    presented = next;
                    Invalidate();
                    Update();
                }
                lastShown = presented;

                // fades at the monitor refresh (~144 Hz target, paced to vsync via DwmFlush), hold at 60 fps
                double target = fading ? 1.0 / 120.0 : 1.0 / 60.0;
                if (fading)
                {
                    try { DwmFlush(); } catch { }
                }
                while (true)
                {
                    double spent = (Stopwatch.GetTimestamp() - frameStart) / (double)Stopwatch.Frequency;
                    if (spent >= target) break;
                    if (target - spent > 0.002) System.Threading.Thread.Sleep(1);
                    else System.Threading.Thread.SpinWait(50);
                    if (finished) break;
                }
            }
        }

        void BeginExit()
        {
            if (finished || closingAnim) return;
            closingAnim = true;
            exitFrom = progress;
            exitStartT = clock.Elapsed.TotalSeconds;
            // fade from exactly what is on screen now
            // No copy: the exit blend writes into whichever buffer is not the one on screen.
            exitSource = lastShown == null ? renderer.sharpScreen : lastShown;
            exitTarget = ReferenceEquals(exitSource, renderer.frame) ? renderer.fadeBuf : renderer.frame;
        }

        void Finish()
        {
            if (finished) return;
            finished = true;
            Close();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            if (renderer == null || presented == null) { g.Clear(Color.Black); return; }
            g.CompositingMode = CompositingMode.SourceCopy;
            g.DrawImageUnscaled(presented, 0, 0);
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
            finished = true;
            Cursor.Show();
            if (renderer != null) renderer.Dispose();
            base.OnFormClosed(e);
        }
    }

    // Off-screen testing. Renders into bitmaps only; no window is created or shown.
    static class Offscreen
    {
        static Bitmap LoadDesktop(string path, StringBuilder log)
        {
            if (!string.IsNullOrEmpty(path) && File.Exists(path))
            {
                using (Bitmap b = new Bitmap(path))
                {
                    log.AppendLine("desktop: " + path + " " + b.Width + "x" + b.Height);
                    return new Bitmap(b);
                }
            }
            Rectangle vs = SystemInformation.VirtualScreen;
            log.AppendLine("desktop: captured virtual screen " + vs.Width + "x" + vs.Height + " (read only, nothing displayed)");
            return Renderer.Capture(vs);
        }

        static void SaveSmall(Bitmap bmp, string path, int w)
        {
            int h = (int)Math.Round(bmp.Height * (double)w / bmp.Width);
            using (Bitmap s = new Bitmap(w, h, PixelFormat.Format32bppArgb))
            {
                using (Graphics g = Graphics.FromImage(s))
                {
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.DrawImage(bmp, new Rectangle(0, 0, w, h));
                }
                s.Save(path, ImageFormat.Png);
            }
        }

        static double MeanLuma(Bitmap bmp)
        {
            BitmapData d = bmp.LockBits(new Rectangle(0, 0, bmp.Width, bmp.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            byte[] px = new byte[d.Stride * bmp.Height];
            Marshal.Copy(d.Scan0, px, 0, px.Length);
            bmp.UnlockBits(d);
            double sum = 0; long n = 0;
            for (int y = 0; y < bmp.Height; y += 2)
                for (int x = 0; x < bmp.Width; x += 2)
                {
                    int i = y * d.Stride + x * 4;
                    sum += 0.0722 * px[i] + 0.7152 * px[i + 1] + 0.2126 * px[i + 2];
                    n++;
                }
            return sum / n;
        }

        public static void Render(string outDir, string desktop)
        {
            StringBuilder log = new StringBuilder();
            using (Bitmap shot = LoadDesktop(desktop, log))
            using (Renderer r = new Renderer(shot))
            {
                shot.Save(Path.Combine(outDir, "desktop.png"), ImageFormat.Png);
                log.AppendLine("desktop mean luma: " + MeanLuma(shot).ToString("F2", CultureInfo.InvariantCulture));
                // intro
                double[] introT = { 0.0, 0.45, 0.9, 1.35, 1.8 };
                foreach (double tt in introT)
                {
                    double p = Math.Min(1.0, tt / Renderer.IntroSeconds);
                    Bitmap bi = r.RenderFrame(p, tt, 0);
                    SaveSmall(bi, Path.Combine(outDir, "intro_" + tt.ToString("F2", CultureInfo.InvariantCulture) + ".png"), 1280);
                }
                // hold frames at several times
                double[] holdT = { 5, 20, 60, 150, 300 };
                foreach (double tt in holdT)
                {
                    Bitmap bh = r.RenderFrame(1.0, tt, 1.0);
                    SaveSmall(bh, Path.Combine(outDir, "hold_" + tt.ToString("F0", CultureInfo.InvariantCulture) + ".png"), 2560);
                    log.AppendLine("hold t=" + tt + " mean luma: " + MeanLuma(bh).ToString("F2", CultureInfo.InvariantCulture));
                }
                Bitmap bf = r.RenderFrame(1.0, 20, 1.0);
                bf.Save(Path.Combine(outDir, "hold_full.png"), ImageFormat.Png);
                bf.Save(Path.Combine(outDir, "preview-glass2.png"), ImageFormat.Png);
                // exit
                double[] exitP = { 0.66, 0.33 };
                foreach (double p in exitP)
                {
                    Bitmap be = r.RenderExit(bf, p, r.fadeBuf);
                    SaveSmall(be, Path.Combine(outDir, "exit_" + p.ToString("F2", CultureInfo.InvariantCulture) + ".png"), 1280);
                }

                // CPU timing: full hold frames, as the live screensaver would draw them
                Process proc = Process.GetCurrentProcess();
                for (int i = 0; i < 5; i++) r.RenderFrame(1.0, 40 + i * 0.033, 1.0);
                TimeSpan c0 = proc.TotalProcessorTime;
                Stopwatch sw = Stopwatch.StartNew();
                int frames = 90;
                using (Bitmap tmpKeep = new Bitmap(r.screenW, r.screenH, PixelFormat.Format32bppArgb))
                using (Graphics tgKeep = Graphics.FromImage(tmpKeep))
                for (int i = 0; i < frames; i++)
                {
                    r.RenderFrame(1.0, 40 + i * 0.033, 1.0);
                    long z0 = Stopwatch.GetTimestamp();
                    Renderer.Present(tgKeep, r.frame);
                    Renderer.TPresent += (Stopwatch.GetTimestamp() - z0) * 1000.0 / Stopwatch.Frequency;
                    // include the present step (copy frame to a target) to mimic painting
                }
                sw.Stop();
                TimeSpan c1 = proc.TotalProcessorTime;
                double cpuMs = (c1 - c0).TotalMilliseconds / frames;
                double wallMs = sw.Elapsed.TotalMilliseconds / frames;
                log.AppendLine("hold frame render: cpu " + cpuMs.ToString("F1", CultureInfo.InvariantCulture) + " ms/frame, wall " + wallMs.ToString("F1", CultureInfo.InvariantCulture) + " ms/frame");
                log.AppendLine("estimated CPU at 30 fps: " + (cpuMs * 30 / 10).ToString("F1", CultureInfo.InvariantCulture) + "% of one core (render only)");
                log.AppendLine("stages ms: rain " + (Renderer.TRain / 95).ToString("F1") + " blur " + (Renderer.TBlur / 95).ToString("F1") + " grade " + (Renderer.TGrade / 95).ToString("F1") + " up " + (Renderer.TUp / 95).ToString("F1") + " grain " + (Renderer.TGrain / 95).ToString("F1"));
                log.AppendLine("present copy ms: " + (Renderer.TPresent / 90).ToString("F1"));
                double fadeCpu, fadeWall;
                {
                    for (int i = 0; i < 5; i++) r.RenderFrame(0.5, 1.0, 0);
                    TimeSpan f0 = proc.TotalProcessorTime;
                    Stopwatch fw = Stopwatch.StartNew();
                    int ff = 120;
                    using (Bitmap tmpKeep2 = new Bitmap(r.screenW, r.screenH, PixelFormat.Format32bppArgb))
                    using (Graphics tgKeep2 = Graphics.FromImage(tmpKeep2))
                    for (int i = 0; i < ff; i++)
                    {
                        Bitmap fb = r.RenderFrame((i % 100) / 100.0 * 0.98 + 0.01, 1.0, 0);
                        Renderer.Present(tgKeep2, fb);
                    }
                    fw.Stop();
                    TimeSpan f1 = proc.TotalProcessorTime;
                    fadeCpu = (f1 - f0).TotalMilliseconds / ff;
                    fadeWall = fw.Elapsed.TotalMilliseconds / ff;
                    log.AppendLine("fade frame (crossfade + present copy): cpu " + fadeCpu.ToString("F2", CultureInfo.InvariantCulture) + " ms, wall " + fadeWall.ToString("F2", CultureInfo.InvariantCulture) + " ms");
                    f0 = proc.TotalProcessorTime;
                    fw = Stopwatch.StartNew();
                    for (int i = 0; i < ff; i++) r.RenderExit(bf, 0.5, r.fadeBuf);
                    fw.Stop();
                    f1 = proc.TotalProcessorTime;
                    log.AppendLine("exit fade frame (blend only): cpu " + ((f1 - f0).TotalMilliseconds / ff).ToString("F2", CultureInfo.InvariantCulture) + " ms, wall " + (fw.Elapsed.TotalMilliseconds / ff).ToString("F2", CultureInfo.InvariantCulture) + " ms");
                }
                log.AppendLine("working set MB: " + (proc.WorkingSet64 / 1048576));
            }
            File.WriteAllText(Path.Combine(outDir, "render-log.txt"), log.ToString());
        }

        // Exposure simulation over one or more 10-minute windows.
        // Accumulates the light of every rendered frame per pixel (downsampled by block averaging)
        // and reports deviation across the panel.
        public static void Simulate(string outDir, string desktop)
        {
            StringBuilder log = new StringBuilder();
            using (Bitmap shot = LoadDesktop(desktop, log))
            using (Renderer r = new Renderer(shot))
            {
                int W = r.screenW, H = r.screenH;
                int block = 8;
                int gw = W / block, gh = H / block;
                double fps = 5.0;
                double dt = 1.0 / fps;
                int windows = 2;
                double total = SquareRain.BalanceWindow * windows;
                int steps = (int)Math.Round(total / dt);
                double[] accWin = new double[gw * gh * 3 * windows];
                double[] accAll = new double[gw * gh * 3];
                byte[] px = new byte[0];
                int stride = 0;
                Stopwatch sw = Stopwatch.StartNew();
                for (int s = 0; s < steps; s++)
                {
                    double t = s * dt;
                    r.RenderFrame(1.0, t, 1.0);
                    BitmapData d = r.frame.LockBits(new Rectangle(0, 0, W, H), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
                    stride = d.Stride;
                    if (px.Length != stride * H) px = new byte[stride * H];
                    Marshal.Copy(d.Scan0, px, 0, px.Length);
                    r.frame.UnlockBits(d);
                    int win = (int)(t / SquareRain.BalanceWindow);
                    if (win >= windows) win = windows - 1;
                    int baseW = win * gw * gh * 3;
                    for (int by = 0; by < gh; by++)
                    {
                        for (int bx = 0; bx < gw; bx++)
                        {
                            int sb = 0, sg = 0, sr = 0;
                            for (int y = by * block; y < by * block + block; y++)
                            {
                                int row = y * stride + bx * block * 4;
                                for (int x = 0; x < block; x++, row += 4)
                                {
                                    sb += px[row]; sg += px[row + 1]; sr += px[row + 2];
                                }
                            }
                            int gi = (by * gw + bx) * 3;
                            double n = block * block;
                            accWin[baseW + gi] += sb / n; accWin[baseW + gi + 1] += sg / n; accWin[baseW + gi + 2] += sr / n;
                            accAll[gi] += sb / n; accAll[gi + 1] += sg / n; accAll[gi + 2] += sr / n;
                        }
                    }
                    if (s % 600 == 0)
                        File.WriteAllText(Path.Combine(outDir, "simulate-progress.txt"), "step " + s + "/" + steps + " elapsed " + sw.Elapsed.TotalSeconds.ToString("F0") + "s");
                }
                log.AppendLine("simulated " + total + " s at " + fps + " fps, " + steps + " frames, block " + block + "x" + block + ", grid " + gw + "x" + gh);
                string[] names = { "B", "G", "R" };
                for (int w = 0; w < windows; w++)
                {
                    int baseW = w * gw * gh * 3;
                    log.AppendLine("== window " + w + " (" + (w * 10) + "-" + ((w + 1) * 10) + " min)");
                    for (int k = 0; k < 3; k++)
                        Report(log, "  channel " + names[k], accWin, baseW, k, gw, gh);
                    ReportLum(log, "  luminance", accWin, baseW, gw, gh);
                }
                log.AppendLine("== both windows combined");
                ReportLum(log, "  luminance", accAll, 0, gw, gh);

                // exposure map image (luminance, normalized)
                using (Bitmap map = new Bitmap(gw, gh, PixelFormat.Format32bppArgb))
                {
                    double mn = double.MaxValue, mx = double.MinValue;
                    double[] lum = new double[gw * gh];
                    for (int i = 0; i < gw * gh; i++)
                    {
                        lum[i] = 0.0722 * accAll[i * 3] + 0.7152 * accAll[i * 3 + 1] + 0.2126 * accAll[i * 3 + 2];
                        mn = Math.Min(mn, lum[i]); mx = Math.Max(mx, lum[i]);
                    }
                    for (int y = 0; y < gh; y++)
                        for (int x = 0; x < gw; x++)
                        {
                            double v = (lum[y * gw + x] - mn) / Math.Max(1e-9, mx - mn);
                            int c = (int)(v * 255);
                            map.SetPixel(x, y, Color.FromArgb(c, c, c));
                        }
                    map.Save(Path.Combine(outDir, "exposure-map-normalized.png"), ImageFormat.Png);
                    log.AppendLine("exposure map (normalized min..max to 0..255) saved; min " + mn.ToString("F1") + " max " + mx.ToString("F1"));
                }
                // raw column profile
                StringBuilder csv = new StringBuilder();
                csv.AppendLine("col,B,G,R,lum");
                for (int x = 0; x < gw; x++)
                {
                    double b = 0, g = 0, rr = 0;
                    for (int y = 0; y < gh; y++)
                    {
                        int i = (y * gw + x) * 3;
                        b += accAll[i]; g += accAll[i + 1]; rr += accAll[i + 2];
                    }
                    csv.AppendLine(x + "," + b.ToString("F1", CultureInfo.InvariantCulture) + "," + g.ToString("F1", CultureInfo.InvariantCulture) + "," + rr.ToString("F1", CultureInfo.InvariantCulture) + "," + (0.0722 * b + 0.7152 * g + 0.2126 * rr).ToString("F1", CultureInfo.InvariantCulture));
                }
                File.WriteAllText(Path.Combine(outDir, "column-exposure.csv"), csv.ToString());
                log.AppendLine("elapsed s: " + sw.Elapsed.TotalSeconds.ToString("F0"));
            }
            File.WriteAllText(Path.Combine(outDir, "simulate-log.txt"), log.ToString());
        }

        static void Stats(double[] v, out double mean, out double min, out double max, out double sd)
        {
            mean = 0; min = double.MaxValue; max = double.MinValue;
            foreach (double x in v) { mean += x; min = Math.Min(min, x); max = Math.Max(max, x); }
            mean /= v.Length;
            double s = 0;
            foreach (double x in v) s += (x - mean) * (x - mean);
            sd = Math.Sqrt(s / v.Length);
        }

        static void Report(StringBuilder log, string label, double[] acc, int baseIdx, int k, int gw, int gh)
        {
            double[] cells = new double[gw * gh];
            double[] cols = new double[gw];
            double[] rowsA = new double[gh];
            for (int y = 0; y < gh; y++)
                for (int x = 0; x < gw; x++)
                {
                    double v = acc[baseIdx + (y * gw + x) * 3 + k];
                    cells[y * gw + x] = v;
                    cols[x] += v / gh;
                    rowsA[y] += v / gw;
                }
            Emit(log, label, cells, cols, rowsA);
        }

        static void ReportLum(StringBuilder log, string label, double[] acc, int baseIdx, int gw, int gh)
        {
            double[] cells = new double[gw * gh];
            double[] cols = new double[gw];
            double[] rowsA = new double[gh];
            for (int y = 0; y < gh; y++)
                for (int x = 0; x < gw; x++)
                {
                    int i = baseIdx + (y * gw + x) * 3;
                    double v = 0.0722 * acc[i] + 0.7152 * acc[i + 1] + 0.2126 * acc[i + 2];
                    cells[y * gw + x] = v;
                    cols[x] += v / gh;
                    rowsA[y] += v / gw;
                }
            Emit(log, label, cells, cols, rowsA);
        }

        static void Emit(StringBuilder log, string label, double[] cells, double[] cols, double[] rowsA)
        {
            double m, mn, mx, sd, cm, cmn, cmx, csd, rm, rmn, rmx, rsd;
            Stats(cells, out m, out mn, out mx, out sd);
            Stats(cols, out cm, out cmn, out cmx, out csd);
            Stats(rowsA, out rm, out rmn, out rmx, out rsd);
            Func<double, double, string> pct = (a, b) => ((a / b - 1) * 100).ToString("+0.00;-0.00", CultureInfo.InvariantCulture) + "%";
            log.AppendLine(label + ": mean " + m.ToString("F1", CultureInfo.InvariantCulture)
                + " | cells min " + pct(mn, m) + " max " + pct(mx, m) + " sd " + (sd / m * 100).ToString("F2", CultureInfo.InvariantCulture) + "%"
                + " | columns min " + pct(cmn, cm) + " max " + pct(cmx, cm) + " sd " + (csd / cm * 100).ToString("F2", CultureInfo.InvariantCulture) + "%"
                + " | rows min " + pct(rmn, rm) + " max " + pct(rmx, rm) + " sd " + (rsd / rm * 100).ToString("F2", CultureInfo.InvariantCulture) + "%");
        }
    }
}
