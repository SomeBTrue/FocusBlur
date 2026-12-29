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

    sealed class BlurForm : Form
    {
        const int Pad = 48;
        const int MoveThreshold = 12;
        const int LevelCount = 6;
        const double IntroSeconds = 1.8;
        const double ExitSeconds = 0.7;

        Bitmap[] levels;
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
                    animTimer.Stop();
                    holdStart = DateTime.UtcNow;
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

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.Clear(Color.Black);
            if (levels == null) return;
            UpdateDrift();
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
                    g.FillRectangle(b, ClientRectangle);
            }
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
            base.OnFormClosed(e);
        }
    }
}
