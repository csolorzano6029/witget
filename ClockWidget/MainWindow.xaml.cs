using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;

namespace ClockWidget;

public class ClockSettings
{
    public bool Use24Hour { get; set; } = false;
    public bool SmoothSeconds { get; set; } = true;
    public string AccentColor { get; set; } = "Cyan";
    public double Opacity { get; set; } = 0.96;
    public double Scale { get; set; } = 1.0;
    public bool Topmost { get; set; } = false;
    public bool LockPosition { get; set; } = false;
    public bool StartWithWindows { get; set; } = false;
    public double? Left { get; set; }
    public double? Top { get; set; }
}

public partial class MainWindow : Window
{
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WM_HOTKEY = 0x0312;
    private const int HOTKEY_TOGGLE_ID = 0x5103;
    private const uint MOD_CONTROL = 0x0002;
    private const uint MOD_SHIFT = 0x0004;
    private const uint MOD_NOREPEAT = 0x4000;
    private const uint VK_C = 0x43;

    private const double ArcCenterX = 134.2;
    private const double ArcCenterY = 134.2;
    private const double ArcRadius = 116.0;

    private static readonly CultureInfo SpanishCulture = new("es-ES");

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    private readonly DispatcherTimer _clockTimer;
    private readonly DispatcherTimer _instanceTimer;
    private readonly string _baseDir;
    private readonly string _settingsPath;
    private readonly string _instanceFilePath;
    private readonly string _closeSignalPath;
    private readonly string _instanceId = Guid.NewGuid().ToString("N");

    private ClockSettings _settings = new();
    private IntPtr _hwnd;
    private HwndSource? _hwndSource;
    private bool _isInitializing = true;
    private bool _closedBySignal = false;
    private bool _isHiddenByHotkey = false;

    public MainWindow()
    {
        InitializeComponent();

        _baseDir = ResolveBaseDirectory();
        _settingsPath = Path.Combine(_baseDir, "clock_settings.json");
        _instanceFilePath = Path.Combine(_baseDir, "active_instance.txt");
        _closeSignalPath = Path.Combine(_baseDir, "close.signal");

        try
        {
            if (File.Exists(_closeSignalPath)) File.Delete(_closeSignalPath);
            File.WriteAllText(_instanceFilePath, _instanceId);
        }
        catch { }

        LoadSettings();
        ConfigureAutoStart(_settings.StartWithWindows);

        _clockTimer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(_settings.SmoothSeconds ? 40 : 250)
        };
        _clockTimer.Tick += (_, _) => UpdateClockVisual();

        _instanceTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(500)
        };
        _instanceTimer.Tick += (_, _) =>
        {
            if (ShouldCloseForNewerInstance())
            {
                _closedBySignal = true;
                Close();
            }
        };

        UpdateClockVisual();
        _isInitializing = false;
    }

    private static string ResolveBaseDirectory()
    {
        string current = AppContext.BaseDirectory;
        DirectoryInfo? dir = new(current);
        for (int i = 0; i < 7 && dir != null; i++)
        {
            if (File.Exists(Path.Combine(dir.FullName, "ClockWidget.csproj")) ||
                File.Exists(Path.Combine(dir.FullName, "clock_settings.json")))
            {
                return dir.FullName;
            }
            dir = dir.Parent;
        }
        return current;
    }

    private string ResolveExePath()
    {
        string? processPath = Environment.ProcessPath;
        if (!string.IsNullOrEmpty(processPath) &&
            File.Exists(processPath) &&
            !processPath.EndsWith("dotnet.exe", StringComparison.OrdinalIgnoreCase))
        {
            return Path.GetFullPath(processPath);
        }

        string appDirExe = Path.Combine(AppContext.BaseDirectory, "ClockWidget.exe");
        if (File.Exists(appDirExe)) return Path.GetFullPath(appDirExe);

        string releaseExe = Path.Combine(_baseDir, @"bin\Release\net8.0-windows\ClockWidget.exe");
        if (File.Exists(releaseExe)) return Path.GetFullPath(releaseExe);

        return string.Empty;
    }

    private bool ShouldCloseForNewerInstance()
    {
        try
        {
            if (File.Exists(_closeSignalPath))
            {
                try { File.Delete(_closeSignalPath); } catch { }
                return true;
            }

            if (File.Exists(_instanceFilePath))
            {
                string activeId = File.ReadAllText(_instanceFilePath).Trim();
                if (!string.IsNullOrEmpty(activeId) && activeId != _instanceId)
                {
                    return true;
                }
            }
        }
        catch { }
        return false;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        _hwnd = new WindowInteropHelper(this).Handle;
        if (_hwnd != IntPtr.Zero)
        {
            int exStyle = GetWindowLong(_hwnd, GWL_EXSTYLE);
            SetWindowLong(_hwnd, GWL_EXSTYLE, exStyle | WS_EX_TOOLWINDOW);

            _hwndSource = HwndSource.FromHwnd(_hwnd);
            _hwndSource?.AddHook(WndProc);
            RegisterHotKey(_hwnd, HOTKEY_TOGGLE_ID, MOD_CONTROL | MOD_SHIFT | MOD_NOREPEAT, VK_C);
        }
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_HOTKEY && wParam.ToInt32() == HOTKEY_TOGGLE_ID)
        {
            ToggleWidgetVisibility();
            handled = true;
        }
        return IntPtr.Zero;
    }

    private void ToggleWidgetVisibility()
    {
        if (_isHiddenByHotkey || Visibility != Visibility.Visible)
        {
            _isHiddenByHotkey = false;
            Show();
            UpdateClockVisual();
        }
        else
        {
            _isHiddenByHotkey = true;
            if (WidgetContextMenu.IsOpen) WidgetContextMenu.IsOpen = false;
            Hide();
        }
    }

    private void ToggleVisibilityMenuItem_Click(object sender, RoutedEventArgs e) => ToggleWidgetVisibility();

    private void LoadSettings()
    {
        try
        {
            if (File.Exists(_settingsPath))
            {
                string json = File.ReadAllText(_settingsPath);
                _settings = JsonSerializer.Deserialize<ClockSettings>(json) ?? new ClockSettings();
            }
        }
        catch
        {
            _settings = new ClockSettings();
        }

        if (_settings.Left.HasValue && _settings.Top.HasValue)
        {
            Left = _settings.Left.Value;
            Top = _settings.Top.Value;
        }
        else
        {
            Left = SystemParameters.WorkArea.Width - 380;
            Top = 80;
        }

        OpacitySlider.Value = Math.Clamp(_settings.Opacity, 0.25, 1.0);
        ScaleSlider.Value = Math.Clamp(_settings.Scale, 0.50, 1.80);
        Format12hMenuItem.IsChecked = !_settings.Use24Hour;
        Format24hMenuItem.IsChecked = _settings.Use24Hour;
        SmoothSecondsMenuItem.IsChecked = _settings.SmoothSeconds;
        Topmost = _settings.Topmost;
        TopmostMenuItem.IsChecked = _settings.Topmost;
        LockPositionMenuItem.IsChecked = _settings.LockPosition;
        StartWithWindowsMenuItem.IsChecked = _settings.StartWithWindows;

        ApplyAccentColor(_settings.AccentColor);
        ApplyOpacity(OpacitySlider.Value);
        ApplyScale(ScaleSlider.Value);
    }

    private void SaveSettings()
    {
        if (_isInitializing || _closedBySignal) return;
        try
        {
            _settings.Use24Hour = Format24hMenuItem.IsChecked;
            _settings.SmoothSeconds = SmoothSecondsMenuItem.IsChecked;
            _settings.Opacity = OpacitySlider.Value;
            _settings.Scale = ScaleSlider.Value;
            _settings.Topmost = Topmost;
            _settings.LockPosition = LockPositionMenuItem.IsChecked;
            _settings.StartWithWindows = StartWithWindowsMenuItem.IsChecked;
            _settings.Left = Left;
            _settings.Top = Top;

            string json = JsonSerializer.Serialize(_settings, new JsonSerializerOptions { WriteIndented = true });
            string tmpPath = _settingsPath + ".tmp";
            File.WriteAllText(tmpPath, json);
            File.Move(tmpPath, _settingsPath, overwrite: true);
        }
        catch { }
    }

    private void ConfigureAutoStart(bool enable)
    {
        try
        {
            using RegistryKey? runKey = Registry.CurrentUser.OpenSubKey(
                @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run", writable: true);

            if (enable)
            {
                string exePath = ResolveExePath();
                if (string.IsNullOrEmpty(exePath) || !File.Exists(exePath)) return;
                runKey?.SetValue("ClockWidget", $"\"{exePath}\"");
            }
            else
            {
                runKey?.DeleteValue("ClockWidget", throwOnMissingValue: false);
                try
                {
                    using RegistryKey? approvedKey = Registry.CurrentUser.OpenSubKey(
                        @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run", writable: true);
                    approvedKey?.DeleteValue("ClockWidget", throwOnMissingValue: false);
                }
                catch { }
            }
        }
        catch { }
    }

    private void Window_Loaded(object sender, RoutedEventArgs e)
    {
        if (_settings.Left.HasValue && _settings.Top.HasValue)
        {
            Left = _settings.Left.Value;
            Top = _settings.Top.Value;
        }

        _clockTimer.Start();
        _instanceTimer.Start();
    }

    private void UpdateClockVisual()
    {
        DateTime now = DateTime.Now;

        if (_settings.Use24Hour)
        {
            TimeText.Text = now.ToString("HH:mm", CultureInfo.InvariantCulture);
            AmPmText.Visibility = Visibility.Collapsed;
        }
        else
        {
            TimeText.Text = now.ToString("hh:mm", CultureInfo.InvariantCulture);
            AmPmText.Text = now.Hour >= 12 ? "PM" : "AM";
            AmPmText.Visibility = Visibility.Visible;
        }

        string dayShort = now.ToString("ddd", SpanishCulture).TrimEnd('.').ToUpper(SpanishCulture);
        string monthShort = now.ToString("MMM", SpanishCulture).TrimEnd('.').ToUpper(SpanishCulture);
        DateText.Text = $"{dayShort} {now:dd} {monthShort}";

        double secondsFraction = _settings.SmoothSeconds
            ? (now.Second + now.Millisecond / 1000.0) / 60.0
            : now.Second / 60.0;

        double angleDegrees = Math.Clamp(secondsFraction * 360.0, 0.5, 359.5);
        Geometry arcGeometry = BuildArcGeometry(angleDegrees);
        CoreArcPath.Data = arcGeometry;
        GlowArcPath.Data = arcGeometry;
    }

    private static Geometry BuildArcGeometry(double sweepAngleDegrees)
    {
        double startRad = -Math.PI / 2.0;
        double endRad = startRad + (sweepAngleDegrees * Math.PI / 180.0);

        Point startPoint = new(
            ArcCenterX + ArcRadius * Math.Cos(startRad),
            ArcCenterY + ArcRadius * Math.Sin(startRad));

        Point endPoint = new(
            ArcCenterX + ArcRadius * Math.Cos(endRad),
            ArcCenterY + ArcRadius * Math.Sin(endRad));

        bool isLargeArc = sweepAngleDegrees > 180.0;

        PathFigure figure = new()
        {
            StartPoint = startPoint,
            IsClosed = false,
            IsFilled = false
        };
        figure.Segments.Add(new ArcSegment(
            endPoint,
            new Size(ArcRadius, ArcRadius),
            0,
            isLargeArc,
            SweepDirection.Clockwise,
            isStroked: true));

        PathGeometry geometry = new();
        geometry.Figures.Add(figure);
        geometry.Freeze();
        return geometry;
    }

    private void Format12h_Click(object sender, RoutedEventArgs e)
    {
        _settings.Use24Hour = false;
        Format12hMenuItem.IsChecked = true;
        Format24hMenuItem.IsChecked = false;
        UpdateClockVisual();
        SaveSettings();
    }

    private void Format24h_Click(object sender, RoutedEventArgs e)
    {
        _settings.Use24Hour = true;
        Format12hMenuItem.IsChecked = false;
        Format24hMenuItem.IsChecked = true;
        UpdateClockVisual();
        SaveSettings();
    }

    private void SmoothSecondsMenuItem_Click(object sender, RoutedEventArgs e)
    {
        _settings.SmoothSeconds = SmoothSecondsMenuItem.IsChecked;
        _clockTimer.Interval = TimeSpan.FromMilliseconds(_settings.SmoothSeconds ? 40 : 250);
        UpdateClockVisual();
        SaveSettings();
    }

    private void AccentColor_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem item && item.Tag is string colorKey)
        {
            ApplyAccentColor(colorKey);
            SaveSettings();
        }
    }

    private void ApplyAccentColor(string colorKey)
    {
        _settings.AccentColor = colorKey;

        (Color core, Color glow, Color rim) = colorKey switch
        {
            "Blue" => (Color.FromRgb(106, 184, 255), Color.FromRgb(42, 140, 255), Color.FromArgb(0x55, 0x3A, 0x9C, 0xFF)),
            "Green" => (Color.FromRgb(94, 246, 168), Color.FromRgb(32, 224, 128), Color.FromArgb(0x55, 0x30, 0xE6, 0x8A)),
            "Purple" => (Color.FromRgb(198, 134, 255), Color.FromRgb(162, 82, 255), Color.FromArgb(0x55, 0xB4, 0x62, 0xFF)),
            "Amber" => (Color.FromRgb(255, 204, 102), Color.FromRgb(255, 160, 42), Color.FromArgb(0x55, 0xFF, 0xAE, 0x38)),
            "White" => (Color.FromRgb(242, 248, 255), Color.FromRgb(210, 228, 246), Color.FromArgb(0x55, 0xDC, 0xEC, 0xFF)),
            _ => (Color.FromRgb(120, 246, 255), Color.FromRgb(56, 232, 255), Color.FromArgb(0x55, 0x3C, 0xE8, 0xFF))
        };

        CoreArcPath.Stroke = new SolidColorBrush(core);
        GlowArcPath.Stroke = new SolidColorBrush(Color.FromArgb(0xCC, glow.R, glow.G, glow.B));
        AmbientGlowEllipse.Stroke = new SolidColorBrush(rim);
        OuterGlowEffect.Color = glow;

        ColorCyanMenuItem.IsChecked = colorKey == "Cyan";
        ColorBlueMenuItem.IsChecked = colorKey == "Blue";
        ColorGreenMenuItem.IsChecked = colorKey == "Green";
        ColorPurpleMenuItem.IsChecked = colorKey == "Purple";
        ColorAmberMenuItem.IsChecked = colorKey == "Amber";
        ColorWhiteMenuItem.IsChecked = colorKey == "White";
    }

    private void OpacitySlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        ApplyOpacity(e.NewValue);
        SaveSettings();
    }

    private void ApplyOpacity(double opacity)
    {
        if (RootContainer == null) return;
        RootContainer.Opacity = opacity;
        if (OpacityValueText != null)
            OpacityValueText.Text = $"{opacity * 100:0}%";
    }

    private void ScaleSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        ApplyScale(e.NewValue);
        SaveSettings();
    }

    private void ApplyScale(double scale)
    {
        if (WidgetScaleTransform == null) return;
        WidgetScaleTransform.ScaleX = scale;
        WidgetScaleTransform.ScaleY = scale;
        if (ScaleValueText != null)
            ScaleValueText.Text = $"{scale * 100:0}%";
    }

    private void TopmostMenuItem_Click(object sender, RoutedEventArgs e)
    {
        Topmost = TopmostMenuItem.IsChecked;
        SaveSettings();
    }

    private void LockPositionMenuItem_Click(object sender, RoutedEventArgs e) => SaveSettings();

    private void StartWithWindowsMenuItem_Click(object sender, RoutedEventArgs e)
    {
        bool enable = StartWithWindowsMenuItem.IsChecked;
        _settings.StartWithWindows = enable;
        ConfigureAutoStart(enable);
        SaveSettings();
    }

    private void Window_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (LockPositionMenuItem.IsChecked != true && e.LeftButton == MouseButtonState.Pressed)
        {
            try
            {
                DragMove();
                SaveSettings();
            }
            catch { }
        }
    }

    private void CloseMenuItem_Click(object sender, RoutedEventArgs e)
    {
        SaveSettings();
        Close();
    }

    private void Window_Closing(object sender, CancelEventArgs e)
    {
        SaveSettings();
    }

    private void Window_Closed(object sender, EventArgs e)
    {
        _clockTimer.Stop();
        _instanceTimer.Stop();
        if (_hwnd != IntPtr.Zero)
        {
            UnregisterHotKey(_hwnd, HOTKEY_TOGGLE_ID);
        }
        _hwndSource?.RemoveHook(WndProc);
        _hwndSource = null;
    }
}
