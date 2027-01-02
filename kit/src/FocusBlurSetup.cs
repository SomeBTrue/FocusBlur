using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Microsoft.Win32;

namespace FocusBlurSetup
{
    internal static class Program
    {
        [STAThread]
        private static void Main(string[] args)
        {
            bool silent = false;
            bool dryRun = false;
            bool uninstall = false;
            string shotPath = null;

            for (int i = 0; i < args.Length; i++)
            {
                string arg = args[i];
                if (String.Equals(arg, "/silent", StringComparison.OrdinalIgnoreCase))
                    silent = true;
                else if (String.Equals(arg, "/dry-run", StringComparison.OrdinalIgnoreCase))
                    dryRun = true;
                else if (String.Equals(arg, "/uninstall", StringComparison.OrdinalIgnoreCase))
                    uninstall = true;
                else if (String.Equals(arg, "/shot", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                    shotPath = args[++i];
            }

            if (shotPath != null)
            {
                try
                {
                    using (SetupForm form = new SetupForm(dryRun))
                    {
                        using (Bitmap bitmap = SetupForm.CaptureForm(form))
                        {
                            string directory = Path.GetDirectoryName(Path.GetFullPath(shotPath));
                            if (!String.IsNullOrEmpty(directory))
                                Directory.CreateDirectory(directory);
                            bitmap.Save(shotPath, ImageFormat.Png);
                        }
                    }
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine(ex.ToString());
                    Environment.ExitCode = 1;
                }
                return;
            }

            try
            {
                Installer installer = new Installer(dryRun);
                if (uninstall)
                {
                    installer.Uninstall();
                }
                else if (silent)
                {
                    Settings settings = Settings.Load(installer.SettingsKeyPath);
                    installer.Install(settings, settings.SetActive, settings.RequireSignIn);
                }
                else
                {
                    Application.EnableVisualStyles();
                    Application.Run(new SetupForm(dryRun));
                }
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine(ex.ToString());
                Environment.ExitCode = 1;
            }
        }
    }

    public class Settings
    {
        public bool Grayscale;
        public int BackgroundDim;
        public int BlurStrength;
        public bool BorderEnabled;
        public int ShadowWidth;
        public bool BlackoutTaskbar;
        public bool RainEnabled;
        public int RainIntensity;
        public int RainDensity;
        public string ColorMode;
        public string RainColor;
        public int TimeoutMinutes;
        public bool SetActive;
        public bool RequireSignIn;

        public Settings()
        {
            Grayscale = false;
            BackgroundDim = 90;
            BlurStrength = 1;
            BorderEnabled = true;
            ShadowWidth = 165;
            BlackoutTaskbar = true;
            RainEnabled = true;
            RainIntensity = 85;
            RainDensity = 100;
            ColorMode = "rainbow";
            RainColor = "#FFFFFF";
            TimeoutMinutes = 10;
            SetActive = true;
            RequireSignIn = false;
        }

        public static Settings Load(string keyPath)
        {
            Settings settings = new Settings();
            using (RegistryKey key = Registry.CurrentUser.OpenSubKey(keyPath, false))
            {
                if (key == null)
                    return settings;

                settings.Grayscale = GetBool(key, "Grayscale", settings.Grayscale);
                settings.BackgroundDim = GetInt(key, "BackgroundDim", settings.BackgroundDim, 0, 100);
                settings.BlurStrength = GetInt(key, "BlurStrength", settings.BlurStrength, 0, 10);
                settings.BorderEnabled = GetBool(key, "BorderEnabled", settings.BorderEnabled);
                settings.ShadowWidth = GetInt(key, "ShadowWidth", settings.ShadowWidth, 0, 600);
                settings.BlackoutTaskbar = GetBool(key, "BlackoutTaskbar", settings.BlackoutTaskbar);
                settings.RainEnabled = GetBool(key, "RainEnabled", settings.RainEnabled);
                settings.RainIntensity = GetInt(key, "RainIntensity", settings.RainIntensity, 0, 100);
                settings.RainDensity = GetInt(key, "RainDensity", settings.RainDensity, 10, 200);
                settings.TimeoutMinutes = GetInt(key, "TimeoutMinutes", settings.TimeoutMinutes, 1, 240);
                settings.SetActive = GetBool(key, "SetActive", settings.SetActive);
                settings.RequireSignIn = GetBool(key, "RequireSignIn", settings.RequireSignIn);

                string colorMode = GetString(key, "ColorMode", settings.ColorMode);
                if (colorMode == "rainbow" || colorMode == "single" || colorMode == "grayscale")
                    settings.ColorMode = colorMode;

                string rainColor = GetString(key, "RainColor", settings.RainColor);
                if (IsValidRainColor(rainColor))
                    settings.RainColor = rainColor;
            }
            return settings;
        }

        public void Save(string keyPath, RegistryIO io)
        {
            io.Write(keyPath, "Grayscale", Grayscale ? 1 : 0, RegistryValueKind.DWord);
            io.Write(keyPath, "BackgroundDim", BackgroundDim, RegistryValueKind.DWord);
            io.Write(keyPath, "BlurStrength", BlurStrength, RegistryValueKind.DWord);
            io.Write(keyPath, "BorderEnabled", BorderEnabled ? 1 : 0, RegistryValueKind.DWord);
            io.Write(keyPath, "ShadowWidth", ShadowWidth, RegistryValueKind.DWord);
            io.Write(keyPath, "BlackoutTaskbar", BlackoutTaskbar ? 1 : 0, RegistryValueKind.DWord);
            io.Write(keyPath, "RainEnabled", RainEnabled ? 1 : 0, RegistryValueKind.DWord);
            io.Write(keyPath, "RainIntensity", RainIntensity, RegistryValueKind.DWord);
            io.Write(keyPath, "RainDensity", RainDensity, RegistryValueKind.DWord);
            io.Write(keyPath, "ColorMode", ColorMode, RegistryValueKind.String);
            io.Write(keyPath, "RainColor", RainColor, RegistryValueKind.String);
            io.Write(keyPath, "TimeoutMinutes", TimeoutMinutes, RegistryValueKind.DWord);
            io.Write(keyPath, "SetActive", SetActive ? 1 : 0, RegistryValueKind.DWord);
            io.Write(keyPath, "RequireSignIn", RequireSignIn ? 1 : 0, RegistryValueKind.DWord);
        }

        private static bool GetBool(RegistryKey key, string name, bool defaultValue)
        {
            object value = key.GetValue(name, null);
            if (value == null)
                return defaultValue;
            try
            {
                return Convert.ToInt32(value, CultureInfo.InvariantCulture) != 0;
            }
            catch
            {
                return defaultValue;
            }
        }

        private static int GetInt(RegistryKey key, string name, int defaultValue, int minimum, int maximum)
        {
            object value = key.GetValue(name, null);
            if (value == null)
                return defaultValue;
            try
            {
                int result = Convert.ToInt32(value, CultureInfo.InvariantCulture);
                if (result < minimum)
                    return minimum;
                if (result > maximum)
                    return maximum;
                return result;
            }
            catch
            {
                return defaultValue;
            }
        }

        private static string GetString(RegistryKey key, string name, string defaultValue)
        {
            object value = key.GetValue(name, null);
            if (value == null)
                return defaultValue;
            return Convert.ToString(value, CultureInfo.InvariantCulture);
        }

        private static bool IsValidRainColor(string value)
        {
            if (value == null || value.Length != 7 || value[0] != '#')
                return false;
            for (int i = 1; i < value.Length; i++)
            {
                if (!Uri.IsHexDigit(value[i]))
                    return false;
            }
            return true;
        }
    }

    public class RegistryIO
    {
        public bool DryRun;
        public string LogPath;

        public RegistryIO(bool dryRun)
        {
            DryRun = dryRun;
            string overridePath = Environment.GetEnvironmentVariable("FOCUSBLUR_SETUP_LOG");
            LogPath = String.IsNullOrEmpty(overridePath)
                ? Path.Combine(Path.GetTempPath(), "FocusBlurSetup-dryrun.log")
                : overridePath;

            if (DryRun)
            {
                try
                {
                    string directory = Path.GetDirectoryName(LogPath);
                    if (!String.IsNullOrEmpty(directory))
                        Directory.CreateDirectory(directory);
                }
                catch
                {
                }
            }
        }

        public void Write(string keyPath, string valueName, object value, RegistryValueKind kind)
        {
            if (DryRun)
            {
                Log("REGISTRY WRITE HKCU\\" + keyPath + "\\" + valueName + " = " +
                    Convert.ToString(value, CultureInfo.InvariantCulture) + " [" + kind + "]");
                return;
            }

            using (RegistryKey key = Registry.CurrentUser.CreateSubKey(keyPath))
            {
                key.SetValue(valueName, value, kind);
            }
        }

        public void DeleteValue(string keyPath, string valueName)
        {
            if (DryRun)
            {
                Log("REGISTRY DELETE HKCU\\" + keyPath + "\\" + valueName);
                return;
            }

            using (RegistryKey key = Registry.CurrentUser.OpenSubKey(keyPath, true))
            {
                if (key != null)
                    key.DeleteValue(valueName, false);
            }
        }

        public void DeleteKey(string keyPath)
        {
            if (DryRun)
            {
                Log("REGISTRY DELETE KEY HKCU\\" + keyPath);
                return;
            }
            Registry.CurrentUser.DeleteSubKeyTree(keyPath, false);
        }

        public void Log(string message)
        {
            if (!DryRun)
                return;
            try
            {
                string line = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) +
                    " " + message;
                File.AppendAllText(LogPath, line + Environment.NewLine);
            }
            catch
            {
            }
        }
    }

    public class Installer
    {
        public string InstallDir;
        public string ScrPath;
        public string SetupExePath;
        public string DesktopKeyPath;
        public string SettingsKeyPath;
        public string PreviousKeyPath;

        private RegistryIO io;

        private const uint SPI_SETSCREENSAVEACTIVE = 0x0011;
        private const uint SPI_SETSCREENSAVETIMEOUT = 0x000F;
        private const uint SPIF_UPDATEINIFILE_SENDCHANGE = 0x03;

        public Installer(bool dryRun)
        {
            io = new RegistryIO(dryRun);

            string installOverride = Environment.GetEnvironmentVariable("FOCUSBLUR_INSTALL_DIR");
            InstallDir = String.IsNullOrEmpty(installOverride)
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FocusBlur")
                : installOverride;

            ScrPath = Path.Combine(InstallDir, "FocusBlur.scr");
            SetupExePath = Path.Combine(InstallDir, "FocusBlurSetup.exe");

            string desktopOverride = Environment.GetEnvironmentVariable("FOCUSBLUR_DESKTOP_KEY");
            DesktopKeyPath = String.IsNullOrEmpty(desktopOverride)
                ? @"Control Panel\Desktop"
                : desktopOverride;

            string settingsOverride = Environment.GetEnvironmentVariable("FOCUSBLUR_SETTINGS_KEY");
            SettingsKeyPath = String.IsNullOrEmpty(settingsOverride)
                ? @"Software\FocusBlur"
                : settingsOverride;

            PreviousKeyPath = SettingsKeyPath + @"\Previous";
        }

        public void Install(Settings settings, bool setActive, bool requireSignIn)
        {
            settings.SetActive = setActive;
            settings.RequireSignIn = requireSignIn;
            InstallFiles(settings);
            SavePreviousIfNeeded();

            if (setActive)
            {
                io.Write(DesktopKeyPath, "SCRNSAVE.EXE", ScrPath, RegistryValueKind.String);
                io.Write(DesktopKeyPath, "ScreenSaveActive", "1", RegistryValueKind.String);
            }

            io.Write(DesktopKeyPath, "ScreenSaveTimeOut",
                (settings.TimeoutMinutes * 60).ToString(CultureInfo.InvariantCulture), RegistryValueKind.String);
            io.Write(DesktopKeyPath, "ScreenSaverIsSecure", requireSignIn ? "1" : "0", RegistryValueKind.String);

            int active = setActive ? 1 : ReadInt(DesktopKeyPath, "ScreenSaveActive", 0);
            Broadcast(active, settings.TimeoutMinutes * 60);
        }

        private void InstallFiles(Settings settings)
        {
            EnsureDirectory();
            byte[] screensaver = ReadEmbeddedScreensaver();
            WriteFile(ScrPath, screensaver, "embedded FocusBlur.scr");
            CopySetupExe();
            settings.Save(SettingsKeyPath, io);
        }

        public void SaveSettings(Settings settings)
        {
            settings.Save(SettingsKeyPath, io);
        }

        public void PreparePreview(Settings settings, bool requireSignIn)
        {
            settings.RequireSignIn = requireSignIn;
            if (!File.Exists(ScrPath))
                InstallFiles(settings);
            else
                SaveSettings(settings);
        }

        public void StartPreview()
        {
            if (io.DryRun)
                io.Log("PROCESS START " + ScrPath + " /s");
            else
                Process.Start(ScrPath, "/s");
        }

        public void Uninstall()
        {
            DeleteFile(ScrPath);
            DeleteFile(Path.Combine(InstallDir, "live-perf.log"));
            RestorePrevious();

            int active = ReadInt(DesktopKeyPath, "ScreenSaveActive", 0);
            int timeout = ReadInt(DesktopKeyPath, "ScreenSaveTimeOut", 0);
            Broadcast(active, timeout);

            io.DeleteKey(SettingsKeyPath);

            string runningExe = Assembly.GetExecutingAssembly().Location;
            if (PathsEqual(runningExe, SetupExePath))
            {
                if (io.DryRun)
                {
                    io.Log("FILE DELETE " + SetupExePath + " after exit");
                    io.Log("DIRECTORY DELETE " + InstallDir + " if empty");
                }
                else
                {
                    ScheduleSelfDelete();
                }
            }
            else
            {
                DeleteFile(SetupExePath);
                TryRemoveEmptyDirectory();
            }
        }

        private void EnsureDirectory()
        {
            if (io.DryRun)
            {
                io.Log("DIRECTORY CREATE " + InstallDir);
                return;
            }
            Directory.CreateDirectory(InstallDir);
        }

        private static byte[] ReadEmbeddedScreensaver()
        {
            using (Stream stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("FocusBlur.scr"))
            {
                if (stream == null)
                    throw new InvalidOperationException("Embedded resource FocusBlur.scr was not found.");
                using (MemoryStream memory = new MemoryStream())
                {
                    stream.CopyTo(memory);
                    return memory.ToArray();
                }
            }
        }

        private void WriteFile(string path, byte[] data, string description)
        {
            if (io.DryRun)
            {
                io.Log("FILE WRITE " + path + " (" + data.Length + " bytes from " + description + ")");
                return;
            }

            string directory = Path.GetDirectoryName(path);
            if (!String.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);
            using (FileStream stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                stream.Write(data, 0, data.Length);
            }
        }

        private void CopySetupExe()
        {
            string source = Assembly.GetExecutingAssembly().Location;
            if (String.IsNullOrEmpty(source))
                source = Application.ExecutablePath;

            if (PathsEqual(source, SetupExePath))
                return;

            if (io.DryRun)
            {
                io.Log("FILE COPY " + source + " -> " + SetupExePath);
                return;
            }
            File.Copy(source, SetupExePath, true);
        }

        private void SavePreviousIfNeeded()
        {
            using (RegistryKey previous = Registry.CurrentUser.OpenSubKey(PreviousKeyPath, false))
            {
                if (previous != null && previous.GetValue("__Saved", null) != null)
                    return;
            }

            string[] names = new string[]
            {
                "SCRNSAVE.EXE",
                "ScreenSaveTimeOut",
                "ScreenSaveActive",
                "ScreenSaverIsSecure"
            };

            using (RegistryKey desktop = Registry.CurrentUser.OpenSubKey(DesktopKeyPath, false))
            {
                for (int i = 0; i < names.Length; i++)
                {
                    string name = names[i];
                    object value = desktop == null ? null : desktop.GetValue(name, null);
                    if (value == null)
                    {
                        io.Write(PreviousKeyPath, name, "__FOCUSBLUR_MISSING__", RegistryValueKind.String);
                        io.Write(PreviousKeyPath, name + "__Missing", 1, RegistryValueKind.DWord);
                    }
                    else
                    {
                        io.Write(PreviousKeyPath, name,
                            Convert.ToString(value, CultureInfo.InvariantCulture), RegistryValueKind.String);
                        io.Write(PreviousKeyPath, name + "__Missing", 0, RegistryValueKind.DWord);
                    }
                }
            }

            io.Write(PreviousKeyPath, "__Saved", 1, RegistryValueKind.DWord);
        }

        private void RestorePrevious()
        {
            using (RegistryKey previous = Registry.CurrentUser.OpenSubKey(PreviousKeyPath, false))
            {
                if (previous == null)
                    return;

                string[] names = new string[]
                {
                    "SCRNSAVE.EXE",
                    "ScreenSaveTimeOut",
                    "ScreenSaveActive",
                    "ScreenSaverIsSecure"
                };

                for (int i = 0; i < names.Length; i++)
                {
                    string name = names[i];
                    object missing = previous.GetValue(name + "__Missing", null);
                    bool isMissing = false;
                    if (missing != null)
                    {
                        try
                        {
                            isMissing = Convert.ToInt32(missing, CultureInfo.InvariantCulture) != 0;
                        }
                        catch
                        {
                        }
                    }

                    if (isMissing)
                    {
                        io.DeleteValue(DesktopKeyPath, name);
                    }
                    else
                    {
                        object value = previous.GetValue(name, null);
                        if (value == null)
                            io.DeleteValue(DesktopKeyPath, name);
                        else
                            io.Write(DesktopKeyPath, name,
                                Convert.ToString(value, CultureInfo.InvariantCulture), RegistryValueKind.String);
                    }
                }
            }
        }

        private void DeleteFile(string path)
        {
            if (io.DryRun)
            {
                io.Log("FILE DELETE " + path);
                return;
            }
            if (File.Exists(path))
                File.Delete(path);
        }

        private void TryRemoveEmptyDirectory()
        {
            if (io.DryRun)
            {
                io.Log("DIRECTORY DELETE " + InstallDir + " if empty");
                return;
            }

            if (Directory.Exists(InstallDir) && Directory.GetFileSystemEntries(InstallDir).Length == 0)
                Directory.Delete(InstallDir);
        }

        private void ScheduleSelfDelete()
        {
            string command = "ping 127.0.0.1 -n 4 > nul & del /q \"" + SetupExePath +
                "\" & rd /q \"" + InstallDir + "\"";
            ProcessStartInfo start = new ProcessStartInfo();
            start.FileName = "cmd.exe";
            start.Arguments = "/d /s /c \"" + command + "\"";
            start.CreateNoWindow = true;
            start.UseShellExecute = false;
            start.WindowStyle = ProcessWindowStyle.Hidden;
            Process.Start(start);
        }

        private void Broadcast(int active, int timeout)
        {
            if (io.DryRun)
            {
                io.Log("BROADCAST SPI_SETSCREENSAVEACTIVE=" + active +
                    "; SPI_SETSCREENSAVETIMEOUT=" + timeout);
                return;
            }

            if (!String.IsNullOrEmpty(Environment.GetEnvironmentVariable("FOCUSBLUR_DESKTOP_KEY")))
                return;

            SystemParametersInfo(SPI_SETSCREENSAVEACTIVE, (uint)active, IntPtr.Zero,
                SPIF_UPDATEINIFILE_SENDCHANGE);
            SystemParametersInfo(SPI_SETSCREENSAVETIMEOUT, (uint)timeout, IntPtr.Zero,
                SPIF_UPDATEINIFILE_SENDCHANGE);
        }

        private static object ReadValue(string keyPath, string valueName)
        {
            using (RegistryKey key = Registry.CurrentUser.OpenSubKey(keyPath, false))
            {
                return key == null ? null : key.GetValue(valueName, null);
            }
        }

        private static int ReadInt(string keyPath, string valueName, int defaultValue)
        {
            object value = ReadValue(keyPath, valueName);
            if (value == null)
                return defaultValue;
            try
            {
                return Convert.ToInt32(value, CultureInfo.InvariantCulture);
            }
            catch
            {
                return defaultValue;
            }
        }

        private static bool PathsEqual(string first, string second)
        {
            try
            {
                return String.Equals(Path.GetFullPath(first), Path.GetFullPath(second),
                    StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return String.Equals(first, second, StringComparison.OrdinalIgnoreCase);
            }
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool SystemParametersInfo(uint uiAction, uint uiParam,
            IntPtr pvParam, uint fWinIni);
    }

    public class SetupForm : Form
    {
        private static readonly Color DarkColor = Color.FromArgb(24, 24, 28);
        private static readonly Color ControlColor = Color.FromArgb(45, 45, 52);
        private static readonly Color LightColor = Color.FromArgb(230, 230, 235);
        private static readonly Color MutedColor = Color.FromArgb(180, 180, 190);
        private static readonly Color AccentColor = Color.FromArgb(70, 110, 200);

        private bool dryRun;
        private Installer installer;
        private string rainColorHex;

        private CheckBox grayscaleCheck;
        private CheckBox borderCheck;
        private CheckBox blackoutCheck;
        private CheckBox rainCheck;
        private CheckBox setActiveCheck;
        private CheckBox requireSignInCheck;

        private TrackBar backgroundTrack;
        private TrackBar blurTrack;
        private TrackBar shadowTrack;
        private TrackBar intensityTrack;
        private TrackBar densityTrack;

        private Label backgroundValue;
        private Label blurValue;
        private Label shadowValue;
        private Label intensityValue;
        private Label densityValue;

        private ComboBox colorModeCombo;
        private Button pickColorButton;
        private Panel colorPanel;
        private NumericUpDown timeoutNumeric;

        private Button installButton;
        private Button previewButton;
        private Button uninstallButton;
        private Label statusLabel;

        private System.Windows.Forms.Timer previewTimer;

        public SetupForm(bool dryRun)
        {
            this.dryRun = dryRun;
            installer = new Installer(dryRun);
            rainColorHex = "#FFFFFF";

            InitializeComponent();

            try
            {
                ApplySettings(Settings.Load(installer.SettingsKeyPath));
                statusLabel.Text = "Ready.";
            }
            catch (Exception ex)
            {
                ShowError(ex);
            }

            UpdateValueLabels();
            UpdateRainControls();
        }

        internal static Bitmap CaptureForm(SetupForm form)
        {
            form.CreateControl();
            IntPtr handle = form.Handle;
            CreateHandles(form);

            Bitmap bitmap = new Bitmap(form.ClientSize.Width, form.ClientSize.Height);
            using (Graphics graphics = Graphics.FromImage(bitmap))
            {
                graphics.Clear(form.BackColor);
                foreach (Control control in form.Controls)
                    DrawControlTree(control, graphics, control.Location);
            }
            return bitmap;
        }

        private static void CreateHandles(Control control)
        {
            control.CreateControl();
            IntPtr handle = control.Handle;
            foreach (Control child in control.Controls)
                CreateHandles(child);
        }

        private static void DrawControlTree(Control control, Graphics graphics, Point location)
        {
            using (Bitmap bitmap = new Bitmap(Math.Max(1, control.Width), Math.Max(1, control.Height)))
            {
                control.DrawToBitmap(bitmap, new Rectangle(0, 0, bitmap.Width, bitmap.Height));
                graphics.DrawImageUnscaled(bitmap, location);
            }

            DrawCapturedValue(control, graphics, location);
            if (control is ComboBox || control is NumericUpDown)
                return;

            foreach (Control child in control.Controls)
            {
                Point childLocation = new Point(location.X + child.Left, location.Y + child.Top);
                DrawControlTree(child, graphics, childLocation);
            }
        }

        private static void DrawCapturedValue(Control control, Graphics graphics, Point location)
        {
            ComboBox combo = control as ComboBox;
    NumericUpDown numeric = control as NumericUpDown;
    string text = null;
    int rightReserve = 0;

    if (combo != null)
    {
        if (combo.DropDownStyle == ComboBoxStyle.DropDownList)
        {
            text = combo.Text;
            if (text.Length == 0 && combo.SelectedItem != null)
                text = combo.SelectedItem.ToString();

            rightReserve = SystemInformation.VerticalScrollBarWidth + 4;
        }
    }
    else if (numeric != null)
    {
        text = numeric.Text;
        if (text.Length == 0)
            text = numeric.Value.ToString();

        rightReserve = SystemInformation.VerticalScrollBarWidth + 4;
    }

    if (text != null)
    {
        Rectangle area = new Rectangle(location, control.ClientSize);
            const int padding = 2;

        Rectangle textArea = new Rectangle(
            area.X + padding,
            area.Y + padding,
            area.Width - rightReserve - padding * 2,
            area.Height - padding * 2);

        if (textArea.Width > 0 && textArea.Height > 0)
        {
            using (SolidBrush brush = new SolidBrush(control.BackColor))
            {
                graphics.FillRectangle(brush, textArea);
            }

            TextFormatFlags flags = TextFormatFlags.SingleLine |
                TextFormatFlags.VerticalCenter |
                TextFormatFlags.NoPrefix |
                TextFormatFlags.EndEllipsis;

            if (control.RightToLeft == RightToLeft.Yes)
                flags |= TextFormatFlags.RightToLeft;

            TextRenderer.DrawText(
                graphics, text, control.Font, textArea,
                control.ForeColor, flags);
        }
        }

        }
        private void InitializeComponent()
        {
            SuspendLayout();
            AutoScaleMode = AutoScaleMode.None;
            ClientSize = new Size(560, 684);
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            MinimizeBox = false;
            Name = "FocusBlurSetup";
            Text = "FocusBlur Setup";
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = DarkColor;
            ForeColor = LightColor;
            Font = new Font("Segoe UI", 9.5f);

            AddHeading("Background", 24, 16, 512);

            grayscaleCheck = AddCheckBox("Grayscale", 24, 48, 220);
            grayscaleCheck.Checked = false;

            AddLabel("Background dim", 24, 82, 150);
            backgroundTrack = AddTrackBar(0, 100, 90, 184, 76, 280);
            backgroundValue = AddValueLabel(476, 82, 60);

            AddLabel("Blur strength", 24, 124, 150);
            blurTrack = AddTrackBar(0, 10, 1, 184, 118, 280);
            blurValue = AddValueLabel(476, 124, 60);

            AddHeading("Border", 24, 164, 512);

            borderCheck = AddCheckBox("Border frame", 24, 196, 190);
            borderCheck.Checked = true;
            blackoutCheck = AddCheckBox("Black out taskbar", 240, 196, 240);
            blackoutCheck.Checked = true;

            AddLabel("Shadow width", 24, 234, 150);
            shadowTrack = AddTrackBar(0, 600, 165, 184, 228, 280);
            shadowValue = AddValueLabel(476, 234, 60);

            AddHeading("Rain", 24, 278, 512);

            rainCheck = AddCheckBox("Rain", 24, 310, 220);
            rainCheck.Checked = true;

            AddLabel("Rain intensity", 24, 348, 150);
            intensityTrack = AddTrackBar(0, 100, 85, 184, 342, 280);
            intensityValue = AddValueLabel(476, 348, 60);

            AddLabel("Rain density", 24, 390, 150);
            densityTrack = AddTrackBar(10, 200, 100, 184, 384, 280);
            densityValue = AddValueLabel(476, 390, 60);

            AddLabel("Rain color mode", 24, 436, 150);
            colorModeCombo = new ComboBox();
            colorModeCombo.Location = new Point(184, 430);
            colorModeCombo.Size = new Size(180, 25);
            colorModeCombo.DropDownStyle = ComboBoxStyle.DropDownList;
            colorModeCombo.FlatStyle = FlatStyle.Flat;
            colorModeCombo.BackColor = ControlColor;
            colorModeCombo.ForeColor = LightColor;
            colorModeCombo.Items.AddRange(new object[] { "Rainbow", "Single color", "Grayscale" });
            colorModeCombo.SelectedIndex = 0;
            Controls.Add(colorModeCombo);

            pickColorButton = AddButton("Pick color...", 376, 426, 104, ControlColor);
            colorPanel = new Panel();
            colorPanel.Location = new Point(500, 430);
            colorPanel.Size = new Size(32, 24);
            colorPanel.BackColor = Color.White;
            colorPanel.BorderStyle = BorderStyle.FixedSingle;
            Controls.Add(colorPanel);

            AddHeading("Screensaver", 24, 474, 512);

            AddLabel("Timeout minutes", 24, 512, 150);
            timeoutNumeric = new NumericUpDown();
            timeoutNumeric.Location = new Point(184, 506);
            timeoutNumeric.Size = new Size(100, 25);
            timeoutNumeric.Minimum = 1;
            timeoutNumeric.Maximum = 240;
            timeoutNumeric.Value = 10;
            timeoutNumeric.BackColor = ControlColor;
            timeoutNumeric.ForeColor = LightColor;
            Controls.Add(timeoutNumeric);

            setActiveCheck = AddCheckBox("Set as active screensaver", 24, 544, 260);
            setActiveCheck.Checked = true;
            requireSignInCheck = AddCheckBox("Require sign-in on resume", 24, 572, 260);
            requireSignInCheck.Checked = false;

            installButton = AddButton("Install", 24, 606, 160, AccentColor);
            previewButton = AddButton("Preview", 200, 606, 160, ControlColor);
            uninstallButton = AddButton("Uninstall", 376, 606, 160, ControlColor);

            statusLabel = AddLabel("Ready.", 24, 650, 512);
            statusLabel.AutoEllipsis = true;
            statusLabel.ForeColor = MutedColor;

            backgroundTrack.ValueChanged += TrackValueChanged;
            blurTrack.ValueChanged += TrackValueChanged;
            shadowTrack.ValueChanged += TrackValueChanged;
            intensityTrack.ValueChanged += TrackValueChanged;
            densityTrack.ValueChanged += TrackValueChanged;
            rainCheck.CheckedChanged += RainCheckChanged;
            colorModeCombo.SelectedIndexChanged += ColorModeChanged;
            pickColorButton.Click += PickColorClick;
            installButton.Click += InstallClick;
            previewButton.Click += PreviewClick;
            uninstallButton.Click += UninstallClick;

            ResumeLayout(false);
        }

        private Label AddHeading(string text, int x, int y, int width)
        {
            Label label = AddLabel(text, x, y, width);
            label.Font = new Font("Segoe UI", 10f, FontStyle.Bold);
            return label;
        }

        private Label AddLabel(string text, int x, int y, int width)
        {
            Label label = new Label();
            label.Text = text;
            label.Location = new Point(x, y);
            label.Size = new Size(width, 20);
            label.AutoSize = false;
            label.TextAlign = ContentAlignment.MiddleLeft;
            label.BackColor = DarkColor;
            label.ForeColor = LightColor;
            Controls.Add(label);
            return label;
        }

        private Label AddValueLabel(int x, int y, int width)
        {
            Label label = AddLabel("", x, y, width);
            label.ForeColor = MutedColor;
            return label;
        }

        private CheckBox AddCheckBox(string text, int x, int y, int width)
        {
            CheckBox check = new CheckBox();
            check.Text = text;
            check.Location = new Point(x, y);
            check.Size = new Size(width, 20);
            check.AutoSize = false;
            check.BackColor = DarkColor;
            check.ForeColor = LightColor;
            Controls.Add(check);
            return check;
        }

        private TrackBar AddTrackBar(int minimum, int maximum, int value, int x, int y, int width)
        {
            TrackBar track = new TrackBar();
            track.Minimum = minimum;
            track.Maximum = maximum;
            track.Value = value;
            track.Location = new Point(x, y);
            track.Size = new Size(width, 30);
            track.TickStyle = TickStyle.None;
            track.BackColor = DarkColor;
            Controls.Add(track);
            return track;
        }

        private Button AddButton(string text, int x, int y, int width, Color backColor)
        {
            Button button = new Button();
            button.Text = text;
            button.Location = new Point(x, y);
            button.Size = new Size(width, 30);
            button.BackColor = backColor;
            button.ForeColor = LightColor;
            button.FlatStyle = FlatStyle.Flat;
            button.FlatAppearance.BorderSize = 0;
            button.FlatAppearance.MouseOverBackColor = Color.FromArgb(60, 60, 70);
            button.Cursor = Cursors.Hand;
            Controls.Add(button);
            return button;
        }

        private void ApplySettings(Settings settings)
        {
            grayscaleCheck.Checked = settings.Grayscale;
            backgroundTrack.Value = settings.BackgroundDim;
            blurTrack.Value = settings.BlurStrength;
            borderCheck.Checked = settings.BorderEnabled;
            shadowTrack.Value = settings.ShadowWidth;
            blackoutCheck.Checked = settings.BlackoutTaskbar;
            rainCheck.Checked = settings.RainEnabled;
            intensityTrack.Value = settings.RainIntensity;
            densityTrack.Value = settings.RainDensity;
            timeoutNumeric.Value = settings.TimeoutMinutes;
            setActiveCheck.Checked = settings.SetActive;
            requireSignInCheck.Checked = settings.RequireSignIn;

            if (settings.ColorMode == "single")
                colorModeCombo.SelectedIndex = 1;
            else if (settings.ColorMode == "grayscale")
                colorModeCombo.SelectedIndex = 2;
            else
                colorModeCombo.SelectedIndex = 0;

            rainColorHex = settings.RainColor;
            colorPanel.BackColor = ParseColor(rainColorHex);
        }

        private Settings CollectSettings()
        {
            Settings settings = new Settings();
            settings.Grayscale = grayscaleCheck.Checked;
            settings.BackgroundDim = backgroundTrack.Value;
            settings.BlurStrength = blurTrack.Value;
            settings.BorderEnabled = borderCheck.Checked;
            settings.ShadowWidth = shadowTrack.Value;
            settings.BlackoutTaskbar = blackoutCheck.Checked;
            settings.RainEnabled = rainCheck.Checked;
            settings.RainIntensity = intensityTrack.Value;
            settings.RainDensity = densityTrack.Value;
            settings.ColorMode = colorModeCombo.SelectedIndex == 1
                ? "single"
                : colorModeCombo.SelectedIndex == 2 ? "grayscale" : "rainbow";
            settings.RainColor = rainColorHex;
            settings.TimeoutMinutes = Decimal.ToInt32(timeoutNumeric.Value);
            settings.SetActive = setActiveCheck.Checked;
            settings.RequireSignIn = requireSignInCheck.Checked;
            return settings;
        }

        private void UpdateValueLabels()
        {
            backgroundValue.Text = backgroundTrack.Value.ToString(CultureInfo.InvariantCulture) + "%";
            blurValue.Text = blurTrack.Value.ToString(CultureInfo.InvariantCulture);
            shadowValue.Text = shadowTrack.Value.ToString(CultureInfo.InvariantCulture) + " px";
            intensityValue.Text = intensityTrack.Value.ToString(CultureInfo.InvariantCulture) + "%";
            densityValue.Text = densityTrack.Value.ToString(CultureInfo.InvariantCulture) + "%";
        }

        private void UpdateRainControls()
        {
            bool rain = rainCheck.Checked;
            intensityTrack.Enabled = rain;
            densityTrack.Enabled = rain;
            colorModeCombo.Enabled = rain;

            bool single = colorModeCombo.SelectedIndex == 1;
            pickColorButton.Enabled = rain && single;
            colorPanel.Enabled = single;
        }

        private void TrackValueChanged(object sender, EventArgs e)
        {
            UpdateValueLabels();
        }

        private void RainCheckChanged(object sender, EventArgs e)
        {
            UpdateRainControls();
        }

        private void ColorModeChanged(object sender, EventArgs e)
        {
            UpdateRainControls();
        }

        private void PickColorClick(object sender, EventArgs e)
        {
            try
            {
                using (ColorDialog dialog = new ColorDialog())
                {
                    dialog.Color = ParseColor(rainColorHex);
                    dialog.FullOpen = true;
                    if (dialog.ShowDialog(this) == DialogResult.OK)
                    {
                        rainColorHex = ColorToHex(dialog.Color);
                        colorPanel.BackColor = dialog.Color;
                    }
                }
            }
            catch (Exception ex)
            {
                ShowError(ex);
            }
        }

        private void InstallClick(object sender, EventArgs e)
        {
            try
            {
                Settings settings = CollectSettings();
                installer.Install(settings, setActiveCheck.Checked, requireSignInCheck.Checked);
                statusLabel.Text = "Installed.";
            }
            catch (Exception ex)
            {
                ShowError(ex);
            }
        }

        private void PreviewClick(object sender, EventArgs e)
        {
            try
            {
                Settings settings = CollectSettings();
                installer.PreparePreview(settings, requireSignInCheck.Checked);

                if (previewTimer != null)
                {
                    previewTimer.Stop();
                    previewTimer.Dispose();
                }

                previewTimer = new System.Windows.Forms.Timer();
                previewTimer.Interval = 3000;
                previewTimer.Tick += PreviewTimerTick;
                previewTimer.Start();
                statusLabel.Text = dryRun ? "Dry run: preview scheduled (logged)." : "Preview in 3 seconds.";
            }
            catch (Exception ex)
            {
                ShowError(ex);
            }
        }

        private void PreviewTimerTick(object sender, EventArgs e)
        {
            if (previewTimer != null)
            {
                previewTimer.Stop();
                previewTimer.Dispose();
                previewTimer = null;
            }

            try
            {
                installer.StartPreview();
                statusLabel.Text = dryRun ? "Dry run: preview logged." : "Preview started.";
            }
            catch (Exception ex)
            {
                ShowError(ex);
            }
        }

        private void UninstallClick(object sender, EventArgs e)
        {
            try
            {
                installer.Uninstall();
                statusLabel.Text = "Uninstalled.";
            }
            catch (Exception ex)
            {
                ShowError(ex);
            }
        }

        private void ShowError(Exception ex)
        {
            statusLabel.Text = "Error: " + ex.Message;
        }

        private static Color ParseColor(string hex)
        {
            try
            {
                return ColorTranslator.FromHtml(hex);
            }
            catch
            {
                return Color.White;
            }
        }

        private static string ColorToHex(Color color)
        {
            return "#" + color.R.ToString("X2", CultureInfo.InvariantCulture) +
                color.G.ToString("X2", CultureInfo.InvariantCulture) +
                color.B.ToString("X2", CultureInfo.InvariantCulture);
        }
    }
}