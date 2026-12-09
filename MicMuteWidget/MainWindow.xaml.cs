using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Microsoft.Win32;

namespace MicMuteWidget;

public class MicWidgetSettings
{
    public string PreferredDeviceId { get; set; } = "AUTO";
    public string Theme { get; set; } = "K688Glass";
    public string VoiceEffect { get; set; } = "MultiRipple";
    public bool SyncAllMics { get; set; } = false;
    public bool VoicePulse { get; set; } = true;
    public bool EnableMuteHotkey { get; set; } = true;
    public double Opacity { get; set; } = 0.96;
    public double Scale { get; set; } = 1.0;
    public bool Topmost { get; set; } = true;
    public bool LockPosition { get; set; } = false;
    public bool StartWithWindows { get; set; } = false;
    public double? Left { get; set; }
    public double? Top { get; set; }
}

internal sealed record WidgetTheme(
    string Bg0,
    string Bg1,
    string Bg2,
    string Bg3,
    string BorderTop,
    string BorderMid,
    string BorderBottom,
    double ReflectionOpacity,
    string InnerBorderStroke,
    string RingTrackStroke,
    string DeviceLabelColor,
    string SlashBackdropColor,
    double StatusShadowOpacity,
    string ActiveRingCore,
    string ActiveRingGlow,
    string ActiveRim,
    string ActiveIcon,
    string MutedRingCore,
    string MutedRingGlow,
    string MutedRim,
    string MutedIcon,
    string MutedSlash,
    string DiscRingCore,
    string DiscRingGlow,
    string DiscRim,
    string DiscIcon);

public partial class MainWindow : Window
{
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WM_HOTKEY = 0x0312;

    private const int HOTKEY_MUTE_ID = 0x5104;
    private const int HOTKEY_TOGGLE_VISIBILITY_ID = 0x5105;

    private const uint MOD_ALT = 0x0001;
    private const uint MOD_CONTROL = 0x0002;
    private const uint MOD_SHIFT = 0x0004;
    private const uint MOD_NOREPEAT = 0x4000;
    private const uint VK_M = 0x4D;
    private const uint VK_K = 0x4B;

    private static readonly IntPtr HWND_TOPMOST = new(-1);
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOACTIVATE = 0x0010;

    private const double DragThresholdPx = 8.0;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

    private readonly CoreAudioMicController _micController = new();
    private readonly DispatcherTimer _meterTimer;
    private readonly DispatcherTimer _instanceTimer;
    private readonly DispatcherTimer _reconnectTimer;
    private readonly DispatcherTimer _topmostTimer;
    private readonly string _baseDir;
    private readonly string _settingsPath;
    private readonly string _instanceFilePath;
    private readonly string _closeSignalPath;
    private readonly string _instanceId = Guid.NewGuid().ToString("N");
    private readonly double[] _echoLevels = new double[4];

    private MicWidgetSettings _settings = new();
    private IntPtr _hwnd;
    private HwndSource? _hwndSource;
    private bool _isInitializing = true;
    private bool _closedBySignal;
    private bool _allowClose;
    private bool _isHiddenByHotkey;
    private bool _isPointerDown;
    private bool _didDrag;
    private Point _pointerDownPos;
    private double _smoothedPeak;
    private double _baseGlowBlur = 26.0;
    private double _baseGlowOpacity = 0.48;
    private int _rippleRingIndex;
    private DateTime _lastRippleUtc = DateTime.MinValue;
    private WidgetTheme _activeTheme = GetTheme("K688Glass");
    private bool IsAuraWaveTheme => string.Equals(_settings.Theme, "AuraWave", StringComparison.OrdinalIgnoreCase);

    public MainWindow()
    {
        InitializeComponent();

        _baseDir = ResolveBaseDirectory();
        _settingsPath = Path.Combine(_baseDir, "mic_settings.json");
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

        _micController.SyncAllMics = _settings.SyncAllMics;
        _micController.EnableMeterStream = _settings.VoicePulse;
        _micController.StateChanged += () => Dispatcher.BeginInvoke(UpdateVisualState);
        _micController.DevicesChanged += () => Dispatcher.BeginInvoke(ScheduleReconnect);
        _micController.Attach(_settings.PreferredDeviceId);

        _meterTimer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(33)
        };
        _meterTimer.Tick += (_, _) => UpdateVoicePulse();

        _instanceTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(500)
        };
        _instanceTimer.Tick += (_, _) =>
        {
            if (ShouldCloseForNewerInstance())
            {
                _closedBySignal = true;
                _allowClose = true;
                Close();
            }
        };

        _reconnectTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(450)
        };
        _reconnectTimer.Tick += (_, _) =>
        {
            _reconnectTimer.Stop();
            _micController.Attach(_settings.PreferredDeviceId);
        };

        _topmostTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(3)
        };
        _topmostTimer.Tick += (_, _) => EnsureTopmost();

        SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
        if (Application.Current != null)
        {
            Application.Current.SessionEnding += OnSessionEnding;
        }

        UpdateVisualState();
        _isInitializing = false;
    }

    private static string ResolveBaseDirectory()
    {
        string current = AppContext.BaseDirectory;
        DirectoryInfo? dir = new(current);
        for (int i = 0; i < 7 && dir != null; i++)
        {
            if (File.Exists(Path.Combine(dir.FullName, "MicMuteWidget.csproj")) ||
                File.Exists(Path.Combine(dir.FullName, "mic_settings.json")))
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

        string appDirExe = Path.Combine(AppContext.BaseDirectory, "MicMuteWidget.exe");
        if (File.Exists(appDirExe)) return Path.GetFullPath(appDirExe);

        string releaseExe = Path.Combine(_baseDir, @"bin\Release\net8.0-windows\MicMuteWidget.exe");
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

            RegisterHotKey(_hwnd, HOTKEY_TOGGLE_VISIBILITY_ID, MOD_CONTROL | MOD_ALT | MOD_SHIFT | MOD_NOREPEAT, VK_K);
            UpdateMuteHotkeyRegistration();
        }
    }

    private void EnsureTopmost()
    {
        if (_hwnd != IntPtr.Zero && Topmost && !_isHiddenByHotkey && Visibility == Visibility.Visible &&
            !_isPointerDown && !WidgetContextMenu.IsOpen)
        {
            SetWindowPos(_hwnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
        }
    }

    private void ClampPositionToVirtualScreen()
    {
        double minX = SystemParameters.VirtualScreenLeft;
        double minY = SystemParameters.VirtualScreenTop;
        double maxX = minX + SystemParameters.VirtualScreenWidth - Math.Max(ActualWidth, 120);
        double maxY = minY + SystemParameters.VirtualScreenHeight - Math.Max(ActualHeight, 120);

        if (maxX >= minX) Left = Math.Clamp(Left, minX, maxX);
        if (maxY >= minY) Top = Math.Clamp(Top, minY, maxY);
    }

    private void OnDisplaySettingsChanged(object? sender, EventArgs e)
    {
        Dispatcher.BeginInvoke(() =>
        {
            ClampPositionToVirtualScreen();
            EnsureTopmost();
        });
    }

    private void OnSessionEnding(object sender, SessionEndingCancelEventArgs e)
    {
        _allowClose = true;
        SaveSettings();
    }

    private void UpdateMuteHotkeyRegistration()
    {
        if (_hwnd == IntPtr.Zero) return;

        UnregisterHotKey(_hwnd, HOTKEY_MUTE_ID);
        if (_settings.EnableMuteHotkey)
        {
            RegisterHotKey(_hwnd, HOTKEY_MUTE_ID, MOD_CONTROL | MOD_SHIFT | MOD_NOREPEAT, VK_M);
        }
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_HOTKEY)
        {
            int hotkeyId = wParam.ToInt32();
            if (hotkeyId == HOTKEY_MUTE_ID)
            {
                TriggerToggleMute();
                handled = true;
            }
            else if (hotkeyId == HOTKEY_TOGGLE_VISIBILITY_ID)
            {
                ToggleWidgetVisibility();
                handled = true;
            }
        }
        return IntPtr.Zero;
    }

    private void ToggleWidgetVisibility()
    {
        if (_isHiddenByHotkey || Visibility != Visibility.Visible)
        {
            _isHiddenByHotkey = false;
            Show();
            UpdateVisualState();
        }
        else
        {
            _isHiddenByHotkey = true;
            if (WidgetContextMenu.IsOpen) WidgetContextMenu.IsOpen = false;
            Hide();
        }
    }

    private void LoadSettings()
    {
        try
        {
            if (File.Exists(_settingsPath))
            {
                string json = File.ReadAllText(_settingsPath);
                _settings = JsonSerializer.Deserialize<MicWidgetSettings>(json) ?? new MicWidgetSettings();
            }
        }
        catch
        {
            _settings = new MicWidgetSettings();
        }

        if (_settings.Left.HasValue && _settings.Top.HasValue)
        {
            Left = _settings.Left.Value;
            Top = _settings.Top.Value;
        }
        else
        {
            Left = SystemParameters.WorkArea.Right - 240;
            Top = SystemParameters.WorkArea.Bottom - 240;
        }

        OpacitySlider.Value = Math.Clamp(_settings.Opacity, 0.25, 1.0);
        ScaleSlider.Value = Math.Clamp(_settings.Scale, 0.25, 1.80);

        SyncAllMicsMenuItem.IsChecked = _settings.SyncAllMics;
        VoicePulseMenuItem.IsChecked = _settings.VoicePulse;
        GlobalHotkeyMenuItem.IsChecked = _settings.EnableMuteHotkey;

        Topmost = _settings.Topmost;
        TopmostMenuItem.IsChecked = _settings.Topmost;
        LockPositionMenuItem.IsChecked = _settings.LockPosition;
        StartWithWindowsMenuItem.IsChecked = _settings.StartWithWindows;

        ApplySelectedTheme(_settings.Theme);
        ApplyVoiceEffectSelection(_settings.VoiceEffect);
        ApplyOpacity(OpacitySlider.Value);
        ApplyScale(ScaleSlider.Value);
    }

    private void SaveSettings()
    {
        if (_isInitializing || _closedBySignal) return;
        try
        {
            _settings.SyncAllMics = SyncAllMicsMenuItem.IsChecked;
            _settings.VoicePulse = VoicePulseMenuItem.IsChecked;
            _settings.EnableMuteHotkey = GlobalHotkeyMenuItem.IsChecked;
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
                runKey?.SetValue("MicMuteWidget", $"\"{exePath}\"");
            }
            else
            {
                runKey?.DeleteValue("MicMuteWidget", throwOnMissingValue: false);
                try
                {
                    using RegistryKey? approvedKey = Registry.CurrentUser.OpenSubKey(
                        @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run", writable: true);
                    approvedKey?.DeleteValue("MicMuteWidget", throwOnMissingValue: false);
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

        _meterTimer.Start();
        _instanceTimer.Start();
        _topmostTimer.Start();
        ClampPositionToVirtualScreen();
        EnsureTopmost();
    }

    private void ScheduleReconnect()
    {
        _reconnectTimer.Stop();
        _reconnectTimer.Start();
    }

    private void TriggerToggleMute()
    {
        if (!_micController.IsConnected)
        {
            _micController.Attach(_settings.PreferredDeviceId);
            if (!_micController.IsConnected) return;
        }

        if (_micController.ToggleMute())
        {
            AnimateBounce();
        }
    }

    private void UpdateVisualState()
    {
        _micController.RefreshMeterStream();
        WidgetTheme theme = _activeTheme;

        if (!_micController.IsConnected)
        {
            ApplyStateColors(
                ringCore: ParseColor(theme.DiscRingCore),
                ringGlow: ParseColor(theme.DiscRingGlow),
                ambientRim: ParseColor(theme.DiscRim),
                iconFill: ParseColor(theme.DiscIcon),
                slashColor: ParseColor(theme.MutedSlash),
                statusText: "SIN MICRO",
                externalStatusText: "Sin micro",
                showSlash: false,
                glowBlur: 18,
                glowOpacity: 0.30);

            DeviceLabelText.Text = "DESCONECTADO";
            ToggleMuteMenuItem.IsEnabled = false;
            ToggleMuteMenuItem.Header = "🎙️ Sin micrófono disponible";
            ButtonSurface.ToolTip = "No se detectó ningún micrófono activo.\nClic derecho para seleccionar dispositivo.";
            return;
        }

        ToggleMuteMenuItem.IsEnabled = true;

        if (_micController.IsMuted)
        {
            ApplyStateColors(
                ringCore: ParseColor(theme.MutedRingCore),
                ringGlow: ParseColor(theme.MutedRingGlow),
                ambientRim: ParseColor(theme.MutedRim),
                iconFill: ParseColor(theme.MutedIcon),
                slashColor: ParseColor(theme.MutedSlash),
                statusText: "MUTEADO",
                externalStatusText: "Silenciado",
                showSlash: true,
                glowBlur: 28,
                glowOpacity: 0.56);

            ToggleMuteMenuItem.Header = _settings.EnableMuteHotkey
                ? "🎙️ Activar micrófono (Ctrl+Shift+M)"
                : "🎙️ Activar micrófono";
        }
        else
        {
            ApplyStateColors(
                ringCore: ParseColor(theme.ActiveRingCore),
                ringGlow: ParseColor(theme.ActiveRingGlow),
                ambientRim: ParseColor(theme.ActiveRim),
                iconFill: ParseColor(theme.ActiveIcon),
                slashColor: ParseColor(theme.MutedSlash),
                statusText: "ACTIVO",
                externalStatusText: "Activo",
                showSlash: false,
                glowBlur: 26,
                glowOpacity: 0.48);

            ToggleMuteMenuItem.Header = _settings.EnableMuteHotkey
                ? "🔇 Mutear micrófono (Ctrl+Shift+M)"
                : "🔇 Mutear micrófono";
        }

        string fullName = _micController.ActiveDeviceName;
        DeviceLabelText.Text = FormatCompactDeviceName(fullName);

        string stateLabel = _micController.IsMuted ? "MUTEADO" : "ACTIVO";
        string hotkeyHint = _settings.EnableMuteHotkey ? "Ctrl+Shift+M" : "Clic en el botón";
        ButtonSurface.ToolTip = $"{fullName}\nEstado: {stateLabel} ({hotkeyHint})\nClic: Mutear/Desmutear · Arrastrar: Mover · Clic derecho: Opciones";
    }

    private void ApplyStateColors(
        Color ringCore,
        Color ringGlow,
        Color ambientRim,
        Color iconFill,
        Color slashColor,
        string statusText,
        string externalStatusText,
        bool showSlash,
        double glowBlur,
        double glowOpacity)
    {
        if (IsAuraWaveTheme)
        {
            if (!_micController.IsConnected)
            {
                RingCoreEllipse.Stroke = new SolidColorBrush(ringCore);
            }
            else
            {
                LinearGradientBrush ringGrad = new()
                {
                    StartPoint = new Point(0.5, 0.0),
                    EndPoint = new Point(0.5, 1.0)
                };
                if (_micController.IsMuted)
                {
                    ringGrad.GradientStops.Add(new GradientStop(ParseColor("#FF7A6B"), 0.0));
                    ringGrad.GradientStops.Add(new GradientStop(ParseColor("#FF4D54"), 1.0));
                }
                else
                {
                    ringGrad.GradientStops.Add(new GradientStop(ParseColor("#6EFFB8"), 0.0));
                    ringGrad.GradientStops.Add(new GradientStop(ParseColor("#36E2EB"), 1.0));
                }
                RingCoreEllipse.Stroke = ringGrad;
            }

            ApplyAuraBodyGradient(_micController.IsConnected && _micController.IsMuted);

            AuraOuterThinRing.Stroke = new SolidColorBrush(Color.FromArgb(0x70, ringCore.R, ringCore.G, ringCore.B));

            ExternalStatusText.Text = externalStatusText;
            ExternalStatusText.Foreground = new SolidColorBrush(ringCore);
        }
        else
        {
            RingCoreEllipse.Stroke = new SolidColorBrush(ringCore);
        }

        RingGlowEllipse.Stroke = new SolidColorBrush(Color.FromArgb(0xCC, ringGlow.R, ringGlow.G, ringGlow.B));
        AmbientGlowEllipse.Stroke = new SolidColorBrush(ambientRim);
        OuterGlowEffect.Color = ringGlow;
        _baseGlowBlur = glowBlur;
        _baseGlowOpacity = glowOpacity;
        OuterGlowEffect.BlurRadius = glowBlur;
        OuterGlowEffect.Opacity = glowOpacity;

        WaveRing1.Stroke = new SolidColorBrush(ringCore);
        WaveRing1Glow.Color = ringGlow;
        WaveRing2.Stroke = new SolidColorBrush(Color.FromArgb(0xDC, ringGlow.R, ringGlow.G, ringGlow.B));
        WaveRing3.Stroke = new SolidColorBrush(Color.FromArgb(0xC8, ringCore.R, ringCore.G, ringCore.B));
        WaveRing4.Stroke = new SolidColorBrush(Color.FromArgb(0xB0, ringGlow.R, ringGlow.G, ringGlow.B));

        RadialGradientBrush auraBrush = new();
        auraBrush.GradientStops.Add(new GradientStop(Color.FromArgb(0xCC, ringGlow.R, ringGlow.G, ringGlow.B), 0.0));
        auraBrush.GradientStops.Add(new GradientStop(Color.FromArgb(0x66, ringGlow.R, ringGlow.G, ringGlow.B), 0.58));
        auraBrush.GradientStops.Add(new GradientStop(Color.FromArgb(0x18, ringGlow.R, ringGlow.G, ringGlow.B), 0.82));
        auraBrush.GradientStops.Add(new GradientStop(Color.FromArgb(0x00, ringGlow.R, ringGlow.G, ringGlow.B), 1.0));
        SoftAuraEllipse.Fill = auraBrush;

        if (!_micController.IsConnected || _micController.IsMuted)
        {
            ResetVoiceWaves();
        }

        SolidColorBrush iconBrush = new(iconFill);
        MicCapsuleShape.Fill = iconBrush;
        MicCradlePath.Stroke = iconBrush;
        MicStemLine.Stroke = iconBrush;
        MicBaseLine.Stroke = iconBrush;
        StatusText.Foreground = iconBrush;
        StatusText.Text = statusText;
        MicSlashPath.Stroke = new SolidColorBrush(slashColor);

        Visibility slashVisibility = showSlash ? Visibility.Visible : Visibility.Collapsed;
        MicSlashPath.Visibility = slashVisibility;
        MicSlashBackdrop.Visibility = slashVisibility;
    }

    private void ApplyAuraBodyGradient(bool isMuted)
    {
        RadialGradientBrush bgBrush = new()
        {
            Center = new Point(0.5, 0.45),
            GradientOrigin = new Point(0.45, 0.35),
            RadiusX = 0.78,
            RadiusY = 0.78
        };

        if (isMuted)
        {
            bgBrush.GradientStops.Add(new GradientStop(ParseColor("#922A161A"), 0.0));
            bgBrush.GradientStops.Add(new GradientStop(ParseColor("#9E1E1014"), 0.50));
            bgBrush.GradientStops.Add(new GradientStop(ParseColor("#B2140A0D"), 1.0));
        }
        else
        {
            bgBrush.GradientStops.Add(new GradientStop(ParseColor("#92162635"), 0.0));
            bgBrush.GradientStops.Add(new GradientStop(ParseColor("#9E101D2A"), 0.50));
            bgBrush.GradientStops.Add(new GradientStop(ParseColor("#B2091119"), 1.0));
        }

        GlassBody.Background = bgBrush;
    }

    private void ApplySelectedTheme(string? themeKey)
    {
        string normalized = themeKey switch
        {
            "CyberNeon" => "CyberNeon",
            "StealthCarbon" => "StealthCarbon",
            "FrostLight" => "FrostLight",
            "SunsetGold" => "SunsetGold",
            "AuraWave" => "AuraWave",
            _ => "K688Glass"
        };

        _settings.Theme = normalized;
        WidgetTheme theme = GetTheme(normalized);
        _activeTheme = theme;

        RadialGradientBrush bgBrush = new()
        {
            Center = new Point(0.35, 0.28),
            GradientOrigin = new Point(0.30, 0.22),
            RadiusX = 0.78,
            RadiusY = 0.78
        };
        bgBrush.GradientStops.Add(new GradientStop(ParseColor(theme.Bg0), 0.0));
        bgBrush.GradientStops.Add(new GradientStop(ParseColor(theme.Bg1), 0.42));
        bgBrush.GradientStops.Add(new GradientStop(ParseColor(theme.Bg2), 0.82));
        bgBrush.GradientStops.Add(new GradientStop(ParseColor(theme.Bg3), 1.0));
        GlassBody.Background = bgBrush;

        LinearGradientBrush borderBrush = new()
        {
            StartPoint = new Point(0.1, 0.0),
            EndPoint = new Point(0.9, 1.0)
        };
        borderBrush.GradientStops.Add(new GradientStop(ParseColor(theme.BorderTop), 0.0));
        borderBrush.GradientStops.Add(new GradientStop(ParseColor(theme.BorderMid), 0.45));
        borderBrush.GradientStops.Add(new GradientStop(ParseColor(theme.BorderBottom), 1.0));
        GlassBody.BorderBrush = borderBrush;

        GlassReflectionPath.Opacity = theme.ReflectionOpacity;
        InnerBorderEllipse.Stroke = new SolidColorBrush(ParseColor(theme.InnerBorderStroke));
        RingTrackEllipse.Stroke = new SolidColorBrush(ParseColor(theme.RingTrackStroke));
        DeviceLabelText.Foreground = new SolidColorBrush(ParseColor(theme.DeviceLabelColor));
        MicSlashBackdrop.Stroke = new SolidColorBrush(ParseColor(theme.SlashBackdropColor));
        StatusTextShadow.Opacity = theme.StatusShadowOpacity;

        if (IsAuraWaveTheme)
        {
            AuraWaveVisuals.Visibility = Visibility.Visible;
            ExternalStatusText.Visibility = Visibility.Visible;
            StatusText.Visibility = Visibility.Collapsed;
            DeviceLabelText.Visibility = Visibility.Collapsed;
            MicIconViewbox.Width = 68;
            MicIconViewbox.Height = 68;
            CenterContentPanel.Margin = new Thickness(0);
            GlassBody.BorderThickness = new Thickness(0);
            Geometry slashGeom = Geometry.Parse("M 9,9 L 39,39");
            MicSlashPath.Data = slashGeom;
            MicSlashBackdrop.Data = slashGeom;
        }
        else
        {
            AuraWaveVisuals.Visibility = Visibility.Collapsed;
            ExternalStatusText.Visibility = Visibility.Collapsed;
            StatusText.Visibility = Visibility.Visible;
            DeviceLabelText.Visibility = Visibility.Visible;
            MicIconViewbox.Width = 48;
            MicIconViewbox.Height = 48;
            CenterContentPanel.Margin = new Thickness(0, 4, 0, 0);
            GlassBody.BorderThickness = new Thickness(1.8);
            Geometry slashGeom = Geometry.Parse("M 9,39 L 39,9");
            MicSlashPath.Data = slashGeom;
            MicSlashBackdrop.Data = slashGeom;
        }

        ResetVoiceWaves();

        ThemeK688GlassMenuItem.IsChecked = normalized == "K688Glass";
        ThemeCyberNeonMenuItem.IsChecked = normalized == "CyberNeon";
        ThemeStealthCarbonMenuItem.IsChecked = normalized == "StealthCarbon";
        ThemeFrostLightMenuItem.IsChecked = normalized == "FrostLight";
        ThemeSunsetGoldMenuItem.IsChecked = normalized == "SunsetGold";
        ThemeAuraWaveMenuItem.IsChecked = normalized == "AuraWave";
    }

    private static WidgetTheme GetTheme(string key) => key switch
    {
        "AuraWave" => new WidgetTheme(
            Bg0: "#92162635", Bg1: "#9E101D2A", Bg2: "#A80C1620", Bg3: "#B2091119",
            BorderTop: "#14FFFFFF", BorderMid: "#08FFFFFF", BorderBottom: "#14FFFFFF",
            ReflectionOpacity: 0.0,
            InnerBorderStroke: "#00FFFFFF",
            RingTrackStroke: "#12FFFFFF",
            DeviceLabelColor: "#8FA8BC",
            SlashBackdropColor: "#B0111922",
            StatusShadowOpacity: 0.55,
            ActiveRingCore: "#5AFAC4", ActiveRingGlow: "#36E4D8", ActiveRim: "#00000000", ActiveIcon: "#DCE6F0",
            MutedRingCore: "#FF6B61", MutedRingGlow: "#FF4B4B", MutedRim: "#00000000", MutedIcon: "#CBD5E0", MutedSlash: "#FF6259",
            DiscRingCore: "#8A9AA8", DiscRingGlow: "#6A7A88", DiscRim: "#00000000", DiscIcon: "#A8B8C6"),
        "CyberNeon" => new WidgetTheme(
            Bg0: "#D6281A4A", Bg1: "#E0171030", Bg2: "#EC0D0920", Bg3: "#F2080514",
            BorderTop: "#B080F6FF", BorderMid: "#44B57AFF", BorderBottom: "#77FF44CC",
            ReflectionOpacity: 0.90,
            InnerBorderStroke: "#2E7CE8FF",
            RingTrackStroke: "#24FFFFFF",
            DeviceLabelColor: "#A6B8FF",
            SlashBackdropColor: "#EC0D0920",
            StatusShadowOpacity: 0.55,
            ActiveRingCore: "#68F7FF", ActiveRingGlow: "#00D8FF", ActiveRim: "#6600D8FF", ActiveIcon: "#E6FCFF",
            MutedRingCore: "#FF52D1", MutedRingGlow: "#FF009D", MutedRim: "#70FF009D", MutedIcon: "#FFD8F2", MutedSlash: "#FF52D1",
            DiscRingCore: "#9498B8", DiscRingGlow: "#6E7399", DiscRim: "#446E7399", DiscIcon: "#B2B7D4"),

        "StealthCarbon" => new WidgetTheme(
            Bg0: "#E6282B30", Bg1: "#EE1A1C20", Bg2: "#F4101215", Bg3: "#F80A0B0D",
            BorderTop: "#66FFFFFF", BorderMid: "#22FFFFFF", BorderBottom: "#448A94A0",
            ReflectionOpacity: 0.35,
            InnerBorderStroke: "#18FFFFFF",
            RingTrackStroke: "#1CFFFFFF",
            DeviceLabelColor: "#8A94A0",
            SlashBackdropColor: "#F0101215",
            StatusShadowOpacity: 0.50,
            ActiveRingCore: "#E2EDF8", ActiveRingGlow: "#7CB4DC", ActiveRim: "#487CB4DC", ActiveIcon: "#F2F6FA",
            MutedRingCore: "#FF9447", MutedRingGlow: "#FF5E14", MutedRim: "#60FF5E14", MutedIcon: "#FFE2CC", MutedSlash: "#FF9447",
            DiscRingCore: "#707882", DiscRingGlow: "#525860", DiscRim: "#36525860", DiscIcon: "#8A929C"),

        "FrostLight" => new WidgetTheme(
            Bg0: "#ECFFFFFF", Bg1: "#E4F0F5FA", Bg2: "#E2DFE8F2", Bg3: "#E6D2DEE9",
            BorderTop: "#EEFFFFFF", BorderMid: "#88FFFFFF", BorderBottom: "#88AFC4D8",
            ReflectionOpacity: 0.85,
            InnerBorderStroke: "#30000000",
            RingTrackStroke: "#22000000",
            DeviceLabelColor: "#46586B",
            SlashBackdropColor: "#E6EEF4FA",
            StatusShadowOpacity: 0.10,
            ActiveRingCore: "#10B981", ActiveRingGlow: "#059669", ActiveRim: "#5510B981", ActiveIcon: "#0D5C3E",
            MutedRingCore: "#EF4444", MutedRingGlow: "#DC2626", MutedRim: "#60EF4444", MutedIcon: "#9F1239", MutedSlash: "#DC2626",
            DiscRingCore: "#64748B", DiscRingGlow: "#475569", DiscRim: "#4064748B", DiscIcon: "#475569"),

        "SunsetGold" => new WidgetTheme(
            Bg0: "#D8442632", Bg1: "#E22B1722", Bg2: "#EC1A0E16", Bg3: "#F211080E",
            BorderTop: "#AAFFE0B2", BorderMid: "#44FFB74D", BorderBottom: "#66FF7043",
            ReflectionOpacity: 0.85,
            InnerBorderStroke: "#28FFD180",
            RingTrackStroke: "#22FFFFFF",
            DeviceLabelColor: "#E2B89A",
            SlashBackdropColor: "#EC1A0E16",
            StatusShadowOpacity: 0.55,
            ActiveRingCore: "#FFD166", ActiveRingGlow: "#FF9F1C", ActiveRim: "#58FF9F1C", ActiveIcon: "#FFF3D6",
            MutedRingCore: "#FF4D6D", MutedRingGlow: "#E61C40", MutedRim: "#66E61C40", MutedIcon: "#FFD6DF", MutedSlash: "#FF4D6D",
            DiscRingCore: "#A88E96", DiscRingGlow: "#7E666E", DiscRim: "#447E666E", DiscIcon: "#C4ACB4"),

        _ => new WidgetTheme(
            Bg0: "#C43A4652", Bg1: "#D01F2832", Bg2: "#E012171E", Bg3: "#EA0C1016",
            BorderTop: "#AAFFFFFF", BorderMid: "#44D8F8FF", BorderBottom: "#66A0ECFF",
            ReflectionOpacity: 1.0,
            InnerBorderStroke: "#22FFFFFF",
            RingTrackStroke: "#22FFFFFF",
            DeviceLabelColor: "#9AB0C4",
            SlashBackdropColor: "#E610151C",
            StatusShadowOpacity: 0.50,
            ActiveRingCore: "#66FFB4", ActiveRingGlow: "#22E588", ActiveRim: "#5522E588", ActiveIcon: "#E8FFF3",
            MutedRingCore: "#FF5C70", MutedRingGlow: "#FF2D46", MutedRim: "#66FF2D46", MutedIcon: "#FFD6DC", MutedSlash: "#FF5C70",
            DiscRingCore: "#9AAABA", DiscRingGlow: "#7A8A9C", DiscRim: "#447A8A9C", DiscIcon: "#B0BECC")
    };

    private static Color ParseColor(string hex) => (Color)ColorConverter.ConvertFromString(hex);

    private static string FormatCompactDeviceName(string fullName)
    {
        if (string.IsNullOrWhiteSpace(fullName)) return "MICRÓFONO";
        if (fullName.Contains("fifine", StringComparison.OrdinalIgnoreCase)) return "FIFINE K688";

        int parenIdx = fullName.IndexOf('(');
        string clean = parenIdx > 0 ? fullName[..parenIdx].Trim() : fullName.Trim();
        return clean.ToUpperInvariant();
    }

    private void ApplyVoiceEffectSelection(string? effectKey)
    {
        string normalized = effectKey switch
        {
            "SoftGlow" => "SoftGlow",
            "EchoRings" => "EchoRings",
            "HaloPulse" => "HaloPulse",
            _ => "MultiRipple"
        };

        _settings.VoiceEffect = normalized;
        EffectMultiRippleMenuItem.IsChecked = normalized == "MultiRipple";
        EffectSoftGlowMenuItem.IsChecked = normalized == "SoftGlow";
        EffectEchoRingsMenuItem.IsChecked = normalized == "EchoRings";
        EffectHaloPulseMenuItem.IsChecked = normalized == "HaloPulse";

        ResetVoiceWaves();
    }

    private static void ClearRingAnimations(System.Windows.Shapes.Ellipse ring, ScaleTransform scale)
    {
        ring.BeginAnimation(OpacityProperty, null);
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        ring.Opacity = 0;
        scale.ScaleX = 1.0;
        scale.ScaleY = 1.0;
    }

    private void ResetVoiceWaves()
    {
        _smoothedPeak = 0;
        Array.Clear(_echoLevels);

        ClearRingAnimations(SoftAuraEllipse, SoftAuraScale);
        ClearRingAnimations(WaveRing1, WaveRing1Scale);
        ClearRingAnimations(WaveRing2, WaveRing2Scale);
        ClearRingAnimations(WaveRing3, WaveRing3Scale);
        ClearRingAnimations(WaveRing4, WaveRing4Scale);

        RingCoreEllipse.StrokeThickness = 4.5;
        RingGlowEllipse.StrokeThickness = 8.5;
        OuterGlowEffect.BlurRadius = _baseGlowBlur;
        OuterGlowEffect.Opacity = _baseGlowOpacity;
    }

    private void UpdateVoicePulse()
    {
        if (_isHiddenByHotkey || Visibility != Visibility.Visible) return;

        if (!_settings.VoicePulse || !_micController.IsConnected || _micController.IsMuted)
        {
            if (_smoothedPeak > 0.001 || SoftAuraEllipse.Opacity > 0.001 ||
                WaveRing1.Opacity > 0.001 || WaveRing2.Opacity > 0.001 ||
                WaveRing3.Opacity > 0.001 || WaveRing4.Opacity > 0.001)
            {
                ResetVoiceWaves();
            }
            return;
        }

        float rawPeak = _micController.GetPeakLevel();
        double gated = Math.Max(0.0, rawPeak - 0.014);
        double normalized = Math.Clamp(gated / 0.18, 0.0, 1.0);
        double energy = normalized > 0 ? Math.Pow(normalized, 0.72) : 0.0;

        _smoothedPeak = energy > _smoothedPeak
            ? (_smoothedPeak * 0.74) + (energy * 0.26)
            : (_smoothedPeak * 0.89) + (energy * 0.11);

        if (_smoothedPeak < 0.005 && energy == 0.0)
        {
            _smoothedPeak = 0;
        }

        switch (_settings.VoiceEffect)
        {
            case "SoftGlow":
                UpdateSoftGlowEffect();
                break;

            case "EchoRings":
                UpdateEchoRingsEffect();
                break;

            case "HaloPulse":
                UpdateHaloPulseEffect();
                break;

            default:
                UpdateMultiRippleEffect();
                break;
        }

        RingCoreEllipse.StrokeThickness = 4.5 + (_smoothedPeak * 1.2);
        RingGlowEllipse.StrokeThickness = 8.5 + (_smoothedPeak * 3.5);
        OuterGlowEffect.BlurRadius = _baseGlowBlur + (_smoothedPeak * 16.0);
        OuterGlowEffect.Opacity = Math.Clamp(_baseGlowOpacity + (_smoothedPeak * 0.32), 0.25, 0.88);
    }

    private void UpdateMultiRippleEffect()
    {
        SoftAuraEllipse.Opacity = 0;
        WaveRing4.Opacity = 0;

        DateTime now = DateTime.UtcNow;
        if (_smoothedPeak > 0.10 && (now - _lastRippleUtc).TotalMilliseconds >= 360)
        {
            _lastRippleUtc = now;

            (System.Windows.Shapes.Ellipse ring, ScaleTransform scale) = _rippleRingIndex switch
            {
                0 => (WaveRing1, WaveRing1Scale),
                1 => (WaveRing2, WaveRing2Scale),
                _ => (WaveRing3, WaveRing3Scale)
            };
            _rippleRingIndex = (_rippleRingIndex + 1) % 3;

            ring.StrokeThickness = 2.0;
            double clamped = Math.Clamp(_smoothedPeak, 0.12, 1.0);
            double targetScale = 1.44 + (clamped * 0.22);
            double startOpacity = 0.48 + (clamped * 0.36);

            CubicEase ease = new() { EasingMode = EasingMode.EaseOut };
            Duration duration = new(TimeSpan.FromMilliseconds(1150));

            DoubleAnimation scaleAnim = new(1.04, targetScale, duration) { EasingFunction = ease };
            DoubleAnimation opacityAnim = new(startOpacity, 0.0, duration) { EasingFunction = ease };

            scale.BeginAnimation(ScaleTransform.ScaleXProperty, scaleAnim);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, scaleAnim);
            ring.BeginAnimation(OpacityProperty, opacityAnim);
        }
    }

    private void UpdateSoftGlowEffect()
    {
        WaveRing1.Opacity = 0;
        WaveRing2.Opacity = 0;
        WaveRing3.Opacity = 0;
        WaveRing4.Opacity = 0;

        double targetScale = 1.04 + (_smoothedPeak * 0.52);
        SoftAuraScale.ScaleX = targetScale;
        SoftAuraScale.ScaleY = targetScale;
        SoftAuraEllipse.Opacity = _smoothedPeak > 0.015 ? Math.Min(0.92, 0.10 + (_smoothedPeak * 0.85)) : 0.0;
    }

    private void UpdateEchoRingsEffect()
    {
        SoftAuraEllipse.Opacity = 0;

        _echoLevels[0] = _smoothedPeak;
        _echoLevels[1] = (_echoLevels[1] * 0.72) + (_echoLevels[0] * 0.28);
        _echoLevels[2] = (_echoLevels[2] * 0.72) + (_echoLevels[1] * 0.28);
        _echoLevels[3] = (_echoLevels[3] * 0.72) + (_echoLevels[2] * 0.28);

        ApplyEchoRing(WaveRing1, WaveRing1Scale, _echoLevels[0], 1.12, 0.88);
        ApplyEchoRing(WaveRing2, WaveRing2Scale, _echoLevels[1], 1.25, 0.64);
        ApplyEchoRing(WaveRing3, WaveRing3Scale, _echoLevels[2], 1.38, 0.44);
        ApplyEchoRing(WaveRing4, WaveRing4Scale, _echoLevels[3], 1.51, 0.28);
    }

    private static void ApplyEchoRing(
        System.Windows.Shapes.Ellipse ring,
        ScaleTransform scale,
        double level,
        double baseScale,
        double maxOpacity)
    {
        ring.StrokeThickness = 1.35;
        double s = baseScale + (level * 0.09);
        scale.ScaleX = s;
        scale.ScaleY = s;
        ring.Opacity = level > 0.015 ? Math.Min(maxOpacity, maxOpacity * Math.Clamp(level * 1.15, 0.0, 1.0)) : 0.0;
    }

    private void UpdateHaloPulseEffect()
    {
        WaveRing3.Opacity = 0;
        WaveRing4.Opacity = 0;

        double auraScale = 1.02 + (_smoothedPeak * 0.28);
        SoftAuraScale.ScaleX = auraScale;
        SoftAuraScale.ScaleY = auraScale;
        SoftAuraEllipse.Opacity = _smoothedPeak > 0.015 ? Math.Min(0.82, 0.14 + (_smoothedPeak * 0.72)) : 0.0;

        WaveRing1.StrokeThickness = 2.2;
        double innerScale = 1.04 + (_smoothedPeak * 0.18);
        WaveRing1Scale.ScaleX = innerScale;
        WaveRing1Scale.ScaleY = innerScale;
        WaveRing1.Opacity = _smoothedPeak > 0.02 ? Math.Min(0.55, 0.10 + (_smoothedPeak * 0.48)) : 0.0;

        DateTime now = DateTime.UtcNow;
        if (_smoothedPeak > 0.12 && (now - _lastRippleUtc).TotalMilliseconds >= 720)
        {
            _lastRippleUtc = now;
            WaveRing2.StrokeThickness = 1.6;
            double clamped = Math.Clamp(_smoothedPeak, 0.15, 1.0);
            double targetScale = 1.48 + (clamped * 0.16);
            double startOpacity = 0.50 + (clamped * 0.35);

            CubicEase ease = new() { EasingMode = EasingMode.EaseOut };
            Duration duration = new(TimeSpan.FromMilliseconds(1050));

            DoubleAnimation scaleAnim = new(1.08, targetScale, duration) { EasingFunction = ease };
            DoubleAnimation opacityAnim = new(startOpacity, 0.0, duration) { EasingFunction = ease };

            WaveRing2Scale.BeginAnimation(ScaleTransform.ScaleXProperty, scaleAnim);
            WaveRing2Scale.BeginAnimation(ScaleTransform.ScaleYProperty, scaleAnim);
            WaveRing2.BeginAnimation(OpacityProperty, opacityAnim);
        }
    }

    private void AnimateScaleTo(double targetScale, int durationMs)
    {
        CubicEase ease = new() { EasingMode = EasingMode.EaseOut };
        DoubleAnimation anim = new(targetScale, TimeSpan.FromMilliseconds(durationMs))
        {
            EasingFunction = ease
        };
        PressScaleTransform.BeginAnimation(ScaleTransform.ScaleXProperty, anim);
        PressScaleTransform.BeginAnimation(ScaleTransform.ScaleYProperty, anim);
    }

    private void AnimateBounce()
    {
        DoubleAnimationUsingKeyFrames anim = new();
        anim.KeyFrames.Add(new EasingDoubleKeyFrame(0.93, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(60))));
        anim.KeyFrames.Add(new EasingDoubleKeyFrame(1.03, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(140))));
        anim.KeyFrames.Add(new EasingDoubleKeyFrame(1.00, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(220))));
        PressScaleTransform.BeginAnimation(ScaleTransform.ScaleXProperty, anim);
        PressScaleTransform.BeginAnimation(ScaleTransform.ScaleYProperty, anim);
    }

    private void ButtonSurface_MouseEnter(object sender, MouseEventArgs e)
    {
        if (!_isPointerDown) AnimateScaleTo(1.03, 120);
    }

    private void ButtonSurface_MouseLeave(object sender, MouseEventArgs e)
    {
        if (!_isPointerDown) AnimateScaleTo(1.0, 140);
    }

    private void ButtonSurface_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed) return;

        _pointerDownPos = e.GetPosition(this);
        _isPointerDown = true;
        _didDrag = false;

        ButtonSurface.CaptureMouse();
        AnimateScaleTo(0.95, 70);
        e.Handled = true;
    }

    private void ButtonSurface_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_isPointerDown || _didDrag || e.LeftButton != MouseButtonState.Pressed) return;
        if (LockPositionMenuItem.IsChecked == true) return;

        Point current = e.GetPosition(this);
        double dx = current.X - _pointerDownPos.X;
        double dy = current.Y - _pointerDownPos.Y;
        double distance = Math.Sqrt((dx * dx) + (dy * dy));
        if (distance <= DragThresholdPx) return;

        _didDrag = true;
        _isPointerDown = false;
        if (ButtonSurface.IsMouseCaptured) ButtonSurface.ReleaseMouseCapture();
        AnimateScaleTo(1.0, 90);

        try
        {
            DragMove();
            SaveSettings();
        }
        catch { }
    }

    private void ButtonSurface_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        bool shouldToggle = _isPointerDown && !_didDrag;
        _isPointerDown = false;
        _didDrag = false;

        if (ButtonSurface.IsMouseCaptured) ButtonSurface.ReleaseMouseCapture();

        if (shouldToggle)
        {
            TriggerToggleMute();
        }
        else
        {
            AnimateScaleTo(ButtonSurface.IsMouseOver ? 1.03 : 1.0, 120);
        }

        e.Handled = true;
    }

    private void ButtonSurface_LostMouseCapture(object sender, MouseEventArgs e)
    {
        if (_isPointerDown && !_didDrag)
        {
            _isPointerDown = false;
            AnimateScaleTo(1.0, 120);
        }
    }

    private void WidgetContextMenu_Opened(object sender, RoutedEventArgs e)
    {
        DevicesMenuItem.Items.Clear();

        MenuItem autoItem = new()
        {
            Header = "⭐ Automático (Fifine K688)",
            IsCheckable = true,
            IsChecked = string.Equals(_settings.PreferredDeviceId, "AUTO", StringComparison.OrdinalIgnoreCase)
        };
        autoItem.Click += (_, _) => SelectDevice("AUTO");
        DevicesMenuItem.Items.Add(autoItem);

        List<MicDeviceInfo> devices = _micController.GetCaptureDevices();
        if (devices.Count > 0)
        {
            DevicesMenuItem.Items.Add(new Separator());

            foreach (MicDeviceInfo dev in devices)
            {
                string prefix = dev.IsFifine ? "🎙️ " : string.Empty;
                MenuItem item = new()
                {
                    Header = $"{prefix}{dev.Name}",
                    IsCheckable = true,
                    IsChecked = string.Equals(_settings.PreferredDeviceId, dev.Id, StringComparison.OrdinalIgnoreCase)
                };
                string selectedId = dev.Id;
                item.Click += (_, _) => SelectDevice(selectedId);
                DevicesMenuItem.Items.Add(item);
            }
        }
    }

    private void SelectDevice(string deviceId)
    {
        _settings.PreferredDeviceId = deviceId;
        _micController.SelectDevice(deviceId);
        SaveSettings();
    }

    private void ToggleMuteMenuItem_Click(object sender, RoutedEventArgs e) => TriggerToggleMute();

    private void SyncAllMicsMenuItem_Click(object sender, RoutedEventArgs e)
    {
        _settings.SyncAllMics = SyncAllMicsMenuItem.IsChecked;
        _micController.SyncAllMics = _settings.SyncAllMics;
        SaveSettings();
    }

    private void VoicePulseMenuItem_Click(object sender, RoutedEventArgs e)
    {
        _settings.VoicePulse = VoicePulseMenuItem.IsChecked;
        _micController.EnableMeterStream = _settings.VoicePulse;
        _micController.RefreshMeterStream();
        if (!_settings.VoicePulse)
        {
            ResetVoiceWaves();
        }
        SaveSettings();
    }

    private void VoiceEffectMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem item && item.Tag is string effectKey)
        {
            if (!VoicePulseMenuItem.IsChecked)
            {
                VoicePulseMenuItem.IsChecked = true;
                _settings.VoicePulse = true;
                _micController.EnableMeterStream = true;
                _micController.RefreshMeterStream();
            }

            ApplyVoiceEffectSelection(effectKey);
            SaveSettings();
        }
    }

    private void GlobalHotkeyMenuItem_Click(object sender, RoutedEventArgs e)
    {
        _settings.EnableMuteHotkey = GlobalHotkeyMenuItem.IsChecked;
        UpdateMuteHotkeyRegistration();
        UpdateVisualState();
        SaveSettings();
    }

    private void ThemeMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem item && item.Tag is string themeKey)
        {
            ApplySelectedTheme(themeKey);
            UpdateVisualState();
            SaveSettings();
        }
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

    private void ToggleVisibilityMenuItem_Click(object sender, RoutedEventArgs e) => ToggleWidgetVisibility();

    private void CloseMenuItem_Click(object sender, RoutedEventArgs e)
    {
        _allowClose = true;
        SaveSettings();
        Close();
    }

    private void Window_Closing(object sender, CancelEventArgs e)
    {
        if (!_allowClose)
        {
            e.Cancel = true;
            return;
        }
        SaveSettings();
    }

    private void Window_Closed(object sender, EventArgs e)
    {
        _meterTimer.Stop();
        _instanceTimer.Stop();
        _reconnectTimer.Stop();
        _topmostTimer.Stop();

        SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
        if (Application.Current != null)
        {
            Application.Current.SessionEnding -= OnSessionEnding;
        }

        if (_hwnd != IntPtr.Zero)
        {
            UnregisterHotKey(_hwnd, HOTKEY_MUTE_ID);
            UnregisterHotKey(_hwnd, HOTKEY_TOGGLE_VISIBILITY_ID);
        }

        _hwndSource?.RemoveHook(WndProc);
        _hwndSource = null;
        _micController.Dispose();
    }
}
