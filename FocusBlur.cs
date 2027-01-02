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
            Settings.Load();
            SetProcessDPIAware();
            string arg = args.Length > 0 ? args[0].Trim().ToLowerInvariant() : "/s";
            // Hidden off-screen modes: never create a window.
            //   /render <outdir> [desktop.png]   preview frames (intro, hold, simulated exit) + CPU timing
            //   /simulate <outdir> [desktop.png] 20-minute exposure-uniformity simulation (two 10-min windows)
            if (arg == "/presenttest" || arg == "-presenttest")
            {
                string outDir = args.Length > 1 ? args[1] : Path.Combine(Path.GetTempPath(), "FocusBlurPresent");
                string desktop = args.Length > 2 ? args[2] : null;
                try { Directory.CreateDirectory(outDir); Offscreen.PresentTest(outDir, desktop); }
                catch (Exception ex) { try { File.WriteAllText(Path.Combine(outDir, "error.txt"), ex.ToString()); } catch { } }
                return;
            }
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
                string setup = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "FocusBlurSetup.exe");
                if (!File.Exists(setup))
                    setup = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FocusBlur\\FocusBlurSetup.exe");
                if (File.Exists(setup))
                {
                    try { Process.Start(setup); return; }
                    catch { }
                }
                MessageBox.Show("Focus Blur: install FocusBlurSetup.exe to change settings", "Focus Blur");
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
    // Rendered at 1/4 screen resolution (Scale = 4) so each cell is a distinct square
    // (5x5 small px = 20x20 screen px) separated by visible gaps (3 small px = 12 screen px)
    // both vertically and horizontally.
    //
    // Time is split into 10-minute windows (BalanceWindow). Within each window:
    //  * Every column runs exactly the same multiset of drops (same speeds, trail lengths,
    //    brightness). Only the order and phase inside each slot are shuffled per column.
    //  * Each drop starts fully above the top and ends fully below the bottom.
    //  * Rainbow hue scroll completes whole cycles per window (90 cycles / 10 min).
    // ----------------------------------------------------------------------------------
    sealed class SquareRain
    {
        public const int Scale = 4;
        public const int PadPx = 96;
        public const double BalanceWindow = 600.0;  // seconds
        readonly int Slots;                          // drops per column per window (configurable density)
        const double HueCyclesPerWindow = 121.0;      // ~0.20 hue/s, 121 whole cycles per 10 min (decorrelates hue from the 10 s slots)
        const double HueOffset = 0.78;               // left edge starts purple
        const int Seed = 0x5EED;

        readonly int sw, sh, cols, rows;
        public int PadSmall;
        readonly int colStep;   // small pixels between columns (4 = 16 screen px, matching glass1 density)
        readonly int cellH;     // small pixels per trail step (4 = 16 screen px)
        readonly byte[] buf;    // BGRA small buffer
        readonly int stride;
        readonly int colOffset; // columns start this many columns left of visible area (pad coverage)
        readonly int colsVisible;

        // Drop variants: speed (cells/s), trail (cells), brightness.
        // 16 px cells (4 small px at Scale=4): physical speed 112-272 px/s, trail 160-416 px (matching glass1).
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
            Slots = Math.Max(1, (int)Math.Round(60.0 * Settings.RainDensity / 100.0));
            PadSmall = Math.Max(4, PadPx / Scale);
            sw = Math.Max(1, screenW / Scale) + PadSmall * 2;
            sh = Math.Max(1, screenH / Scale) + PadSmall * 2;
            stride = sw * 4;
            buf = new byte[stride * sh];
            colStep = 4; // 16 px on screen (matching glass1 density)
            cellH = 4;   // 16 px on screen
            rows = (sh - PadSmall * 2) / cellH + 1;
            colsVisible = (sw - PadSmall * 2) / colStep + 1;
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

        static int VariantFor(int w, int s, int c)
        {
            int block = s / Variants;
            int pos = s % Variants;
            uint h = Key(w, block, c);
            int shift = (int)(h % (uint)Variants);
            int[] strides = { 1, 5 }; // coprime to 6
            int st = strides[(h >> 8) % 2];
            if (((h >> 16) & 1) == 1) st = Variants - st;
            return (shift + pos * st) % Variants;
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

        double SlotPhase(int w, int s, int c, double maxPhase)
        {
            int a = AffineA();
            int b = (int)(Key(w, s, 777) % (uint)cols);
            int stratum = (int)(((long)a * c + b) % cols);
            double jitter = Unit(Key(w, s, c + 1000));
            return (stratum + jitter) / cols * maxPhase;
        }

        // Draw a rounded square centered at (cx, cy) in small-buffer coordinates, with fractional
        // position: each pixel gets the exact area overlap with the square, and corner pixels are
        // softened so the square reads as rounded through the glass.
        void PlotSquareF(double cx, double cy, double w, double h, int r, int g, int b)
        {
            double left = cx - w / 2.0 + PadSmall;
            double top = cy - h / 2.0 + PadSmall;
            double right = left + w;
            double bottom = top + h;
            int x0 = (int)Math.Floor(left), x1 = (int)Math.Ceiling(right);
            int y0 = (int)Math.Floor(top), y1 = (int)Math.Ceiling(bottom);
            if (x0 < 0) x0 = 0;
            if (y0 < 0) y0 = 0;
            if (x1 > sw) x1 = sw;
            if (y1 > sh) y1 = sh;
            double corner = Math.Min(w, h) * 0.32;
            for (int yy = y0; yy < y1; yy++)
            {
                double cy0 = Math.Max(top, yy), cy1 = Math.Min(bottom, yy + 1);
                double covY = cy1 - cy0;
                if (covY <= 0) continue;
                double py = yy + 0.5;
                double dyEdge = Math.Min(py - top, bottom - py);
                int o = yy * stride + x0 * 4;
                for (int xx = x0; xx < x1; xx++, o += 4)
                {
                    double cx0 = Math.Max(left, xx), cx1 = Math.Min(right, xx + 1);
                    double covX = cx1 - cx0;
                    if (covX <= 0) continue;
                    double cov = covX * covY;
                    double px = xx + 0.5;
                    double dxEdge = Math.Min(px - left, right - px);
                    if (dxEdge < corner && dyEdge < corner)
                    {
                        double k = (corner - dxEdge) * (corner - dyEdge) / (corner * corner);
                        cov *= 1.0 - 0.6 * k;
                    }
                    int bb = (int)(b * cov + 0.5), gg = (int)(g * cov + 0.5), rr = (int)(r * cov + 0.5);
                    int nb = buf[o] + bb; buf[o] = (byte)(nb > 255 ? 255 : nb);
                    int ng = buf[o + 1] + gg; buf[o + 1] = (byte)(ng > 255 ? 255 : ng);
                    int nr = buf[o + 2] + rr; buf[o + 2] = (byte)(nr > 255 ? 255 : nr);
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

        void DropsAt(int c, double t, List<Drop> outDrops)
        {
            outDrops.Clear();
            double slotLen = BalanceWindow / Slots;
            double maxDur = MaxDuration();
            double t0 = t - maxDur;
            int sFirst = (int)Math.Floor(t0 / slotLen) - 1;
            int sLast = (int)Math.Floor(t / slotLen);
            for (int sAbs = sFirst; sAbs <= sLast; sAbs++)
            {
                int w = (int)Math.Floor((double)sAbs / Slots);
                int s = sAbs - w * Slots;
                int v = VariantFor(0, s, c);
                double dur = Duration(v);
                double start = sAbs * slotLen + SlotPhase(0, s, c, slotLen);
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
            int padRows = 4;
            return (rows + 2 * padRows + 2 * VarTrail[v] + 2) / VarSpeed[v];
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

        // Raindrop shape: head square (i = 0, bottom) is brighter, slightly larger and a little
        // elongated; trail squares above it taper in size and fade with distance from the head.
        // Squares are taller than before so the gaps are small and the trail reads as one falling drop.
        public const double CellPitch = 4.0;
        public readonly List<double> HeadLog = new List<double>();
        public int TrackColumn = -1;

        // One continuous thin glowing streak per drop: rounded slightly brighter tip at the bottom
        // tapering smoothly upward into a fading tail. Drawn with analytic sub-pixel coverage.
        void PlotDrop(double cx, double headY, double tailLen, double bright, double hue)
        {
            const double headR = 1.45;    // head half-width in small px (~11.6 screen px wide before glass blur)
            const double headRy = 2.4;    // head half-height (slightly elongated rounded tip)
            const double tailTop = 0.30;  // fine tapered tip at top of tail
            double top = headY - tailLen;
            double bottom = headY + headRy;
            int y0 = (int)Math.Floor(top + PadSmall), y1 = (int)Math.Ceiling(bottom + PadSmall);
            if (y0 < 0) y0 = 0;
            if (y1 > sh) y1 = sh;
            double left = cx - headR + PadSmall, right = cx + headR + PadSmall;
            int x0 = (int)Math.Floor(left) - 1, x1 = (int)Math.Ceiling(right) + 1;
            if (x0 < 0) x0 = 0;
            if (x1 > sw) x1 = sw;
            double ccx = cx + PadSmall;
            for (int yy = y0; yy < y1; yy++)
            {
                double py = yy + 0.5 - PadSmall;
                double hw, inten, vcov = 1.0;
                if (py >= headY)
                {
                    double dy = (py - headY) / headRy;
                    if (dy >= 1.0) continue;
                    hw = headR * Math.Sqrt(1.0 - dy * dy);
                    inten = 1.0;
                    double distBottom = bottom - py;
                    if (distBottom < 1.0) vcov = Math.Max(0.0, distBottom);
                }
                else
                {
                    double u = (headY - py) / tailLen; // 0 at head -> 1 at tail tip
                    if (u >= 1.0) continue;
                    hw = tailTop + (headR - tailTop) * Math.Pow(1.0 - u, 0.65);
                    inten = Math.Pow(1.0 - u, 1.25) * 0.85;
                    double distTop = py - top;
                    if (distTop < 1.0) vcov = Math.Max(0.0, distTop);
                }
                if (inten < 0.015) continue;
                int r, g, b;
                double dropValue = Math.Min(1.0, inten * 1.05) * bright;
                if (Settings.ColorMode == "single")
                {
                    r = (int)Math.Round(Settings.RainR * dropValue);
                    g = (int)Math.Round(Settings.RainG * dropValue);
                    b = (int)Math.Round(Settings.RainB * dropValue);
                }
                else if (Settings.ColorMode == "grayscale")
                {
                    r = g = b = (int)Math.Round(255.0 * dropValue);
                }
                else
                {
                    Hsv(hue, dropValue, out r, out g, out b);
                }
                if (py >= headY - headRy * 0.9)
                {
                    double k = 1.0 - Math.Min(1.0, Math.Abs(py - headY) / (headRy * 1.2));
                    if (Settings.ColorMode == "single")
                    {
                        r = Math.Min(255, r + (int)(45 * k * Settings.RainR / 255.0));
                        g = Math.Min(255, g + (int)(45 * k * Settings.RainG / 255.0));
                        b = Math.Min(255, b + (int)(45 * k * Settings.RainB / 255.0));
                    }
                    else
                    {
                        r = Math.Min(255, r + (int)(45 * k)); g = Math.Min(255, g + (int)(45 * k)); b = Math.Min(255, b + (int)(45 * k));
                    }
                }
                int o = yy * stride + x0 * 4;
                for (int xx = x0; xx < x1; xx++, o += 4)
                {
                    double px = xx + 0.5;
                    double d = Math.Abs(px - ccx);
                    double cov = hw + 0.5 - d;
                    if (cov <= 0) continue;
                    if (cov > 1.0) cov = 1.0;
                    cov *= vcov;
                    int bb = (int)(b * cov + 0.5), gg = (int)(g * cov + 0.5), rr = (int)(r * cov + 0.5);
                    int nb = buf[o] + bb; buf[o] = (byte)(nb > 255 ? 255 : nb);
                    int ng = buf[o + 1] + gg; buf[o + 1] = (byte)(ng > 255 ? 255 : ng);
                    int nr = buf[o + 2] + rr; buf[o + 2] = (byte)(nr > 255 ? 255 : nr);
                    buf[o + 3] = 255;
                }
            }
        }

        public void RenderSmall(double t)
        {
            Array.Clear(buf, 0, buf.Length);
            double shift = t * (HueCyclesPerWindow / BalanceWindow);
            int padRows = 4;
            HeadLog.Clear();
            for (int c = 0; c < cols; c++)
            {
                int x = (c - colOffset) * colStep;
                if (x + colStep < -PadSmall || x > sw - PadSmall) continue;
                double cx = x + colStep / 2.0;
                double hue = HueOffset + (x + colStep / 2.0) / Math.Max(1, sw - PadSmall * 2) - shift;
                DropsAt(c, t, tmp);
                for (int di = 0; di < tmp.Count; di++)
                {
                    int v = tmp[di].Variant;
                    int trail = VarTrail[v];
                    double headF = -(trail + padRows) + (t - tmp[di].Start) * VarSpeed[v];
                    double bright = VarBright[v];
                    if (c == TrackColumn) HeadLog.Add((headF * CellPitch + PadSmall) * Scale);
                    double headY = headF * CellPitch + CellPitch / 2.0;
                    double tailLen = (trail + 1) * CellPitch;
                    PlotDrop(cx, headY, tailLen, bright, hue);
                }
            }
        }

        public List<double> HeadsAt(int column, double t)
        {
            TrackColumn = column;
            RenderSmall(t);
            TrackColumn = -1;
            return new List<double>(HeadLog);
        }
    }

    static class Settings
    {
        public static int Grayscale = 0;
        public static int BackgroundDim = 90;
        public static int BlurStrength = 1;
        public static int BorderEnabled = 1;
        public static int ShadowWidth = 165;
        public static int BlackoutTaskbar = 1;
        public static int RainEnabled = 1;
        public static int RainIntensity = 85;
        public static int RainDensity = 100;
        public static string ColorMode = "rainbow";
        public static int RainR = 255;
        public static int RainG = 255;
        public static int RainB = 255;

        static bool loaded;

        public static double BackgroundKeepFactor
        {
            get { return Math.Max(0.0, (100.0 - BackgroundDim) / 10.0); }
        }

        public static void Load()
        {
            if (loaded) return;
            loaded = true;
            try
            {
                string keyPath = "Software\\FocusBlur";
                string overrideKey = Environment.GetEnvironmentVariable("FOCUSBLUR_SETTINGS_KEY");
                if (!string.IsNullOrEmpty(overrideKey)) keyPath = overrideKey;
                using (Microsoft.Win32.RegistryKey key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(keyPath, false))
                {
                    if (key == null) return;
                    Grayscale = ReadInt(key, "Grayscale", Grayscale, 0, 1);
                    BackgroundDim = ReadInt(key, "BackgroundDim", BackgroundDim, 0, 100);
                    BlurStrength = ReadInt(key, "BlurStrength", BlurStrength, 0, 10);
                    BorderEnabled = ReadInt(key, "BorderEnabled", BorderEnabled, 0, 1);
                    ShadowWidth = ReadInt(key, "ShadowWidth", ShadowWidth, 0, 600);
                    BlackoutTaskbar = ReadInt(key, "BlackoutTaskbar", BlackoutTaskbar, 0, 1);
                    RainEnabled = ReadInt(key, "RainEnabled", RainEnabled, 0, 1);
                    RainIntensity = ReadInt(key, "RainIntensity", RainIntensity, 0, 100);
                    RainDensity = ReadInt(key, "RainDensity", RainDensity, 10, 200);

                    string mode = ReadString(key, "ColorMode", ColorMode);
                    mode = mode.Trim().ToLowerInvariant();
                    if (mode == "rainbow" || mode == "single" || mode == "grayscale")
                        ColorMode = mode;

                    int r, g, b;
                    if (TryParseColor(ReadString(key, "RainColor", "#FFFFFF"), out r, out g, out b))
                    {
                        RainR = r;
                        RainG = g;
                        RainB = b;
                    }
                }
            }
            catch { }
        }

        static int ReadInt(Microsoft.Win32.RegistryKey key, string name, int defaultValue, int min, int max)
        {
            try
            {
                object v = key.GetValue(name, null);
                int n;
                if (v is int)
                {
                    n = (int)v;
                }
                else if (v is string)
                {
                    if (!int.TryParse((string)v, NumberStyles.Integer, CultureInfo.InvariantCulture, out n))
                        return defaultValue;
                }
                else
                {
                    return defaultValue;
                }
                if (n < min) n = min;
                if (n > max) n = max;
                return n;
            }
            catch { return defaultValue; }
        }

        static string ReadString(Microsoft.Win32.RegistryKey key, string name, string defaultValue)
        {
            try
            {
                object v = key.GetValue(name, null);
                return v is string ? (string)v : defaultValue;
            }
            catch { return defaultValue; }
        }

        static bool TryParseColor(string text, out int r, out int g, out int b)
        {
            r = 255; g = 255; b = 255;
            if (text == null) return false;
            text = text.Trim();
            if (text.Length != 7 || text[0] != '#') return false;
            int value;
            if (!int.TryParse(text.Substring(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value))
                return false;
            r = (value >> 16) & 255;
            g = (value >> 8) & 255;
            b = value & 255;
            return true;
        }
    }

    // Shared renderer: builds the frosted-glass frames into bitmaps, with no window.
    sealed class Renderer : IDisposable
    {
        public const int Pad = 96;
        public const double IntroSeconds = 1.8;
        public const double ExitSeconds = 0.7;
        public static float RainStrength
        {
            get
            {
                if (Settings.RainEnabled == 0) return 0f;
                return Settings.RainIntensity == 85 ? 0.85f : Settings.RainIntensity / 100.0f;
            }
        }

        // Frosted-glass tuning
        const float Saturation = 1.35f;
        const float TintAmount = 0.10f;
        const float TintR = 0.86f, TintG = 0.90f, TintB = 1.00f;
        const float Luminosity = 0.10f;
        const float LumLevel = 0.55f;
        // Background-only settings. Rain always keeps the v7 BoxBlur(2, 3).
        static int BackgroundBlurRadius { get { return Settings.BlurStrength; } }
        const int BackgroundBlurPasses = 1;
        const float ExtraDim = 0.50f;       // additional reduction of the v7 background
        const float BackgroundKeep = 1f - ExtraDim;
        const double DeskDim = 0.20 * (1.0 - ExtraDim);
        const int GrainAmount = 1; // static +/-1 level, barely perceptible

        // Optional even black frame around all four edges, as thick as the detected taskbar,
        // with a smooth shadow inward and rounded inner corners. Applies only to the background;
        // drops are drawn above it. BorderWidthPx = 0 disables it.
        public static bool BorderEnabled { get { return Settings.BorderEnabled != 0; } }
        public static int BorderWidthPx { get { return Settings.ShadowWidth; } }
        const int FallbackFrameCorePx = 48;
        byte[] rainLayer;
        int layerSX, layerSY;
        public const int BorderCornerRadiusPx = 140;
        byte[] borderMask;           // 0..255 multiplier for the border band, screen sized
        int borderBand;              // pixels from each edge covered by the mask
        int borderLeft, borderTop, borderRight, borderBottom;

        public Bitmap sharpScreen;   // sharp desktop at screen size
        public Bitmap glassStill;    // precomputed full glass frame (rain at t = IntroSeconds, no drift)
        public Bitmap frame;         // hold output
        public Bitmap fadeBuf;       // crossfade output
        public SquareRain rain;
        public readonly int screenW, screenH;

        byte[] deskCache;            // pre-blurred 1/4 desktop bytes (BGRA)
        byte[] compBuf;              // 1/4 composite working buffer
        byte[] blurTmp;              // 1/4 blur scratch buffer
        int smallW, smallH, smallStride;
        byte[] noise;
        const int NoiseSize = 256;
        int[] dmapX0, dmapX1, dmapWX;

        public static double TRain, TBlur, TGrade, TUp, TPresent;

        public Renderer(Bitmap shot)
        {
            screenW = shot.Width;
            screenH = shot.Height;
            sharpScreen = new Bitmap(screenW, screenH, PixelFormat.Format32bppArgb);
            using (Graphics g = Graphics.FromImage(sharpScreen))
                g.DrawImageUnscaled(shot, 0, 0);
            ApplyGrayscale(sharpScreen);

            frame = new Bitmap(screenW, screenH, PixelFormat.Format32bppArgb);
            fadeBuf = new Bitmap(screenW, screenH, PixelFormat.Format32bppArgb);
            rain = new SquareRain(screenW, screenH);
            smallW = rain.Width;
            smallH = rain.Height;
            smallStride = smallW * 4;
            compBuf = new byte[smallStride * smallH];
            blurTmp = new byte[smallStride * smallH];
            noise = BuildNoise();
            BuildBorderMask();

            // Pad sharp desktop, downscale to 1/4, and pre-blur desktop slightly so desktop shapes
            // have an Acrylic/BeamNG ~10 px sigma blur while rain squares stay crisp rounded squares (~5.7 px sigma).
            using (Bitmap sharpPadded = PadImage(shot, Pad))
            using (Bitmap smallDesk = BuildSmallDesktop(sharpPadded, smallW, smallH))
            {
                BitmapData sd = smallDesk.LockBits(new Rectangle(0, 0, smallW, smallH), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
                deskCache = new byte[smallStride * smallH];
                for (int y = 0; y < smallH; y++)
                    Marshal.Copy(IntPtr.Add(sd.Scan0, y * sd.Stride), deskCache, y * smallStride, smallStride);
                smallDesk.UnlockBits(sd);
            }
            BoxBlurBytes(deskCache, blurTmp, smallW, smallH, smallStride, BackgroundBlurRadius, BackgroundBlurPasses);
            // Pre-dim desktop bytes
            double deskDim = DeskDim;
            if (Settings.BackgroundKeepFactor != 1.0)
                deskDim *= Settings.BackgroundKeepFactor;
            for (int i = 0; i < deskCache.Length; i += 4)
            {
                deskCache[i] = (byte)(deskCache[i] * deskDim);
                deskCache[i + 1] = (byte)(deskCache[i + 1] * deskDim);
                deskCache[i + 2] = (byte)(deskCache[i + 2] * deskDim);
                deskCache[i + 3] = 255;
            }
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
                g.CopyFromScreen(vs.Left, vs.Top, 0, 0, shot.Size, CopyPixelOperation.SourceCopy);
            return shot;
        }

        static Bitmap PadImage(Bitmap src, int pad)
        {
            int w = src.Width, h = src.Height;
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

        static double Triangle(double phase)
        {
            double u = phase - Math.Floor(phase);
            return u < 0.5 ? (4.0 * u - 1.0) : (3.0 - 4.0 * u); // -1..+1 linearly
        }

        public static void Drift(double t, out float dx, out float dy)
        {
            // Constant-speed triangle drift over an exact multiple of the 32 px cell pitch (span 64 px = 2 * 32 px).
            // X completes 2 full cycles per 10 min (period 300 s), Y completes 3 (period 200 s).
            // Uniform time at every phase eliminates column/row gap banding on the OLED.
            dx = (float)(Triangle(t / 600.0) * 16.0);
            dy = (float)(Triangle(t / 200.0 + 0.25) * 32.0);
        }

        void BuildGlassComposite(double t)
        {
            long q0 = Stopwatch.GetTimestamp();
            rain.RenderSmall(t);
            long q1 = Stopwatch.GetTimestamp();

            int w = smallW, h = smallH, st = smallStride;
            byte[] rbuf = rain.Buffer;
            byte[] comp = compBuf;
            int rainScale = (int)Math.Round(RainStrength * 256.0);

            Parallel.For(0, h, y =>
            {
                int row = y * st;
                for (int x = 0; x < w; x++)
                {
                    int i = row + x * 4;
                    comp[i] = (byte)((rbuf[i] * rainScale) >> 8);
                    comp[i + 1] = (byte)((rbuf[i + 1] * rainScale) >> 8);
                    comp[i + 2] = (byte)((rbuf[i + 2] * rainScale) >> 8);
                    comp[i + 3] = 255;
                }
            });

            // Rain keeps v7's radius 2, 3 passes at 1/4 resolution.
            BoxBlurBytes(comp, blurTmp, w, h, st, 2, 3);
            long q2 = Stopwatch.GetTimestamp();

            if (borderMask != null) BuildRainLayer();
            GradeAndGrain(comp, w, h, st);
            long q3 = Stopwatch.GetTimestamp();

            double f = 1000.0 / Stopwatch.Frequency;
            TRain += (q1 - q0) * f;
            TBlur += (q2 - q1) * f;
            TGrade += (q3 - q2) * f;
        }

        // Graded drops alone, as they appear over pure black. Used where the frame darkens the background.
        void BuildRainLayer()
        {
            byte[] px = compBuf;
            byte[] dst = rainLayer;
            int w = smallW, h = smallH, stride = smallStride;
            const float fullBase = Luminosity * LumLevel * 255f * 0.35f;
            Parallel.For(0, h, y =>
            {
                int row = y * stride;
                for (int x = 0; x < w; x++)
                {
                    int i = row + x * 4;
                    float b = px[i], g = px[i + 1], r = px[i + 2];
                    int rm = px[i];
                    if (px[i + 1] > rm) rm = px[i + 1];
                    if (px[i + 2] > rm) rm = px[i + 2];
                    if (rm == 0)
                    {
                        dst[i] = 0; dst[i + 1] = 0; dst[i + 2] = 0; dst[i + 3] = 255;
                        continue;
                    }
                    float l = 0.0722f * b + 0.7152f * g + 0.2126f * r;
                    r = l + (r - l) * Saturation;
                    g = l + (g - l) * Saturation;
                    b = l + (b - l) * Saturation;
                    r = r * (1f - TintAmount) + r * TintR * TintAmount;
                    g = g * (1f - TintAmount) + g * TintG * TintAmount;
                    b = b * (1f - TintAmount) + b * TintB * TintAmount;
                    float l2 = 0.0722f * b + 0.7152f * g + 0.2126f * r;
                    float rw = rm >= 40 ? 1f : rm / 40f;
                    float lift = fullBase * rw + Luminosity * (LumLevel * 255f) * 0.65f * l2 / 255f;
                    dst[i] = Clamp(b + lift);
                    dst[i + 1] = Clamp(g + lift);
                    dst[i + 2] = Clamp(r + lift);
                    dst[i + 3] = 255;
                }
            });
        }

        void GradeAndGrain(byte[] px, int w, int h, int stride)
        {
            byte[] nbuf = noise;
            byte[] desk = deskCache;
            const float fullBase = Luminosity * LumLevel * 255f * 0.35f;
            float darkBase = fullBase * BackgroundKeep;
            if (Settings.BackgroundKeepFactor != 1.0)
                darkBase = (float)(darkBase * Settings.BackgroundKeepFactor);
            Parallel.For(0, h, y =>
            {
                int row = y * stride;
                int ny = (y & (NoiseSize - 1)) * NoiseSize;
                for (int x = 0; x < w; x++)
                {
                    int i = row + x * 4;
                    int vb = desk[i] + px[i], vg = desk[i + 1] + px[i + 1], vr = desk[i + 2] + px[i + 2];
                    float b = vb > 255 ? 255 : vb;
                    float g = vg > 255 ? 255 : vg;
                    float r = vr > 255 ? 255 : vr;
                    float l = 0.0722f * b + 0.7152f * g + 0.2126f * r;
                    r = l + (r - l) * Saturation;
                    g = l + (g - l) * Saturation;
                    b = l + (b - l) * Saturation;
                    r = r * (1f - TintAmount) + r * TintR * TintAmount;
                    g = g * (1f - TintAmount) + g * TintG * TintAmount;
                    b = b * (1f - TintAmount) + b * TintB * TintAmount;
                    float l2 = 0.0722f * b + 0.7152f * g + 0.2126f * r;

                    // Deeper black background; restore the original lift where a raindrop is present
                    // so the drop keeps its v7 brightness.
                    int rm = px[i];
                    if (px[i + 1] > rm) rm = px[i + 1];
                    if (px[i + 2] > rm) rm = px[i + 2];
                    float rw = rm >= 40 ? 1f : rm / 40f;
                    float lift = darkBase + (fullBase - darkBase) * rw
                        + Luminosity * (LumLevel * 255f) * 0.65f * l2 / 255f;
                    int gn = (nbuf[ny + (x & (NoiseSize - 1))] - 128) * GrainAmount / 128;
                    if (Settings.BackgroundKeepFactor == 0.0 && rm == 0) gn = 0;
                    r += lift + gn; g += lift + gn; b += lift + gn;
                    px[i] = Clamp(b); px[i + 1] = Clamp(g); px[i + 2] = Clamp(r);
                }
            });
        }

        static unsafe void ApplyGrayscale(Bitmap bmp)
        {
            if (Settings.Grayscale == 0) return;
            BitmapData d = bmp.LockBits(new Rectangle(0, 0, bmp.Width, bmp.Height), ImageLockMode.ReadWrite, PixelFormat.Format32bppArgb);
            try
            {
                IntPtr p0 = d.Scan0;
                int stride = d.Stride;
                int w = bmp.Width, h = bmp.Height;
                Parallel.For(0, h, y =>
                {
                    byte* row = (byte*)p0.ToPointer() + y * stride;
                    for (int x = 0; x < w; x++)
                    {
                        int i = x * 4;
                        double luma = 0.2126 * row[i + 2] + 0.7152 * row[i + 1] + 0.0722 * row[i];
                        byte gray = (byte)Math.Round(luma);
                        row[i] = gray; row[i + 1] = gray; row[i + 2] = gray;
                    }
                });
            }
            finally { bmp.UnlockBits(d); }
        }

        static byte Clamp(float v)
        {
            if (v <= 0) return 0;
            if (v >= 255) return 255;
            return (byte)(v + 0.5f);
        }

        static void BoxBlurBytes(byte[] src, byte[] tmp, int w, int h, int stride, int radius, int passes)
        {
            int win = radius * 2 + 1;
            for (int pass = 0; pass < passes; pass++)
            {
                Parallel.For(0, h, y =>
                {
                    int row = y * stride;
                    int sb = 0, sg = 0, sr = 0;
                    for (int j = -radius; j <= radius; j++)
                    {
                        int xx = j < 0 ? 0 : (j >= w ? w - 1 : j);
                        int p = row + xx * 4;
                        sb += src[p]; sg += src[p + 1]; sr += src[p + 2];
                    }
                    for (int x = 0; x < w; x++)
                    {
                        int o = row + x * 4;
                        tmp[o] = (byte)(sb / win);
                        tmp[o + 1] = (byte)(sg / win);
                        tmp[o + 2] = (byte)(sr / win);
                        tmp[o + 3] = 255;
                        int xo = x - radius; if (xo < 0) xo = 0;
                        int xa = x + radius + 1; if (xa >= w) xa = w - 1;
                        int po = row + xo * 4, pa = row + xa * 4;
                        sb += src[pa] - src[po];
                        sg += src[pa + 1] - src[po + 1];
                        sr += src[pa + 2] - src[po + 2];
                    }
                });
                Parallel.For(0, w, x =>
                {
                    int col = x * 4;
                    int sb = 0, sg = 0, sr = 0;
                    for (int j = -radius; j <= radius; j++)
                    {
                        int yy = j < 0 ? 0 : (j >= h ? h - 1 : j);
                        int p = yy * stride + col;
                        sb += tmp[p]; sg += tmp[p + 1]; sr += tmp[p + 2];
                    }
                    for (int y = 0; y < h; y++)
                    {
                        int o = y * stride + col;
                        src[o] = (byte)(sb / win);
                        src[o + 1] = (byte)(sg / win);
                        src[o + 2] = (byte)(sr / win);
                        src[o + 3] = 255;
                        int yo = y - radius; if (yo < 0) yo = 0;
                        int ya = y + radius + 1; if (ya >= h) ya = h - 1;
                        int po = yo * stride + col, pa = ya * stride + col;
                        sb += tmp[pa] - tmp[po];
                        sg += tmp[pa + 1] - tmp[po + 1];
                        sr += tmp[pa + 2] - tmp[po + 2];
                    }
                });
            }
        }

        // Bilinear upscale from 1/4 composite directly to screen-sized destination, cropped by (sx, sy).
        unsafe void UpscaleDirect(byte[] srcBytes, Bitmap dst, int sx, int sy)
        {
            long q0 = Stopwatch.GetTimestamp();
            int sw = smallW, sh = smallH, ss = smallStride;
            int dw = screenW, dh = screenH;
            const int F = SquareRain.Scale; // 4
            int maxSx = sw * F - dw;
            int maxSy = sh * F - dh;
            if (sx < 0) sx = 0;
            if (sy < 0) sy = 0;
            if (sx > maxSx) sx = maxSx;
            if (sy > maxSy) sy = maxSy;
            layerSX = sx; layerSY = sy;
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
                if (x0 >= sw) x0 = sw - 1;
                dmapX0[x] = x0 * 4; dmapX1[x] = x1 * 4; dmapWX[x] = (int)(wx * 256f + 0.5f);
            }
            BitmapData dd = dst.LockBits(new Rectangle(0, 0, dw, dh), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
            IntPtr dp0 = dd.Scan0;
            int ds = dd.Stride;
            int[] mx0 = dmapX0, mx1 = dmapX1, mw = dmapWX;
            fixed (byte* spFixed = srcBytes)
            {
                IntPtr sp0 = (IntPtr)spFixed;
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
                    int iwy = 256 - wy;
                    byte* row0 = sp + y0 * ss;
                    byte* row1 = sp + y1 * ss;
                    byte* d = dp + y * ds;
                    for (int x = 0; x < dw; x++, d += 4)
                    {
                        int i00 = mx0[x];
                        int i10 = mx1[x];
                        int wx = mw[x];
                        int iw = 256 - wx;
                        int t0 = (row0[i00] * iw + row0[i10] * wx) >> 8;
                        int b0 = (row1[i00] * iw + row1[i10] * wx) >> 8;
                        d[0] = (byte)((t0 * iwy + b0 * wy) >> 8);
                        int t1 = (row0[i00 + 1] * iw + row0[i10 + 1] * wx) >> 8;
                        int b1 = (row1[i00 + 1] * iw + row1[i10 + 1] * wx) >> 8;
                        d[1] = (byte)((t1 * iwy + b1 * wy) >> 8);
                        int t2 = (row0[i00 + 2] * iw + row0[i10 + 2] * wx) >> 8;
                        int b2 = (row1[i00 + 2] * iw + row1[i10 + 2] * wx) >> 8;
                        d[2] = (byte)((t2 * iwy + b2 * wy) >> 8);
                        d[3] = 255;
                    }
                });
            }
            dst.UnlockBits(dd);
            TUp += (Stopwatch.GetTimestamp() - q0) * 1000.0 / Stopwatch.Frequency;
        }

        // Blend a (weight 256-alpha) and b (weight alpha) into dst.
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


        // Taskbar strips in bitmap coordinates (the bitmap is the virtual screen).
        readonly List<Rectangle> taskbars = new List<Rectangle>();
        public string BorderInfo = "";

        void DetectTaskbars()
        {
            taskbars.Clear();
            try
            {
                Rectangle vs = SystemInformation.VirtualScreen;
                if (vs.Width != screenW || vs.Height != screenH)
                {
                    BorderInfo = "taskbar: skipped (image " + screenW + "x" + screenH + " != virtual screen " + vs.Width + "x" + vs.Height + ")";
                    return;
                }
                foreach (Screen sc in Screen.AllScreens)
                {
                    Rectangle b = sc.Bounds, w = sc.WorkingArea;
                    Rectangle t = Rectangle.Empty;
                    if (w.Bottom < b.Bottom) t = new Rectangle(b.Left, w.Bottom, b.Width, b.Bottom - w.Bottom);
                    else if (w.Top > b.Top) t = new Rectangle(b.Left, b.Top, b.Width, w.Top - b.Top);
                    else if (w.Left > b.Left) t = new Rectangle(b.Left, b.Top, w.Left - b.Left, b.Height);
                    else if (w.Right < b.Right) t = new Rectangle(w.Right, b.Top, b.Right - w.Right, b.Height);
                    if (t.IsEmpty) continue;
                    t.Offset(-vs.Left, -vs.Top);
                    t.Intersect(new Rectangle(0, 0, screenW, screenH));
                    if (!t.IsEmpty) taskbars.Add(t);
                }
                BorderInfo = "taskbar strips: " + taskbars.Count;
                foreach (Rectangle t in taskbars) BorderInfo += " [" + t.X + "," + t.Y + " " + t.Width + "x" + t.Height + "]";
            }
            catch (Exception ex) { BorderInfo = "taskbar detection failed: " + ex.Message; }
        }

        // Shadow multiplier: 0 at the edge, near-black for the first ~40 px, then a long soft tail
        // that eases into the scene with no visible band line.
        static double ShadowCurve(double d, double width)
        {
            if (d <= 0) return 0;
            if (d >= width) return 1;
            double u = d / width;
            double x = d / (width * (55.0 / 300.0));
            double v = 1.0 - u;
            double shadow = (1.0 + x) * Math.Exp(-x) * (v * v * v) * (1.0 + 3.0 * u);
            return 1.0 - shadow;
        }

        void BuildBorderMask()
        {
            if (!BorderEnabled) { borderMask = null; return; }
            DetectTaskbars();
            int W = screenW, H = screenH;
            double width = BorderWidthPx;
            double rad = Math.Min(BorderCornerRadiusPx, Math.Min(W, H) / 2.0);

            // Content rectangle: inset equally on all four edges by the taskbar thickness.
            int cl = 0, ct = 0, cr = W, cb = H;
            int tbThick = 0;
            foreach (Rectangle t in taskbars)
            {
                if (t.Width >= t.Height)
                {
                    if (t.Top <= 0) ct = Math.Max(ct, t.Bottom); else cb = Math.Min(cb, t.Top);
                    tbThick = Math.Max(tbThick, t.Height);
                }
                else
                {
                    if (t.Left <= 0) cl = Math.Max(cl, t.Right); else cr = Math.Min(cr, t.Left);
                    tbThick = Math.Max(tbThick, t.Width);
                }
            }
            int core = Settings.BlackoutTaskbar != 0
                ? (tbThick > 0 ? tbThick : FallbackFrameCorePx)
                : 0;
            core = Math.Max(0, Math.Min(core, (Math.Min(W, H) - 2) / 2));
            if (BorderWidthPx <= 0 && core == 0) { borderMask = null; return; }
            cl = core; ct = core; cr = W - core; cb = H - core;
            tbThick = core;
            BorderInfo += " | uniform core: " + core + " px, feather: " + BorderWidthPx + " px";
            rainLayer = new byte[smallStride * smallH];
            borderBand = (int)Math.Ceiling(width) + tbThick + 2;
            int feather = (int)Math.Ceiling(width) + 2;
            borderLeft = Math.Min(W, cl + feather);
            borderTop = Math.Min(H, ct + feather);
            borderRight = Math.Max(0, cr - feather);
            borderBottom = Math.Max(0, cb - feather);
            borderMask = new byte[W * H];
            for (int i = 0; i < borderMask.Length; i++) borderMask[i] = 255;
            double cw = cr - cl, ch = cb - ct;
            double crad = Math.Min(rad, Math.Min(cw, ch) / 2.0);
            for (int y = 0; y < H; y++)
            {
                for (int x = 0; x < W; x++)
                {
                    bool inTaskbar = x < cl || x >= cr || y < ct || y >= cb;
                    if (inTaskbar) { borderMask[y * W + x] = 0; continue; }
                    double px = x + 0.5 - (cl + cw / 2.0);
                    double py = y + 0.5 - (ct + ch / 2.0);
                    double qx = Math.Abs(px) - (cw / 2.0 - crad);
                    double qy = Math.Abs(py) - (ch / 2.0 - crad);
                    double ox = Math.Max(qx, 0.0), oy = Math.Max(qy, 0.0);
                    double sd = Math.Sqrt(ox * ox + oy * oy) + Math.Min(Math.Max(qx, qy), 0.0) - crad;
                    double d = -sd; // distance inward from the content edge (screen edge or taskbar inner edge)
                    borderMask[y * W + x] = (byte)Math.Round(ShadowCurve(d, width) * 255.0);
                }
            }
        }

        unsafe void ApplyBorder(Bitmap bmp)
        {
            if (borderMask == null) return;
            int W = screenW, H = screenH;
            byte[] mask = borderMask;
            byte[] rainPx = rainLayer;
            int sw = smallW, sh = smallH, ss = smallStride;
            int sy = layerSY;
            int[] mx0 = dmapX0, mx1 = dmapX1, mw = dmapWX;
            BitmapData d = bmp.LockBits(new Rectangle(0, 0, W, H), ImageLockMode.ReadWrite, PixelFormat.Format32bppArgb);
            IntPtr p0 = d.Scan0;
            int stride = d.Stride;
            try
            {
                Parallel.For(0, H, y =>
                {
                    byte* row = (byte*)p0.ToPointer() + y * stride;
                    int mr = y * W;
                    float fy = (y + sy + 0.5f) / SquareRain.Scale - 0.5f;
                    int y0 = (int)Math.Floor(fy);
                    float wyf = fy - y0;
                    int y1 = y0 + 1;
                    if (y0 < 0) { y0 = 0; wyf = 0; }
                    if (y1 >= sh) y1 = sh - 1;
                    if (y0 >= sh) y0 = sh - 1;
                    int wy = (int)(wyf * 256f + 0.5f);
                    int iwy = 256 - wy;
                    int r0 = y0 * ss, r1 = y1 * ss;
                    bool edgeRow = y < borderTop || y >= borderBottom;
                    int leftEnd = edgeRow ? W : borderLeft;
                    // Two spans: the left span (or whole edge row), then the right span.
                    for (int span = 0; span < 2; span++)
                    {
                        int start = span == 0 ? 0 : borderRight;
                        int end = span == 0 ? leftEnd : W;
                        if (span == 1 && edgeRow) break;
                        if (span == 1 && start < leftEnd) start = leftEnd;
                        for (int x = start; x < end; x++)
                        {
                            int m = mask[mr + x];
                            if (m == 255) continue;
                            int o = x * 4;
                            int i00 = mx0[x], i10 = mx1[x];
                            int wx = mw[x], iw = 256 - wx;
                            for (int k = 0; k < 3; k++)
                            {
                                int a0 = rainPx[r0 + i00 + k], a1 = rainPx[r0 + i10 + k];
                                int b0 = rainPx[r1 + i00 + k], b1 = rainPx[r1 + i10 + k];
                                int rainValue = 0;
                                if ((a0 | a1 | b0 | b1) != 0)
                                {
                                    int t0 = (a0 * iw + a1 * wx) >> 8;
                                    int t1 = (b0 * iw + b1 * wx) >> 8;
                                    rainValue = (t0 * iwy + t1 * wy) >> 8;
                                }
                                // Darken only the background beneath the drop; keep the drop at full brightness.
                                int v = (row[o + k] * m + rainValue * (255 - m) + 127) / 255;
                                row[o + k] = (byte)v;
                            }
                        }
                    }
                });
            }
            finally { bmp.UnlockBits(d); }
        }

        public void PrepareStills()
        {
            BuildGlassComposite(IntroSeconds);
            if (glassStill == null)
                glassStill = new Bitmap(screenW, screenH, PixelFormat.Format32bppArgb);
            UpscaleDirect(compBuf, glassStill, Pad, Pad);
            ApplyBorder(glassStill);
            ApplyGrayscale(glassStill);
        }

        public Bitmap RenderFrame(double progress, double t, double driftAmount)
        {
            if (glassStill == null) PrepareStills();
            if (progress >= 0.999)
            {
                BuildGlassComposite(t);
                float dx, dy;
                Drift(t, out dx, out dy);
                dx = (float)(dx * driftAmount);
                dy = (float)(dy * driftAmount);
                UpscaleDirect(compBuf, frame, Pad - (int)Math.Round(dx), Pad - (int)Math.Round(dy));
                ApplyBorder(frame);
                ApplyGrayscale(frame);
                return frame;
            }
            if (progress <= 0.001)
                return sharpScreen;
            int alpha = (int)Math.Round(Math.Max(0.0, Math.Min(1.0, progress)) * 256.0);
            if (alpha > 256) alpha = 256;
            Blend(sharpScreen, glassStill, alpha, fadeBuf);
            return fadeBuf;
        }

        // Exit fade: alpha = 1.0 means 100% lastShown, alpha = 0.0 means 100% sharpScreen.
        public Bitmap RenderExit(Bitmap lastShown, double exitAlpha, Bitmap dst)
        {
            if (exitAlpha <= 0.001) return sharpScreen;
            if (exitAlpha >= 0.999) return lastShown;
            int alpha = (int)Math.Round(Math.Max(0.0, Math.Min(1.0, exitAlpha)) * 256.0);
            if (alpha > 256) alpha = 256;
            Blend(sharpScreen, lastShown, alpha, dst);
            return dst;
        }

        public void Dispose()
        {
            if (sharpScreen != null) sharpScreen.Dispose();
            if (glassStill != null) glassStill.Dispose();
            if (frame != null) frame.Dispose();
            if (fadeBuf != null) fadeBuf.Dispose();
        }
    }


    // Presents finished frames straight to a window DC with GDI BitBlt from a 32bpp top-down DIB
    // section. No GDI+ DrawImage, no WM_PAINT, no pixel-format conversion.
    sealed class DibPresenter : IDisposable
    {
        [StructLayout(LayoutKind.Sequential)]
        struct BITMAPINFOHEADER
        {
            public uint biSize;
            public int biWidth;
            public int biHeight;
            public ushort biPlanes;
            public ushort biBitCount;
            public uint biCompression;
            public uint biSizeImage;
            public int biXPelsPerMeter;
            public int biYPelsPerMeter;
            public uint biClrUsed;
            public uint biClrImportant;
        }

        [DllImport("gdi32.dll")] static extern IntPtr CreateDIBSection(IntPtr hdc, ref BITMAPINFOHEADER bmi, uint usage, out IntPtr bits, IntPtr section, uint offset);
        [DllImport("gdi32.dll")] public static extern IntPtr CreateCompatibleDC(IntPtr hdc);
        [DllImport("gdi32.dll")] public static extern bool DeleteDC(IntPtr hdc);
        [DllImport("gdi32.dll")] public static extern IntPtr SelectObject(IntPtr hdc, IntPtr hgdiobj);
        [DllImport("gdi32.dll")] public static extern bool DeleteObject(IntPtr hObject);
        [DllImport("gdi32.dll")] static extern bool BitBlt(IntPtr hdcDest, int x, int y, int w, int h, IntPtr hdcSrc, int sx, int sy, int rop);
        [DllImport("gdi32.dll")] static extern bool SetDIBitsToDevice(IntPtr hdc, int xDest, int yDest, uint w, uint h, int xSrc, int ySrc, uint startScan, uint scanLines, IntPtr bits, ref BITMAPINFOHEADER bmi, uint usage);
        [DllImport("user32.dll")] public static extern IntPtr GetDC(IntPtr hwnd);
        [DllImport("user32.dll")] public static extern int ReleaseDC(IntPtr hwnd, IntPtr hdc);
        [DllImport("user32.dll")] static extern bool ValidateRect(IntPtr hwnd, IntPtr rect);
        const int SRCCOPY = 0x00CC0020;

        readonly int w, h;
        IntPtr dib, bits, memDC, oldObj;
        BITMAPINFOHEADER bmi;

        public IntPtr Bits { get { return bits; } }
        public int Width { get { return w; } }
        public int Height { get { return h; } }

        public DibPresenter(int width, int height)
        {
            w = width; h = height;
            bmi = new BITMAPINFOHEADER();
            bmi.biSize = (uint)Marshal.SizeOf(typeof(BITMAPINFOHEADER));
            bmi.biWidth = w;
            bmi.biHeight = -h; // top-down, same row order as GDI+ bitmaps
            bmi.biPlanes = 1;
            bmi.biBitCount = 32;
            bmi.biCompression = 0;
            dib = CreateDIBSection(IntPtr.Zero, ref bmi, 0, out bits, IntPtr.Zero, 0);
            memDC = CreateCompatibleDC(IntPtr.Zero);
            oldObj = SelectObject(memDC, dib);
        }

        // Copy a 32bpp GDI+ bitmap (screen-sized) into the DIB.
        public void Upload(Bitmap bmp)
        {
            BitmapData d = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            int rowBytes = w * 4;
            if (d.Stride == rowBytes)
            {
                CopyMemory(bits, d.Scan0, (UIntPtr)(long)(rowBytes * h));
            }
            else
            {
                for (int y = 0; y < h; y++)
                    CopyMemory(IntPtr.Add(bits, y * rowBytes), IntPtr.Add(d.Scan0, y * d.Stride), (UIntPtr)rowBytes);
            }
            bmp.UnlockBits(d);
        }

        [DllImport("kernel32.dll", EntryPoint = "RtlMoveMemory")]
        static extern void CopyMemory(IntPtr dest, IntPtr src, UIntPtr count);

        [DllImport("gdi32.dll")] static extern int GetDIBits(IntPtr hdc, IntPtr hbmp, uint start, uint lines, IntPtr bits, ref BITMAPINFOHEADER bmi, uint usage);
        [DllImport("gdi32.dll")] public static extern IntPtr CreateCompatibleBitmap(IntPtr hdc, int w, int h);

        // Force the blit to complete and read back one pixel from the destination (defeats lazy/no-op paths).
        public int ReadBackPixel(IntPtr hdc, int x, int y)
        {
            BITMAPINFOHEADER b = bmi;
            b.biHeight = -1;
            b.biWidth = 1;
            IntPtr buf = Marshal.AllocHGlobal(4);
            // copy 1x1 into a tiny DIB via BitBlt then GetDIBits
            IntPtr oneBits;
            IntPtr one = CreateDIBSection(IntPtr.Zero, ref b, 0, out oneBits, IntPtr.Zero, 0);
            IntPtr dc = CreateCompatibleDC(IntPtr.Zero);
            IntPtr old = SelectObject(dc, one);
            BitBlt(dc, 0, 0, 1, 1, hdc, x, y, SRCCOPY);
            int v = Marshal.ReadInt32(oneBits);
            SelectObject(dc, old);
            DeleteDC(dc);
            DeleteObject(one);
            Marshal.FreeHGlobal(buf);
            return v;
        }

        [DllImport("gdi32.dll")] public static extern uint GetPixel(IntPtr hdc, int x, int y);

        public bool Blit(IntPtr hdc)
        {
            return BitBlt(hdc, 0, 0, w, h, memDC, 0, 0, SRCCOPY);
        }

        // Present to a window: upload + BitBlt, and mark the window validated so WM_PAINT doesn't repaint over it.
        public void PresentToWindow(IntPtr hwnd, Bitmap bmp)
        {
            Upload(bmp);
            IntPtr hdc = GetDC(hwnd);
            Blit(hdc);
            ReleaseDC(hwnd, hdc);
            ValidateRect(hwnd, IntPtr.Zero);
        }

        public void Dispose()
        {
            if (memDC != IntPtr.Zero)
            {
                SelectObject(memDC, oldObj);
                DeleteDC(memDC);
                memDC = IntPtr.Zero;
            }
            if (dib != IntPtr.Zero) { DeleteObject(dib); dib = IntPtr.Zero; }
        }
    }

    // Live performance log written during a real /s run.
    sealed class LivePerf
    {
        readonly string path;
        readonly StringBuilder buf = new StringBuilder();
        string phase = "";
        double phaseStart;
        int frames;
        double sumRender, sumPresent, worst;
        double secStart;
        int secFrames;
        double secRender, secPresent, secWorst;
        readonly Stopwatch clock;

        public LivePerf(string path, Stopwatch clock)
        {
            this.path = path;
            this.clock = clock;
            buf.AppendLine("FocusBlur live perf log, started " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
        }

        public void BeginPhase(string name)
        {
            if (phase.Length > 0) FlushSecond(true);
            if (phase.Length > 0) EndPhase();
            phase = name;
            phaseStart = clock.Elapsed.TotalSeconds;
            frames = 0; sumRender = 0; sumPresent = 0; worst = 0;
            secStart = phaseStart; secFrames = 0; secRender = 0; secPresent = 0; secWorst = 0;
            buf.AppendLine("== " + name);
        }

        public void Frame(double renderMs, double presentMs, double frameMs)
        {
            frames++; sumRender += renderMs; sumPresent += presentMs; worst = Math.Max(worst, frameMs);
            secFrames++; secRender += renderMs; secPresent += presentMs; secWorst = Math.Max(secWorst, frameMs);
            double now = clock.Elapsed.TotalSeconds;
            if (now - secStart >= 1.0) FlushSecond(false);
        }

        void FlushSecond(bool force)
        {
            if (secFrames == 0) { secStart = clock.Elapsed.TotalSeconds; return; }
            double now = clock.Elapsed.TotalSeconds;
            double span = Math.Max(1e-6, now - secStart);
            buf.AppendLine(string.Format(CultureInfo.InvariantCulture,
                "  t={0,6:F2}s fps={1,5:F1} render={2,5:F2}ms present={3,5:F2}ms worstFrame={4,5:F2}ms frames={5}",
                secStart - phaseStart, secFrames / span, secRender / secFrames, secPresent / secFrames, secWorst, secFrames));
            secStart = now; secFrames = 0; secRender = 0; secPresent = 0; secWorst = 0;
        }

        void EndPhase()
        {
            double span = Math.Max(1e-6, clock.Elapsed.TotalSeconds - phaseStart);
            if (frames > 0)
                buf.AppendLine(string.Format(CultureInfo.InvariantCulture,
                    "  summary {0}: {1} frames in {2:F2}s, avg fps {3:F1}, avg render {4:F2} ms, avg present {5:F2} ms, worst frame {6:F2} ms",
                    phase, frames, span, frames / span, sumRender / frames, sumPresent / frames, worst));
        }

        public void Finish(string note)
        {
            if (phase.Length > 0) { FlushSecond(true); EndPhase(); }
            buf.AppendLine(note);
            try { File.WriteAllText(path, buf.ToString()); } catch { }
        }
    }

    sealed class BlurForm : Form
    {
        const int MoveThreshold = 12;
        const double IntroSeconds = Renderer.IntroSeconds;
        const double ExitSeconds = Renderer.ExitSeconds;
        static readonly string PerfLogPath = Path.Combine(Path.GetDirectoryName(System.Reflection.Assembly.GetExecutingAssembly().Location), "live-perf.log");

        [DllImport("winmm.dll")] static extern uint timeBeginPeriod(uint p);
        [DllImport("winmm.dll")] static extern uint timeEndPeriod(uint p);
        [DllImport("user32.dll")] static extern int GetWindowLong(IntPtr hWnd, int nIndex);
        [DllImport("user32.dll")] static extern bool GetClientRect(IntPtr hWnd, out RECT rect);
        [StructLayout(LayoutKind.Sequential)] struct RECT { public int Left, Top, Right, Bottom; }

        Renderer renderer;
        DibPresenter presenter;
        LivePerf perf;
        readonly Stopwatch clock = Stopwatch.StartNew();
        Point mouseStart;
        bool mouseArmed;
        bool closingAnim;
        bool finished;
        double progress;
        double exitStartT;
        double exitDuration;
        double introStartT;
        double holdStartT = -1;
        Bitmap lastShown;
        Bitmap exitSource;
        Bitmap exitTarget;
        Bitmap presented;
        string perfPhase = "";

        public BlurForm()
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            StartPosition = FormStartPosition.Manual;
            BackColor = Color.Black;
            DoubleBuffered = false;
            SetStyle(ControlStyles.Opaque | ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint, true);
            KeyPreview = true;
            Cursor.Hide();

            Rectangle vs = SystemInformation.VirtualScreen;
            Bounds = vs;
            using (Bitmap shot = Renderer.Capture(vs))
            {
                renderer = new Renderer(shot);
            }
            renderer.PrepareStills();
            presented = renderer.sharpScreen;
            lastShown = presented;
            presenter = new DibPresenter(renderer.screenW, renderer.screenH);
            perf = new LivePerf(PerfLogPath, clock);
        }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ExStyle &= ~0x00080000; // no WS_EX_LAYERED
                return cp;
            }
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            mouseStart = Cursor.Position;
            mouseArmed = true;
            progress = 0;
            Activate();
            RECT rc;
            GetClientRect(Handle, out rc);
            int ex = GetWindowLong(Handle, -20);
            presenter.PresentToWindow(Handle, presented); // sharp desktop immediately, no black flash
            introStartT = clock.Elapsed.TotalSeconds;
            perf.BeginPhase("start fade");
            perfPhase = "start fade";
            timeBeginPeriod(1);
            try { RunLoop(); }
            finally
            {
                timeEndPeriod(1);
                perf.Finish(string.Format(CultureInfo.InvariantCulture,
                    "window client {0}x{1}, screen {2}x{3}, exStyle 0x{4:X}, layered={5}",
                    rc.Right - rc.Left, rc.Bottom - rc.Top, renderer.screenW, renderer.screenH, ex, (ex & 0x00080000) != 0));
            }
        }

        void SetPhase(string p)
        {
            if (perfPhase == p) return;
            perfPhase = p;
            perf.BeginPhase(p);
        }

        void Present(Bitmap bmp, out double presentMs, out double uploadMs)
        {
            long a = Stopwatch.GetTimestamp();
            presenter.Upload(bmp);
            long b = Stopwatch.GetTimestamp();
            IntPtr hdc = DibPresenter.GetDC(Handle);
            presenter.Blit(hdc);
            DibPresenter.ReleaseDC(Handle, hdc);
            long c = Stopwatch.GetTimestamp();
            double f = 1000.0 / Stopwatch.Frequency;
            uploadMs = (b - a) * f;
            presentMs = (c - b) * f;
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
                    next = renderer.RenderFrame(progress, el, driftAmount);
                    fading = progress < 1.0;
                    SetPhase(fading ? "start fade" : "hold");
                }
                else
                {
                    double tt = Math.Min(1.0, (now - exitStartT) / exitDuration);
                    double exitAlpha = 1.0 - tt;
                    SetPhase("exit fade");
                    if (tt >= 1.0)
                    {
                        double pm, um;
                        Present(renderer.sharpScreen, out pm, out um);
                        Finish();
                        break;
                    }
                    next = renderer.RenderExit(exitSource, exitAlpha, exitTarget);
                    fading = true;
                }
                long rendered = Stopwatch.GetTimestamp();
                presented = next;
                double presentMs, uploadMs;
                Present(presented, out presentMs, out uploadMs);
                lastShown = presented;
                long done = Stopwatch.GetTimestamp();
                double freq = Stopwatch.Frequency;
                double renderMs = (rendered - frameStart) * 1000.0 / freq; // includes DoEvents
                perf.Frame(renderMs, presentMs + uploadMs, (done - frameStart) * 1000.0 / freq);

                double target = fading ? 1.0 / 120.0 : 1.0 / 60.0;
                while (true)
                {
                    double spent = (Stopwatch.GetTimestamp() - frameStart) / (double)freq;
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
            if (progress <= 0.001)
            {
                Finish();
                return;
            }
            closingAnim = true;
            exitStartT = clock.Elapsed.TotalSeconds;
            exitDuration = progress >= 0.99 ? ExitSeconds : Math.Max(0.15, ExitSeconds * progress);
            exitSource = lastShown == null ? renderer.sharpScreen : lastShown;
            exitTarget = ReferenceEquals(exitSource, renderer.frame) ? renderer.fadeBuf : renderer.frame;
        }

        void Finish()
        {
            if (finished) return;
            finished = true;
            Close();
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (!finished && e.CloseReason == CloseReason.UserClosing)
            {
                e.Cancel = true;
                BeginExit();
                return;
            }
            finished = true;
            base.OnFormClosing(e);
        }

        // Only used if the window is invalidated by the system; the render loop presents directly.
        protected override void OnPaint(PaintEventArgs e)
        {
            if (presenter == null || presented == null) return;
            presenter.Upload(presented);
            IntPtr hdc = e.Graphics.GetHdc();
            presenter.Blit(hdc);
            e.Graphics.ReleaseHdc(hdc);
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
            if (!mouseArmed || closingAnim || finished) return;
            Point now = Cursor.Position;
            if (Math.Abs(now.X - mouseStart.X) > MoveThreshold || Math.Abs(now.Y - mouseStart.Y) > MoveThreshold)
                BeginExit();
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            finished = true;
            Cursor.Show();
            if (presenter != null) presenter.Dispose();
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
            throw new FileNotFoundException("Off-screen test requires an existing desktop image", path);
#pragma warning disable 162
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


        // Measures the real present path without showing anything: creates a hidden popup window
        // positioned far off the virtual screen, renders frames, and presents them with the same
        // DIB upload + BitBlt-to-window-DC calls the live screensaver uses. Also times the old
        // GDI+ DrawImage path to the same hidden window for comparison.
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern IntPtr CreateWindowExW(int exStyle, string cls, string title, int style, int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr inst, IntPtr param);
        [DllImport("user32.dll")] static extern bool DestroyWindow(IntPtr hwnd);
        [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr hwnd);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern IntPtr GetModuleHandleW(string name);

        public static void PresentTest(string outDir, string desktop)
        {
            StringBuilder log = new StringBuilder();
            using (Bitmap shot = LoadDesktop(desktop, log))
            using (Renderer r = new Renderer(shot))
            using (DibPresenter pres = new DibPresenter(shot.Width, shot.Height))
            {
                r.PrepareStills();
                int W = shot.Width, H = shot.Height;
                // WS_POPUP, not visible, far off-screen
                IntPtr hwnd = CreateWindowExW(0x08000000 | 0x00000080, "STATIC", "", unchecked((int)0x90000000), -32000, -32000, W, H, IntPtr.Zero, IntPtr.Zero, GetModuleHandleW(null), IntPtr.Zero);
                log.AppendLine("hidden window hwnd=" + hwnd + " visible=" + (hwnd != IntPtr.Zero && IsWindowVisible(hwnd)) + " size " + W + "x" + H);
                if (hwnd == IntPtr.Zero) { File.WriteAllText(Path.Combine(outDir, "presenttest-log.txt"), log.ToString() + "CreateWindow failed\n"); return; }
                try
                {
                    double f = 1000.0 / Stopwatch.Frequency;
                    Process proc = Process.GetCurrentProcess();
                    // warm up
                    for (int i = 0; i < 5; i++) { Bitmap b = r.RenderFrame(1.0, 10 + i * 0.016, 1.0); pres.PresentToWindow(hwnd, b); }

                    int n = 120;
                    // hold frames: render + DIB present
                    double up = 0, bl = 0, rd = 0;
                    TimeSpan c0 = proc.TotalProcessorTime;
                    Stopwatch sw = Stopwatch.StartNew();
                    for (int i = 0; i < n; i++)
                    {
                        long a = Stopwatch.GetTimestamp();
                        Bitmap b = r.RenderFrame(1.0, 20 + i / 60.0, 1.0);
                        long b1 = Stopwatch.GetTimestamp();
                        pres.Upload(b);
                        long b2 = Stopwatch.GetTimestamp();
                        IntPtr hdc = DibPresenter.GetDC(hwnd);
                        pres.Blit(hdc);
                        DibPresenter.ReleaseDC(hwnd, hdc);
                        long b3 = Stopwatch.GetTimestamp();
                        rd += (b1 - a) * f; up += (b2 - b1) * f; bl += (b3 - b2) * f;
                    }
                    sw.Stop();
                    TimeSpan c1 = proc.TotalProcessorTime;
                    log.AppendLine(string.Format(CultureInfo.InvariantCulture,
                        "hold + DIB BitBlt present: render {0:F2} ms, upload to DIB {1:F2} ms, BitBlt to hidden window DC {2:F2} ms, total {3:F2} ms/frame (wall), cpu {4:F2} ms/frame",
                        rd / n, up / n, bl / n, sw.Elapsed.TotalMilliseconds / n, (c1 - c0).TotalMilliseconds / n));

                    // fade frames: render + DIB present
                    up = bl = rd = 0;
                    sw = Stopwatch.StartNew();
                    for (int i = 0; i < n; i++)
                    {
                        long a = Stopwatch.GetTimestamp();
                        Bitmap b = r.RenderFrame(0.05 + 0.9 * ((i % 50) / 50.0), 1.0, 0);
                        long b1 = Stopwatch.GetTimestamp();
                        pres.Upload(b);
                        long b2 = Stopwatch.GetTimestamp();
                        IntPtr hdc = DibPresenter.GetDC(hwnd);
                        pres.Blit(hdc);
                        DibPresenter.ReleaseDC(hwnd, hdc);
                        long b3 = Stopwatch.GetTimestamp();
                        rd += (b1 - a) * f; up += (b2 - b1) * f; bl += (b3 - b2) * f;
                    }
                    sw.Stop();
                    log.AppendLine(string.Format(CultureInfo.InvariantCulture,
                        "fade + DIB BitBlt present: render {0:F2} ms, upload {1:F2} ms, BitBlt {2:F2} ms, total {3:F2} ms/frame",
                        rd / n, up / n, bl / n, sw.Elapsed.TotalMilliseconds / n));

                    // old path: GDI+ DrawImage to the hidden window via Graphics.FromHwnd
                    double gp = 0;
                    sw = Stopwatch.StartNew();
                    for (int i = 0; i < n; i++)
                    {
                        Bitmap b = r.RenderFrame(1.0, 20 + i / 60.0, 1.0);
                        long a = Stopwatch.GetTimestamp();
                        using (Graphics g = Graphics.FromHwnd(hwnd))
                        {
                            g.CompositingMode = CompositingMode.SourceCopy;
                            g.DrawImageUnscaled(b, 0, 0);
                        }
                        gp += (Stopwatch.GetTimestamp() - a) * f;
                    }
                    sw.Stop();
                    log.AppendLine(string.Format(CultureInfo.InvariantCulture,
                        "old path: GDI+ DrawImageUnscaled to hidden window DC {0:F2} ms/present", gp / n));

                    // verify the hidden-window blit actually landed: compare a pixel of the window with the DIB
                    Bitmap chk = r.RenderFrame(1.0, 33.0, 1.0);
                    pres.PresentToWindow(hwnd, chk);
                    IntPtr whdc = DibPresenter.GetDC(hwnd);
                    int wpix = pres.ReadBackPixel(whdc, 1234, 555);
                    DibPresenter.ReleaseDC(hwnd, whdc);
                    int spix = chk.GetPixel(1234, 555).ToArgb() & 0xFFFFFF;
                    int gpix = (int)DibPresenter.GetPixel(whdc, 1234, 555);
                    log.AppendLine("GetPixel on window DC: 0x" + gpix.ToString("X6"));
                    int blitRet = 0;
                    { pres.Upload(chk); IntPtr hh = DibPresenter.GetDC(hwnd); blitRet = pres.Blit(hh) ? 1 : 0; DibPresenter.ReleaseDC(hwnd, hh); }
                    log.AppendLine("BitBlt return " + blitRet + " lasterr " + Marshal.GetLastWin32Error());
                    log.AppendLine("verify hidden window pixel (1234,555): window 0x" + (wpix & 0xFFFFFF).ToString("X6") + " source 0x" + spix.ToString("X6") + ((wpix & 0xFFFFFF) == spix ? " MATCH" : " MISMATCH"));

                    // memory DC destination (compatible bitmap), for comparison
                    IntPtr sdc = DibPresenter.GetDC(IntPtr.Zero);
                    IntPtr mem = DibPresenter.CreateCompatibleDC(sdc);
                    IntPtr cbmp = DibPresenter.CreateCompatibleBitmap(sdc, W, H);
                    IntPtr oldc = DibPresenter.SelectObject(mem, cbmp);
                    double mb = 0;
                    for (int i = 0; i < n; i++)
                    {
                        long a = Stopwatch.GetTimestamp();
                        pres.Blit(mem);
                        mb += (Stopwatch.GetTimestamp() - a) * f;
                    }
                    int mpix = pres.ReadBackPixel(mem, 1234, 555);
                    log.AppendLine(string.Format(CultureInfo.InvariantCulture, "BitBlt DIB -> memory DC (compatible bitmap) {0:F2} ms/blit, pixel 0x{1:X6}", mb / n, mpix & 0xFFFFFF));
                    DibPresenter.SelectObject(mem, oldc);
                    DibPresenter.DeleteObject(cbmp);
                    DibPresenter.DeleteDC(mem);
                    DibPresenter.ReleaseDC(IntPtr.Zero, sdc);
                    // WM_PAINT-style path: Invalidate + Update on the hidden window is not meaningful without a paint handler here.
                }
                finally
                {
                    DestroyWindow(hwnd);
                }
            }
            File.WriteAllText(Path.Combine(outDir, "presenttest-log.txt"), log.ToString());
        }

        public static void Render(string outDir, string desktop)
        {
            string wearBlack = Environment.GetEnvironmentVariable("FOCUSBLUR_RENDER_WEAR");
            if (!string.IsNullOrEmpty(wearBlack))
            {
                RenderWearCheck(outDir, wearBlack);
                return;
            }
            RenderPreview(outDir, desktop);
        }


        unsafe static void RenderWearCheck(string outDir, string blackPath)
        {
            StringBuilder log = new StringBuilder();
            using (Bitmap shot = LoadDesktop(blackPath, log))
            using (Renderer r = new Renderer(shot))
            {
                int W = r.screenW, H = r.screenH;
                int block = 8, gw = W / block, gh = H / block;
                double[] cols = new double[gw * 3];
                double[] rows = new double[gh * 3];
                Stopwatch sw = Stopwatch.StartNew();
                int steps = 3000; // one complete 10-minute balance window at 5 fps
                for (int step = 0; step < steps; step++)
                {
                    Bitmap bf = r.RenderFrame(1.0, step / 5.0, 1.0);
                    BitmapData d = bf.LockBits(new Rectangle(0, 0, W, H), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
                    IntPtr p0 = d.Scan0;
                    int stride = d.Stride;
                    Parallel.For(0, 4, part =>
                    {
                        int start = gh * part / 4, end = gh * (part + 1) / 4;
                        long[] local = new long[gw * 3];
                        byte* p = (byte*)p0.ToPointer();
                        for (int by = start; by < end; by++)
                        {
                            long rb = 0, rg = 0, rr = 0;
                            for (int y = by * block; y < (by + 1) * block; y++)
                            {
                                byte* q = p + y * stride;
                                for (int bx = 0; bx < gw; bx++)
                                {
                                    int cb = 0, cg = 0, cr = 0;
                                    for (int x = 0; x < block; x++, q += 4)
                                    {
                                        cb += q[0]; cg += q[1]; cr += q[2];
                                    }
                                    int ci = bx * 3;
                                    local[ci] += cb; local[ci + 1] += cg; local[ci + 2] += cr;
                                    rb += cb; rg += cg; rr += cr;
                                }
                            }
                            rows[by * 3] += rb / (double)(gw * block * block);
                            rows[by * 3 + 1] += rg / (double)(gw * block * block);
                            rows[by * 3 + 2] += rr / (double)(gw * block * block);
                        }
                        lock (cols)
                        {
                            for (int k = 0; k < local.Length; k++)
                                cols[k] += local[k] / (double)(gh * block * block);
                        }
                    });
                    bf.UnlockBits(d);
                    if (step % 300 == 0)
                        File.WriteAllText(Path.Combine(outDir, "wear-progress.txt"), step + "/" + steps);
                }
                log.AppendLine("flat-black wear: 600 s at 5 fps, " + steps + " frames, 8 px columns");
                string[] names = { "B", "G", "R" };
                for (int k = 0; k < 4; k++)
                {
                    double[] c = new double[gw];
                    double[] rr = new double[gh];
                    for (int x = 0; x < gw; x++)
                        c[x] = k < 3 ? cols[x * 3 + k] : 0.0722 * cols[x * 3] + 0.7152 * cols[x * 3 + 1] + 0.2126 * cols[x * 3 + 2];
                    for (int y = 0; y < gh; y++)
                        rr[y] = k < 3 ? rows[y * 3 + k] : 0.0722 * rows[y * 3] + 0.7152 * rows[y * 3 + 1] + 0.2126 * rows[y * 3 + 2];
                    Emit(log, "  " + (k < 3 ? "channel " + names[k] : "luminance"), c, c, rr);
                }

                log.AppendLine("== edge vs center (luminance), border width " + Renderer.BorderWidthPx + " px, enabled " + Renderer.BorderEnabled);
                {
                    double[] lumCols = new double[gw];
                    double[] lumRows = new double[gh];
                    for (int x = 0; x < gw; x++) lumCols[x] = 0.0722 * cols[x * 3] + 0.7152 * cols[x * 3 + 1] + 0.2126 * cols[x * 3 + 2];
                    for (int y = 0; y < gh; y++) lumRows[y] = 0.0722 * rows[y * 3] + 0.7152 * rows[y * 3 + 1] + 0.2126 * rows[y * 3 + 2];
                    int[] widths = { 8, 16, 32, 60, 140 };
                    double centerCols = 0; int nc = 0;
                    for (int x = 0; x < gw; x++) { int px = x * block + block / 2; if (px >= 200 && px < W - 200) { centerCols += lumCols[x]; nc++; } }
                    centerCols /= nc;
                    double centerRows = 0; int nr = 0;
                    for (int y = 0; y < gh; y++) { int py = y * block + block / 2; if (py >= 200 && py < H - 200) { centerRows += lumRows[y]; nr++; } }
                    centerRows /= nr;
                    foreach (int wpx in widths)
                    {
                        double e = 0; int ne = 0;
                        for (int x = 0; x < gw; x++) { int px = x * block + block / 2; if (px < wpx || px >= W - wpx) { e += lumCols[x]; ne++; } }
                        double er = 0; int ner = 0;
                        for (int y = 0; y < gh; y++) { int py = y * block + block / 2; if (py < wpx || py >= H - wpx) { er += lumRows[y]; ner++; } }
                        log.AppendLine(string.Format(CultureInfo.InvariantCulture,
                            "  outer {0,3} px: edge columns mean {1:F1} = {2:+0.00;-0.00}% of center columns ({3:F1}); edge rows mean {4:F1} = {5:+0.00;-0.00}% of center rows ({6:F1})",
                            wpx, e / ne, (e / ne / centerCols - 1) * 100, centerCols, er / ner, (er / ner / centerRows - 1) * 100, centerRows));
                    }
                    StringBuilder prof = new StringBuilder("  column profile, first 24 blocks (8 px each), % of center: ");
                    for (int x = 0; x < 24; x++) prof.Append(((lumCols[x] / centerCols - 1) * 100).ToString("+0.0;-0.0", CultureInfo.InvariantCulture) + " ");
                    log.AppendLine(prof.ToString());
                    StringBuilder prof2 = new StringBuilder("  row profile, first 24 blocks (8 px each), % of center: ");
                    for (int y = 0; y < 24; y++) prof2.Append(((lumRows[y] / centerRows - 1) * 100).ToString("+0.0;-0.0", CultureInfo.InvariantCulture) + " ");
                    log.AppendLine(prof2.ToString());
                }

                log.AppendLine("== v10 edge vs center, each channel (core + feather = up to 213 px; center starts at 250 px)");
                for (int k = 0; k < 4; k++)
                {
                    double[] c = new double[gw], rr = new double[gh];
                    for (int x = 0; x < gw; x++)
                        c[x] = k < 3 ? cols[x * 3 + k] : 0.0722 * cols[x * 3] + 0.7152 * cols[x * 3 + 1] + 0.2126 * cols[x * 3 + 2];
                    for (int y = 0; y < gh; y++)
                        rr[y] = k < 3 ? rows[y * 3 + k] : 0.0722 * rows[y * 3] + 0.7152 * rows[y * 3 + 1] + 0.2126 * rows[y * 3 + 2];
                    string line = "  " + (k < 3 ? "channel " + names[k] : "luminance") + ":";
                    for (int axis = 0; axis < 2; axis++)
                    {
                        double[] v = axis == 0 ? c : rr;
                        int n = v.Length;
                        double center = 0; int nc = 0;
                        for (int j = 0; j < n; j++)
                        {
                            int pp = j * block + block / 2;
                            if (pp >= 250 && pp < n * block - 250) { center += v[j]; nc++; }
                        }
                        center /= nc;
                        double coreL = 0, coreR = 0, inner = 0, inMin = double.MaxValue, inMax = double.MinValue;
                        int nL = 0, nR = 0, ni = 0;
                        for (int j = 0; j < n; j++)
                        {
                            int pp = j * block + block / 2;
                            if (pp < 48) { coreL += v[j]; nL++; }
                            if (pp >= n * block - 48) { coreR += v[j]; nR++; }
                            if (pp >= 250 && pp < n * block - 250)
                            {
                                if (v[j] < inMin) inMin = v[j];
                                if (v[j] > inMax) inMax = v[j];
                            }
                        }
                        line += string.Format(CultureInfo.InvariantCulture,
                            " | {0} center {1:F2}, first 48 px {2:+0.00;-0.00}%, last 48 px {3:+0.00;-0.00}%, center range {4:+0.00;-0.00}% to {5:+0.00;-0.00}%",
                            axis == 0 ? "columns" : "rows", center / 3000.0,
                            (coreL / nL / center - 1) * 100, (coreR / nR / center - 1) * 100,
                            (inMin / center - 1) * 100, (inMax / center - 1) * 100);
                    }
                    log.AppendLine(line);
                }
                log.AppendLine("elapsed s: " + sw.Elapsed.TotalSeconds.ToString("F1", CultureInfo.InvariantCulture));
            }
            File.WriteAllText(Path.Combine(outDir, "wear-log.txt"), log.ToString());
        }

        static void RenderPreview(string outDir, string desktop)
        {
            StringBuilder log = new StringBuilder();
            using (Bitmap shot = LoadDesktop(desktop, log))
            using (Renderer r = new Renderer(shot))
            {
                r.PrepareStills();
                log.AppendLine("desktop mean luma: " + MeanLuma(shot).ToString("F2", CultureInfo.InvariantCulture));
                log.AppendLine("priority: " + Process.GetCurrentProcess().PriorityClass);
                log.AppendLine("border: enabled=" + Renderer.BorderEnabled + " width=" + Renderer.BorderWidthPx + " " + r.BorderInfo);

                // Intro frames
                double[] introT = { 0.0, 0.45, 0.9, 1.35, 1.8 };
                foreach (double tt in introT)
                {
                    double p = Math.Min(1.0, tt / Renderer.IntroSeconds);
                    Bitmap bi = r.RenderFrame(p, tt, 0);
                    SaveSmall(bi, Path.Combine(outDir, "intro_" + tt.ToString("F2", CultureInfo.InvariantCulture) + ".png"), 1280);
                }

                // Hold frames
                double[] holdT = { 5, 20, 60, 150, 300 };
                foreach (double tt in holdT)
                {
                    Bitmap bh = r.RenderFrame(1.0, tt, 1.0);
                    SaveSmall(bh, Path.Combine(outDir, "hold_" + tt.ToString("F0", CultureInfo.InvariantCulture) + ".png"), 2560);
                    log.AppendLine("hold t=" + tt + " mean luma: " + MeanLuma(bh).ToString("F2", CultureInfo.InvariantCulture));
                }

                // Simulated input at t=20.0 s -> 0.7 s exit fade across 8 evenly spaced frames
                Bitmap holdAt20 = r.RenderFrame(1.0, 20.0, 1.0);
                SaveSmall(holdAt20, Path.Combine(outDir, "preview-glass3.png"), 2560);
                log.AppendLine("== simulated exit fade (input at t=20.00s, duration=" + Renderer.ExitSeconds.ToString("F2", CultureInfo.InvariantCulture) + "s)");
                int exitSamples = 8;
                for (int i = 0; i < exitSamples; i++)
                {
                    double tt = (double)i / (exitSamples - 1);
                    double exitAlpha = 1.0 - tt;
                    Bitmap be = r.RenderExit(holdAt20, exitAlpha, r.fadeBuf);
                    string fname = "exit_" + i.ToString("D2") + ".png";
                    SaveSmall(be, Path.Combine(outDir, fname), 1280);
                    log.AppendLine("  exit frame " + i + ": t=" + (20.0 + tt * Renderer.ExitSeconds).ToString("F3", CultureInfo.InvariantCulture)
                        + "s tt=" + tt.ToString("F2", CultureInfo.InvariantCulture)
                        + " alpha=" + exitAlpha.ToString("F3", CultureInfo.InvariantCulture)
                        + " (" + (int)Math.Round(exitAlpha * 256) + "/256)"
                        + " meanLuma=" + MeanLuma(be).ToString("F2", CultureInfo.InvariantCulture));
                }

                // CPU & wall timing
                Renderer.TRain = Renderer.TBlur = Renderer.TGrade = Renderer.TUp = Renderer.TPresent = 0;
                Process proc = Process.GetCurrentProcess();
                for (int i = 0; i < 5; i++) r.RenderFrame(1.0, 40 + i * 0.033, 1.0);
                Renderer.TRain = Renderer.TBlur = Renderer.TGrade = Renderer.TUp = Renderer.TPresent = 0;

                int frames = 90;
                TimeSpan c0 = proc.TotalProcessorTime;
                Stopwatch sw = Stopwatch.StartNew();
                using (Bitmap tmpKeep = new Bitmap(r.screenW, r.screenH, PixelFormat.Format32bppArgb))
                using (Graphics tgKeep = Graphics.FromImage(tmpKeep))
                {
                    tgKeep.CompositingMode = CompositingMode.SourceCopy;
                    for (int i = 0; i < frames; i++)
                    {
                        Bitmap bf = r.RenderFrame(1.0, 40 + i * 0.033, 1.0);
                        long z0 = Stopwatch.GetTimestamp();
                        tgKeep.DrawImageUnscaled(bf, 0, 0);
                        Renderer.TPresent += (Stopwatch.GetTimestamp() - z0) * 1000.0 / Stopwatch.Frequency;
                    }
                }
                sw.Stop();
                TimeSpan c1 = proc.TotalProcessorTime;
                double cpuMs = (c1 - c0).TotalMilliseconds / frames;
                double wallMs = sw.Elapsed.TotalMilliseconds / frames;
                log.AppendLine("hold frame (render + present): cpu " + cpuMs.ToString("F1", CultureInfo.InvariantCulture) + " ms, wall " + wallMs.ToString("F1", CultureInfo.InvariantCulture) + " ms");
                log.AppendLine("stages ms (wall): rain " + (Renderer.TRain / frames).ToString("F2", CultureInfo.InvariantCulture)
                    + " blur " + (Renderer.TBlur / frames).ToString("F2", CultureInfo.InvariantCulture)
                    + " grade " + (Renderer.TGrade / frames).ToString("F2", CultureInfo.InvariantCulture)
                    + " up " + (Renderer.TUp / frames).ToString("F2", CultureInfo.InvariantCulture)
                    + " present " + (Renderer.TPresent / frames).ToString("F2", CultureInfo.InvariantCulture));

                int ff = 120;
                using (Bitmap tmpKeep2 = new Bitmap(r.screenW, r.screenH, PixelFormat.Format32bppArgb))
                using (Graphics tgKeep2 = Graphics.FromImage(tmpKeep2))
                {
                    tgKeep2.CompositingMode = CompositingMode.SourceCopy;
                    for (int i = 0; i < 5; i++) r.RenderFrame(0.5, 1.0, 0);
                    TimeSpan f0 = proc.TotalProcessorTime;
                    Stopwatch fw = Stopwatch.StartNew();
                    for (int i = 0; i < ff; i++)
                    {
                        Bitmap fb = r.RenderFrame((i % 100) / 100.0 * 0.98 + 0.01, 1.0, 0);
                        tgKeep2.DrawImageUnscaled(fb, 0, 0);
                    }
                    fw.Stop();
                    TimeSpan f1 = proc.TotalProcessorTime;
                    log.AppendLine("fade frame (crossfade + present): cpu " + ((f1 - f0).TotalMilliseconds / ff).ToString("F2", CultureInfo.InvariantCulture)
                        + " ms, wall " + (fw.Elapsed.TotalMilliseconds / ff).ToString("F2", CultureInfo.InvariantCulture) + " ms");

                    f0 = proc.TotalProcessorTime;
                    fw = Stopwatch.StartNew();
                    for (int i = 0; i < ff; i++)
                    {
                        Bitmap eb = r.RenderExit(holdAt20, 0.5, r.fadeBuf);
                        tgKeep2.DrawImageUnscaled(eb, 0, 0);
                    }
                    fw.Stop();
                    f1 = proc.TotalProcessorTime;
                    log.AppendLine("exit fade frame (blend + present): cpu " + ((f1 - f0).TotalMilliseconds / ff).ToString("F2", CultureInfo.InvariantCulture)
                        + " ms, wall " + (fw.Elapsed.TotalMilliseconds / ff).ToString("F2", CultureInfo.InvariantCulture) + " ms");
                }
                // 10 consecutive hold frames at 60 fps timing, plus tracked drop-head positions
                log.AppendLine("== consecutive hold frames at 60 fps (t = 20.000 s + n/60)");
                int trackCol = 40;
                List<double> prevHeads = null;
                for (int n = 0; n < 10; n++)
                {
                    double tt = 20.0 + n / 60.0;
                    Bitmap bs = r.RenderFrame(1.0, tt, 1.0);
                    SaveSmall(bs, Path.Combine(outDir, "seq_" + n.ToString("D2") + ".png"), 1280);
                    List<double> heads = r.rain.HeadsAt(trackCol, tt);
                    StringBuilder sb = new StringBuilder();
                    sb.Append("  seq " + n.ToString("D2") + " t=" + tt.ToString("F4", CultureInfo.InvariantCulture) + " col" + trackCol + " heads(padded screen y):");
                    for (int k = 0; k < heads.Count; k++)
                    {
                        sb.Append(" " + heads[k].ToString("F2", CultureInfo.InvariantCulture));
                        if (prevHeads != null && k < prevHeads.Count)
                            sb.Append(" (d=" + (heads[k] - prevHeads[k]).ToString("+0.00;-0.00", CultureInfo.InvariantCulture) + ")");
                    }
                    log.AppendLine(sb.ToString());
                    prevHeads = heads;
                }
                log.AppendLine("working set MB: " + (proc.WorkingSet64 / 1048576));
            }
            File.WriteAllText(Path.Combine(outDir, "render-log.txt"), log.ToString());
        }

        public static void Simulate(string outDir, string desktop)
        {
            StringBuilder log = new StringBuilder();
            using (Bitmap shot = LoadDesktop(desktop, log))
            using (Renderer r = new Renderer(shot))
            {
                r.PrepareStills();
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
                    Bitmap bf = r.RenderFrame(1.0, t, 1.0);
                    BitmapData d = bf.LockBits(new Rectangle(0, 0, W, H), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
                    stride = d.Stride;
                    if (px.Length != stride * H) px = new byte[stride * H];
                    Marshal.Copy(d.Scan0, px, 0, px.Length);
                    bf.UnlockBits(d);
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
