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

    private static readonly double[] SideEqWeights = { 0.48, 0.78, 1.0, 0.82, 0.52 };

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
    private readonly double[] _sideEqLevels = new double[5];
    private readonly double[] _radialBandLevels = new double[18];
    private readonly System.Windows.Shapes.Line[] _radialBars = new System.Windows.Shapes.Line[36];
    private readonly System.Windows.Shapes.Rectangle[] _leftEqBars = new System.Windows.Shapes.Rectangle[5];
    private readonly System.Windows.Shapes.Rectangle[] _rightEqBars = new System.Windows.Shapes.Rectangle[5];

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
    private double _prevEnergy;
    private int _rippleRingIndex;
    private int _doubleBeatPair;
    private double _orbitAngle1;
    private double _orbitAngle2;
    private double _segAngle1;
    private double _segAngle2;
    private DateTime _lastRippleUtc = DateTime.MinValue;
    private WidgetTheme _activeTheme = WidgetThemeCatalog.GetTheme("K688Glass");

    private string CurrentDesign => WidgetThemeCatalog.NormalizeDesign(_settings.Design, _settings.Theme);
    private bool IsAuraMinimalDesign => CurrentDesign == "AuraMinimal";
    private bool IsAuraWaveTheme => string.Equals(_settings.Theme, "AuraWave", StringComparison.OrdinalIgnoreCase);
    private bool IsFrostLightTheme => string.Equals(_settings.Theme, "FrostLight", StringComparison.OrdinalIgnoreCase);
    private bool IsTransparentMinimalTheme => string.Equals(_settings.Theme, "TransparentMinimal", StringComparison.OrdinalIgnoreCase);
    private bool IsTransparentBgEffective => _settings.TransparentBackground || IsTransparentMinimalTheme;

    public MainWindow()
    {
        InitializeComponent();
        BuildRadialBars();
        BuildSideEqBars();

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

    private void BuildRadialBars()
    {
        const double center = 140.0;
        const double innerRadius = 88.0;

        for (int i = 0; i < _radialBars.Length; i++)
        {
            double angle = (i * 2.0 * Math.PI) / _radialBars.Length;
            double cos = Math.Cos(angle);
            double sin = Math.Sin(angle);

            System.Windows.Shapes.Line bar = new()
            {
                X1 = center + (innerRadius * cos),
                Y1 = center + (innerRadius * sin),
                X2 = center + ((innerRadius + 3.0) * cos),
                Y2 = center + ((innerRadius + 3.0) * sin),
                Stroke = Brushes.White,
                StrokeThickness = 2.1,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round
            };
            _radialBars[i] = bar;
            RadialBarsCanvas.Children.Add(bar);
        }
    }

    private void BuildSideEqBars()
    {
        for (int i = 0; i < 5; i++)
        {
            System.Windows.Shapes.Rectangle leftBar = new()
            {
                Width = 5,
                Height = 10,
                RadiusX = 2.5,
                RadiusY = 2.5,
                Fill = Brushes.White,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = i < 4 ? new Thickness(0, 0, 4, 0) : new Thickness(0)
            };
            _leftEqBars[i] = leftBar;
            LeftSideEq.Children.Add(leftBar);

            System.Windows.Shapes.Rectangle rightBar = new()
            {
                Width = 5,
                Height = 10,
                RadiusX = 2.5,
                RadiusY = 2.5,
                Fill = Brushes.White,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = i < 4 ? new Thickness(0, 0, 4, 0) : new Thickness(0)
            };
            _rightEqBars[i] = rightBar;
            RightSideEq.Children.Add(rightBar);
        }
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
            EnsureTopmost();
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

        _settings.Design = WidgetThemeCatalog.NormalizeDesign(_settings.Design, _settings.Theme);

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
        TransparentBgMenuItem.IsChecked = _settings.TransparentBackground;

        Topmost = _settings.Topmost;
        TopmostMenuItem.IsChecked = _settings.Topmost;
        LockPositionMenuItem.IsChecked = _settings.LockPosition;
        StartWithWindowsMenuItem.IsChecked = _settings.StartWithWindows;

        ApplySelectedDesign(_settings.Design);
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
            _settings.TransparentBackground = TransparentBgMenuItem.IsChecked;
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
                ringCore: WidgetThemeCatalog.ParseColor(theme.DiscRingCore),
                ringGlow: WidgetThemeCatalog.ParseColor(theme.DiscRingGlow),
                iconFill: WidgetThemeCatalog.ParseColor(theme.DiscIcon),
                slashColor: WidgetThemeCatalog.ParseColor(theme.MutedSlash),
                statusText: "SIN MICRO",
                externalStatusText: "Sin micro",
                compactStatusText: "SIN MICRO",
                showSlash: false);

            DeviceLabelText.Text = "DESCONECTADO";
            CapsuleDeviceText.Text = "DESCONECTADO";
            StudioDeviceText.Text = "DESCONECTADO";
            ToggleMuteMenuItem.IsEnabled = false;
            ToggleMuteMenuItem.Header = "🎙️ Sin micrófono disponible";
            ButtonSurface.ToolTip = "No se detectó ningún micrófono activo.\nClic derecho para seleccionar dispositivo.";
            return;
        }

        ToggleMuteMenuItem.IsEnabled = true;

        if (_micController.IsMuted)
        {
            ApplyStateColors(
                ringCore: WidgetThemeCatalog.ParseColor(theme.MutedRingCore),
                ringGlow: WidgetThemeCatalog.ParseColor(theme.MutedRingGlow),
                iconFill: WidgetThemeCatalog.ParseColor(theme.MutedIcon),
                slashColor: WidgetThemeCatalog.ParseColor(theme.MutedSlash),
                statusText: "MUTEADO",
                externalStatusText: "Silenciado",
                compactStatusText: "MUTED",
                showSlash: true);

            ToggleMuteMenuItem.Header = _settings.EnableMuteHotkey
                ? "🎙️ Activar micrófono (Ctrl+Shift+M)"
                : "🎙️ Activar micrófono";
        }
        else
        {
            ApplyStateColors(
                ringCore: WidgetThemeCatalog.ParseColor(theme.ActiveRingCore),
                ringGlow: WidgetThemeCatalog.ParseColor(theme.ActiveRingGlow),
                iconFill: WidgetThemeCatalog.ParseColor(theme.ActiveIcon),
                slashColor: WidgetThemeCatalog.ParseColor(theme.MutedSlash),
                statusText: "ACTIVO",
                externalStatusText: "Activo",
                compactStatusText: "ON AIR",
                showSlash: false);

            ToggleMuteMenuItem.Header = _settings.EnableMuteHotkey
                ? "🔇 Mutear micrófono (Ctrl+Shift+M)"
                : "🔇 Mutear micrófono";
        }

        string fullName = _micController.ActiveDeviceName;
        string compactName = FormatCompactDeviceName(fullName);
        DeviceLabelText.Text = compactName;
        CapsuleDeviceText.Text = compactName;
        StudioDeviceText.Text = compactName;

        string stateLabel = _micController.IsMuted ? "MUTEADO" : "ACTIVO";
        string hotkeyHint = _settings.EnableMuteHotkey ? "Ctrl+Shift+M" : "Clic en el botón";
        ButtonSurface.ToolTip = $"{fullName}\nEstado: {stateLabel} ({hotkeyHint})\nClic: Mutear/Desmutear · Arrastrar: Mover · Clic derecho: Opciones";
    }

    private void ApplyStateColors(
        Color ringCore,
        Color ringGlow,
        Color iconFill,
        Color slashColor,
        string statusText,
        string externalStatusText,
        string compactStatusText,
        bool showSlash)
    {
        bool isFrostMutedRed = IsFrostLightTheme && !IsTransparentBgEffective && _micController.IsConnected && _micController.IsMuted;

        SolidColorBrush coreBrush = isFrostMutedRed ? new SolidColorBrush(Colors.White) : new SolidColorBrush(ringCore);
        SolidColorBrush glowBrush = isFrostMutedRed ? new SolidColorBrush(WidgetThemeCatalog.ParseColor("#FF4D5E")) : new SolidColorBrush(ringGlow);
        SolidColorBrush slashBrush = isFrostMutedRed ? new SolidColorBrush(Colors.White) : new SolidColorBrush(slashColor);

        Color effectiveIconColor = isFrostMutedRed
            ? Colors.White
            : (IsTransparentBgEffective && IsFrostLightTheme ? ringCore : iconFill);
        SolidColorBrush iconBrush = new(effectiveIconColor);

        if (isFrostMutedRed)
        {
            ApplyFrostLightMutedRedSurface();
        }
        else if (IsFrostLightTheme && !IsTransparentBgEffective)
        {
            ApplyThemeSurfaces(_activeTheme);
            SolidColorBrush labelBrush = new(WidgetThemeCatalog.ParseColor(_activeTheme.DeviceLabelColor));
            DeviceLabelText.Foreground = labelBrush;
            CapsuleDeviceText.Foreground = labelBrush;
            StudioDeviceText.Foreground = labelBrush;
        }

        // Anillo principal (circular / minimal)
        if (IsAuraWaveTheme && IsAuraMinimalDesign && _micController.IsConnected)
        {
            LinearGradientBrush ringGrad = new()
            {
                StartPoint = new Point(0.5, 0.0),
                EndPoint = new Point(0.5, 1.0)
            };
            if (_micController.IsMuted)
            {
                ringGrad.GradientStops.Add(new GradientStop(WidgetThemeCatalog.ParseColor("#E0283C"), 0.0));
                ringGrad.GradientStops.Add(new GradientStop(WidgetThemeCatalog.ParseColor("#991020"), 1.0));
            }
            else
            {
                ringGrad.GradientStops.Add(new GradientStop(WidgetThemeCatalog.ParseColor("#6EFFB8"), 0.0));
                ringGrad.GradientStops.Add(new GradientStop(WidgetThemeCatalog.ParseColor("#36E2EB"), 1.0));
            }
            RingCoreEllipse.Stroke = ringGrad;
        }
        else
        {
            RingCoreEllipse.Stroke = coreBrush;
        }

        if (IsAuraWaveTheme && IsAuraMinimalDesign && !IsTransparentBgEffective)
        {
            ApplyAuraBodyGradient(_micController.IsConnected && _micController.IsMuted);
        }

        AuraOuterThinRing.Stroke = new SolidColorBrush(Color.FromArgb(0x70, ringCore.R, ringCore.G, ringCore.B));
        ExternalStatusText.Text = externalStatusText;
        ExternalStatusText.Foreground = new SolidColorBrush(ringCore);

        // Circular Classic / Minimal icon & labels
        MicCapsuleShape.Fill = iconBrush;
        MicCradlePath.Stroke = iconBrush;
        MicStemLine.Stroke = iconBrush;
        MicBaseLine.Stroke = iconBrush;
        StatusText.Foreground = iconBrush;
        StatusText.Text = statusText;
        MicSlashPath.Stroke = slashBrush;
        Visibility slashVisibility = showSlash ? Visibility.Visible : Visibility.Collapsed;
        MicSlashPath.Visibility = slashVisibility;
        MicSlashBackdrop.Visibility = slashVisibility;

        // Capsule Pill
        CapsuleBody.BorderBrush = coreBrush;
        CapsuleIconBadge.BorderBrush = coreBrush;
        CapsuleIconBadge.Background = isFrostMutedRed
            ? new SolidColorBrush(Color.FromArgb(0x36, 0xFF, 0xFF, 0xFF))
            : new SolidColorBrush(Color.FromArgb(0x28, ringGlow.R, ringGlow.G, ringGlow.B));
        CapsuleMicCapsule.Fill = iconBrush;
        CapsuleMicCradle.Stroke = iconBrush;
        CapsuleMicStem.Stroke = iconBrush;
        CapsuleMicBase.Stroke = iconBrush;
        CapsuleMicSlash.Stroke = slashBrush;
        CapsuleMicSlash.Visibility = slashVisibility;
        CapsuleStatusText.Text = statusText;
        CapsuleStatusText.Foreground = coreBrush;
        CapsuleEqBar0.Fill = coreBrush;
        CapsuleEqBar1.Fill = coreBrush;
        CapsuleEqBar2.Fill = coreBrush;
        CapsuleEqBar3.Fill = coreBrush;
        CapsuleEqBar4.Fill = coreBrush;

        // Hex Cyber
        HexRingPolygon.Stroke = coreBrush;
        HexMicCapsule.Fill = iconBrush;
        HexMicCradle.Stroke = iconBrush;
        HexMicStem.Stroke = iconBrush;
        HexMicBase.Stroke = iconBrush;
        HexMicSlash.Stroke = slashBrush;
        HexMicSlash.Visibility = slashVisibility;
        HexStatusText.Text = compactStatusText;
        HexStatusText.Foreground = coreBrush;

        // Stream Deck Squircle
        DeckBody.BorderBrush = coreBrush;
        DeckLedDot.Fill = coreBrush;
        DeckMicCapsule.Fill = iconBrush;
        DeckMicCradle.Stroke = iconBrush;
        DeckMicStem.Stroke = iconBrush;
        DeckMicBase.Stroke = iconBrush;
        DeckMicSlash.Stroke = slashBrush;
        DeckMicSlash.Visibility = slashVisibility;
        DeckStatusText.Text = _micController.IsConnected ? (_micController.IsMuted ? "MUTED" : "MIC ON") : "OFFLINE";
        DeckStatusText.Foreground = coreBrush;

        // Studio On-Air Badge
        StudioBody.BorderBrush = coreBrush;
        StudioLedStrip.Background = coreBrush;
        StudioMicCapsule.Fill = iconBrush;
        StudioMicCradle.Stroke = iconBrush;
        StudioMicStem.Stroke = iconBrush;
        StudioMicBase.Stroke = iconBrush;
        StudioMicSlash.Stroke = slashBrush;
        StudioMicSlash.Visibility = slashVisibility;
        StudioStatusText.Text = compactStatusText;
        StudioStatusText.Foreground = coreBrush;
        StudioVuFill.Background = coreBrush;

        // Voice wave layers & equalizers
        WaveRing1.BorderBrush = coreBrush;
        WaveRing2.BorderBrush = new SolidColorBrush(Color.FromArgb(0xDC, ringGlow.R, ringGlow.G, ringGlow.B));
        WaveRing3.BorderBrush = new SolidColorBrush(Color.FromArgb(0xC8, ringCore.R, ringCore.G, ringCore.B));
        WaveRing4.BorderBrush = new SolidColorBrush(Color.FromArgb(0xB0, ringGlow.R, ringGlow.G, ringGlow.B));

        OrbitArcInner.Stroke = coreBrush;
        OrbitArcOuter.Stroke = glowBrush;
        SegmentedRingInner.Stroke = coreBrush;
        SegmentedRingOuter.Stroke = glowBrush;

        for (int i = 0; i < _radialBars.Length; i++)
        {
            _radialBars[i].Stroke = (i % 2 == 0) ? coreBrush : glowBrush;
        }
        for (int i = 0; i < _leftEqBars.Length; i++)
        {
            _leftEqBars[i].Fill = (i % 2 == 0) ? coreBrush : glowBrush;
            _rightEqBars[i].Fill = (i % 2 == 0) ? coreBrush : glowBrush;
        }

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
            bgBrush.GradientStops.Add(new GradientStop(WidgetThemeCatalog.ParseColor("#9C2C0E14"), 0.0));
            bgBrush.GradientStops.Add(new GradientStop(WidgetThemeCatalog.ParseColor("#AA1D080D"), 0.50));
            bgBrush.GradientStops.Add(new GradientStop(WidgetThemeCatalog.ParseColor("#BA120508"), 1.0));
        }
        else
        {
            bgBrush.GradientStops.Add(new GradientStop(WidgetThemeCatalog.ParseColor("#92162635"), 0.0));
            bgBrush.GradientStops.Add(new GradientStop(WidgetThemeCatalog.ParseColor("#9E101D2A"), 0.50));
            bgBrush.GradientStops.Add(new GradientStop(WidgetThemeCatalog.ParseColor("#B2091119"), 1.0));
        }

        GlassBody.Background = bgBrush;
    }

    private void ApplySelectedDesign(string? designKey)
    {
        string normalized = WidgetThemeCatalog.NormalizeDesign(designKey, _settings.Theme);
        _settings.Design = normalized;

        bool isCircleLayout = normalized is "ClassicCircle" or "AuraMinimal";
        DesignCircleRoot.Visibility = isCircleLayout ? Visibility.Visible : Visibility.Collapsed;
        DesignCapsuleRoot.Visibility = normalized == "CapsulePill" ? Visibility.Visible : Visibility.Collapsed;
        DesignHexRoot.Visibility = normalized == "HexCyber" ? Visibility.Visible : Visibility.Collapsed;
        DesignDeckRoot.Visibility = normalized == "SquircleDeck" ? Visibility.Visible : Visibility.Collapsed;
        DesignStudioRoot.Visibility = normalized == "StudioBadge" ? Visibility.Visible : Visibility.Collapsed;

        // Adaptar forma de los 4 anillos de onda al diseño activo
        (double w, double h, double radius) = normalized switch
        {
            "CapsulePill" => (236.0, 68.0, 34.0),
            "SquircleDeck" => (152.0, 152.0, 28.0),
            "StudioBadge" => (224.0, 78.0, 16.0),
            _ => (168.0, 168.0, 84.0)
        };

        foreach (Border ring in new[] { WaveRing1, WaveRing2, WaveRing3, WaveRing4 })
        {
            ring.Width = w;
            ring.Height = h;
            ring.CornerRadius = new CornerRadius(radius);
        }

        SoftAuraEllipse.Width = w;
        SoftAuraEllipse.Height = h;

        // Configurar contenido interior del círculo para Clásico vs Minimal
        if (normalized == "AuraMinimal")
        {
            ExternalStatusText.Visibility = Visibility.Visible;
            StatusText.Visibility = Visibility.Collapsed;
            DeviceLabelText.Visibility = Visibility.Collapsed;
            MicIconViewbox.Width = 68;
            MicIconViewbox.Height = 68;
            CenterContentPanel.Margin = new Thickness(0);
            Geometry slashGeom = Geometry.Parse("M 9,9 L 39,39");
            MicSlashPath.Data = slashGeom;
            MicSlashBackdrop.Data = slashGeom;
        }
        else
        {
            ExternalStatusText.Visibility = Visibility.Collapsed;
            StatusText.Visibility = Visibility.Visible;
            DeviceLabelText.Visibility = Visibility.Visible;
            MicIconViewbox.Width = 48;
            MicIconViewbox.Height = 48;
            CenterContentPanel.Margin = new Thickness(0, 4, 0, 0);
            Geometry slashGeom = Geometry.Parse("M 9,39 L 39,9");
            MicSlashPath.Data = slashGeom;
            MicSlashBackdrop.Data = slashGeom;
        }

        AuraWaveVisuals.Visibility = (IsAuraWaveTheme && IsAuraMinimalDesign) ? Visibility.Visible : Visibility.Collapsed;

        DesignClassicCircleMenuItem.IsChecked = normalized == "ClassicCircle";
        DesignAuraMinimalMenuItem.IsChecked = normalized == "AuraMinimal";
        DesignCapsulePillMenuItem.IsChecked = normalized == "CapsulePill";
        DesignHexCyberMenuItem.IsChecked = normalized == "HexCyber";
        DesignSquircleDeckMenuItem.IsChecked = normalized == "SquircleDeck";
        DesignStudioBadgeMenuItem.IsChecked = normalized == "StudioBadge";

        ResetVoiceWaves();
    }

    private void ApplySelectedTheme(string? themeKey)
    {
        string normalized = WidgetThemeCatalog.NormalizeTheme(themeKey);
        _settings.Theme = normalized;
        WidgetTheme theme = WidgetThemeCatalog.GetTheme(normalized);
        _activeTheme = theme;

        SolidColorBrush labelBrush = new(WidgetThemeCatalog.ParseColor(theme.DeviceLabelColor));
        DeviceLabelText.Foreground = labelBrush;
        CapsuleDeviceText.Foreground = labelBrush;
        StudioDeviceText.Foreground = labelBrush;

        if (IsTransparentBgEffective)
        {
            SolidColorBrush hitTestClear = new(Color.FromArgb(0x02, 0, 0, 0));

            GlassBody.Background = hitTestClear;
            GlassBody.BorderBrush = Brushes.Transparent;
            GlassBody.BorderThickness = new Thickness(0);
            GlassReflectionPath.Opacity = 0.0;
            InnerBorderEllipse.Stroke = Brushes.Transparent;
            RingTrackEllipse.Stroke = new SolidColorBrush(Color.FromArgb(0x14, 0xFF, 0xFF, 0xFF));
            MicSlashBackdrop.Stroke = new SolidColorBrush(Color.FromArgb(0x01, 0, 0, 0));

            CapsuleBody.Background = hitTestClear;
            HexBgPolygon.Fill = hitTestClear;
            HexBgPolygon.Stroke = Brushes.Transparent;
            DeckBody.Background = hitTestClear;
            DeckInnerBevel.BorderBrush = Brushes.Transparent;
            StudioBody.Background = hitTestClear;
            StudioVuTrack.Background = new SolidColorBrush(Color.FromArgb(0x28, 0xFF, 0xFF, 0xFF));
        }
        else
        {
            ApplyThemeSurfaces(theme);
        }

        StatusTextShadow.Opacity = IsTransparentBgEffective ? 0.65 : theme.StatusShadowOpacity;
        AuraWaveVisuals.Visibility = (IsAuraWaveTheme && IsAuraMinimalDesign) ? Visibility.Visible : Visibility.Collapsed;

        ThemeK688GlassMenuItem.IsChecked = normalized == "K688Glass";
        ThemeCyberNeonMenuItem.IsChecked = normalized == "CyberNeon";
        ThemeStealthCarbonMenuItem.IsChecked = normalized == "StealthCarbon";
        ThemeFrostLightMenuItem.IsChecked = normalized == "FrostLight";
        ThemeSunsetGoldMenuItem.IsChecked = normalized == "SunsetGold";
        ThemeAuraWaveMenuItem.IsChecked = normalized == "AuraWave";
        ThemeTransparentMinimalMenuItem.IsChecked = normalized == "TransparentMinimal";
        ThemeSakuraPinkMenuItem.IsChecked = normalized == "SakuraPink";
        ThemeAmethystVioletMenuItem.IsChecked = normalized == "AmethystViolet";
        ThemeLavaOrangeMenuItem.IsChecked = normalized == "LavaOrange";
        ThemeArcticIceMenuItem.IsChecked = normalized == "ArcticIce";
        ThemeEmeraldMatrixMenuItem.IsChecked = normalized == "EmeraldMatrix";

        ResetVoiceWaves();
    }

    private void ApplyThemeSurfaces(WidgetTheme theme)
    {
        RadialGradientBrush bgBrush = new()
        {
            Center = new Point(0.35, 0.28),
            GradientOrigin = new Point(0.30, 0.22),
            RadiusX = 0.78,
            RadiusY = 0.78
        };
        bgBrush.GradientStops.Add(new GradientStop(WidgetThemeCatalog.ParseColor(theme.Bg0), 0.0));
        bgBrush.GradientStops.Add(new GradientStop(WidgetThemeCatalog.ParseColor(theme.Bg1), 0.42));
        bgBrush.GradientStops.Add(new GradientStop(WidgetThemeCatalog.ParseColor(theme.Bg2), 0.82));
        bgBrush.GradientStops.Add(new GradientStop(WidgetThemeCatalog.ParseColor(theme.Bg3), 1.0));

        LinearGradientBrush borderBrush = new()
        {
            StartPoint = new Point(0.1, 0.0),
            EndPoint = new Point(0.9, 1.0)
        };
        borderBrush.GradientStops.Add(new GradientStop(WidgetThemeCatalog.ParseColor(theme.BorderTop), 0.0));
        borderBrush.GradientStops.Add(new GradientStop(WidgetThemeCatalog.ParseColor(theme.BorderMid), 0.45));
        borderBrush.GradientStops.Add(new GradientStop(WidgetThemeCatalog.ParseColor(theme.BorderBottom), 1.0));

        GlassBody.Background = bgBrush;
        GlassBody.BorderBrush = borderBrush;
        GlassBody.BorderThickness = (IsAuraWaveTheme && IsAuraMinimalDesign) ? new Thickness(0) : new Thickness(1.8);

        GlassReflectionPath.Opacity = theme.ReflectionOpacity;
        InnerBorderEllipse.Stroke = new SolidColorBrush(WidgetThemeCatalog.ParseColor(theme.InnerBorderStroke));
        RingTrackEllipse.Stroke = new SolidColorBrush(WidgetThemeCatalog.ParseColor(theme.RingTrackStroke));
        MicSlashBackdrop.Stroke = new SolidColorBrush(WidgetThemeCatalog.ParseColor(theme.SlashBackdropColor));

        CapsuleBody.Background = bgBrush;
        HexBgPolygon.Fill = bgBrush;
        HexBgPolygon.Stroke = borderBrush;
        DeckBody.Background = bgBrush;
        DeckInnerBevel.BorderBrush = new SolidColorBrush(WidgetThemeCatalog.ParseColor(theme.InnerBorderStroke));
        StudioBody.Background = bgBrush;
        StudioVuTrack.Background = new SolidColorBrush(WidgetThemeCatalog.ParseColor(theme.RingTrackStroke));
    }

    private void ApplyFrostLightMutedRedSurface()
    {
        RadialGradientBrush bgBrush = new()
        {
            Center = new Point(0.35, 0.28),
            GradientOrigin = new Point(0.30, 0.22),
            RadiusX = 0.78,
            RadiusY = 0.78
        };
        bgBrush.GradientStops.Add(new GradientStop(WidgetThemeCatalog.ParseColor("#ECDC2236"), 0.0));
        bgBrush.GradientStops.Add(new GradientStop(WidgetThemeCatalog.ParseColor("#EEB51426"), 0.42));
        bgBrush.GradientStops.Add(new GradientStop(WidgetThemeCatalog.ParseColor("#F28E0B1A"), 0.82));
        bgBrush.GradientStops.Add(new GradientStop(WidgetThemeCatalog.ParseColor("#F66E0612"), 1.0));

        LinearGradientBrush borderBrush = new()
        {
            StartPoint = new Point(0.1, 0.0),
            EndPoint = new Point(0.9, 1.0)
        };
        borderBrush.GradientStops.Add(new GradientStop(WidgetThemeCatalog.ParseColor("#CCFF9AA4"), 0.0));
        borderBrush.GradientStops.Add(new GradientStop(WidgetThemeCatalog.ParseColor("#66FF4056"), 0.45));
        borderBrush.GradientStops.Add(new GradientStop(WidgetThemeCatalog.ParseColor("#99C81428"), 1.0));

        GlassBody.Background = bgBrush;
        GlassBody.BorderBrush = borderBrush;
        GlassBody.BorderThickness = new Thickness(1.8);

        GlassReflectionPath.Opacity = 0.75;
        InnerBorderEllipse.Stroke = new SolidColorBrush(WidgetThemeCatalog.ParseColor("#38FFFFFF"));
        RingTrackEllipse.Stroke = new SolidColorBrush(WidgetThemeCatalog.ParseColor("#2EFFFFFF"));
        MicSlashBackdrop.Stroke = new SolidColorBrush(WidgetThemeCatalog.ParseColor("#E6880C1A"));

        SolidColorBrush mutedLabelBrush = new(WidgetThemeCatalog.ParseColor("#FFDCE0"));
        DeviceLabelText.Foreground = mutedLabelBrush;
        CapsuleDeviceText.Foreground = mutedLabelBrush;
        StudioDeviceText.Foreground = mutedLabelBrush;

        CapsuleBody.Background = bgBrush;
        HexBgPolygon.Fill = bgBrush;
        HexBgPolygon.Stroke = borderBrush;
        DeckBody.Background = bgBrush;
        DeckInnerBevel.BorderBrush = new SolidColorBrush(WidgetThemeCatalog.ParseColor("#38FFFFFF"));
        StudioBody.Background = bgBrush;
        StudioVuTrack.Background = new SolidColorBrush(WidgetThemeCatalog.ParseColor("#2EFFFFFF"));
    }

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
            "SideBars" => "SideBars",
            "RadialBars" => "RadialBars",
            "OrbitArcs" => "OrbitArcs",
            "DoubleBeat" => "DoubleBeat",
            "SegmentedRing" => "SegmentedRing",
            _ => "MultiRipple"
        };

        _settings.VoiceEffect = normalized;
        EffectMultiRippleMenuItem.IsChecked = normalized == "MultiRipple";
        EffectSoftGlowMenuItem.IsChecked = normalized == "SoftGlow";
        EffectEchoRingsMenuItem.IsChecked = normalized == "EchoRings";
        EffectHaloPulseMenuItem.IsChecked = normalized == "HaloPulse";
        EffectSideBarsMenuItem.IsChecked = normalized == "SideBars";
        EffectRadialBarsMenuItem.IsChecked = normalized == "RadialBars";
        EffectOrbitArcsMenuItem.IsChecked = normalized == "OrbitArcs";
        EffectDoubleBeatMenuItem.IsChecked = normalized == "DoubleBeat";
        EffectSegmentedRingMenuItem.IsChecked = normalized == "SegmentedRing";

        Visibility sideEqVis = (normalized == "SideBars" && _settings.VoicePulse) ? Visibility.Visible : Visibility.Collapsed;
        LeftSideEq.Visibility = sideEqVis;
        RightSideEq.Visibility = sideEqVis;

        ResetVoiceWaves();
    }

    private static void ClearRingAnimations(FrameworkElement ring, ScaleTransform scale)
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
        _prevEnergy = 0;
        Array.Clear(_echoLevels);
        Array.Clear(_sideEqLevels);
        Array.Clear(_radialBandLevels);

        ClearRingAnimations(SoftAuraEllipse, SoftAuraScale);
        ClearRingAnimations(WaveRing1, WaveRing1Scale);
        ClearRingAnimations(WaveRing2, WaveRing2Scale);
        ClearRingAnimations(WaveRing3, WaveRing3Scale);
        ClearRingAnimations(WaveRing4, WaveRing4Scale);

        RadialBarsCanvas.Opacity = 0;
        OrbitArcsCanvas.Opacity = 0;
        OrbitInnerScale.ScaleX = OrbitInnerScale.ScaleY = 1.0;
        OrbitOuterScale.ScaleX = OrbitOuterScale.ScaleY = 1.0;
        SegmentedHudGrid.Opacity = 0;
        SegInnerScale.ScaleX = SegInnerScale.ScaleY = 1.0;
        SegOuterScale.ScaleX = SegOuterScale.ScaleY = 1.0;

        LeftSideEq.Opacity = 0;
        RightSideEq.Opacity = 0;
        for (int i = 0; i < 5; i++)
        {
            _leftEqBars[i].Height = 8;
            _rightEqBars[i].Height = 8;
        }

        // Indicadores integrados de Cápsula y Estudio
        CapsuleEqBar0.Height = 6;
        CapsuleEqBar1.Height = 10;
        CapsuleEqBar2.Height = 14;
        CapsuleEqBar3.Height = 10;
        CapsuleEqBar4.Height = 6;
        StudioVuFill.Width = 0;

        RingCoreEllipse.StrokeThickness = 4.5;
    }

    private void UpdateVoicePulse()
    {
        if (_isHiddenByHotkey || Visibility != Visibility.Visible) return;

        if (!_settings.VoicePulse || !_micController.IsConnected || _micController.IsMuted)
        {
            if (_smoothedPeak > 0.001 || SoftAuraEllipse.Opacity > 0.001 ||
                WaveRing1.Opacity > 0.001 || WaveRing2.Opacity > 0.001 ||
                WaveRing3.Opacity > 0.001 || WaveRing4.Opacity > 0.001 ||
                RadialBarsCanvas.Opacity > 0.001 || OrbitArcsCanvas.Opacity > 0.001 ||
                SegmentedHudGrid.Opacity > 0.001 || LeftSideEq.Opacity > 0.001 ||
                StudioVuFill.Width > 0.5)
            {
                ResetVoiceWaves();
            }
            return;
        }

        float rawPeak = _micController.GetPeakLevel();
        double gated = Math.Max(0.0, rawPeak - 0.014);
        double normalized = Math.Clamp(gated / 0.18, 0.0, 1.0);
        double energy = normalized > 0 ? Math.Pow(normalized, 0.72) : 0.0;
        double delta = Math.Abs(energy - _prevEnergy);
        _prevEnergy = energy;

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
                HideExtraVisualizers();
                UpdateSoftGlowEffect();
                break;

            case "EchoRings":
                HideExtraVisualizers();
                UpdateEchoRingsEffect();
                break;

            case "HaloPulse":
                HideExtraVisualizers();
                UpdateHaloPulseEffect();
                break;

            case "SideBars":
                RadialBarsCanvas.Opacity = 0;
                OrbitArcsCanvas.Opacity = 0;
                SegmentedHudGrid.Opacity = 0;
                UpdateSideBarsEffect(energy, delta);
                break;

            case "RadialBars":
                OrbitArcsCanvas.Opacity = 0;
                SegmentedHudGrid.Opacity = 0;
                LeftSideEq.Opacity = 0;
                RightSideEq.Opacity = 0;
                UpdateRadialBarsEffect(energy, delta);
                break;

            case "OrbitArcs":
                RadialBarsCanvas.Opacity = 0;
                SegmentedHudGrid.Opacity = 0;
                LeftSideEq.Opacity = 0;
                RightSideEq.Opacity = 0;
                UpdateOrbitArcsEffect();
                break;

            case "DoubleBeat":
                HideExtraVisualizers();
                UpdateDoubleBeatEffect();
                break;

            case "SegmentedRing":
                RadialBarsCanvas.Opacity = 0;
                OrbitArcsCanvas.Opacity = 0;
                LeftSideEq.Opacity = 0;
                RightSideEq.Opacity = 0;
                UpdateSegmentedRingEffect();
                break;

            default:
                HideExtraVisualizers();
                UpdateMultiRippleEffect();
                break;
        }

        UpdateInlineDesignMeters(energy);
        RingCoreEllipse.StrokeThickness = 4.5 + (_smoothedPeak * 1.0);
    }

    private void HideExtraVisualizers()
    {
        RadialBarsCanvas.Opacity = 0;
        OrbitArcsCanvas.Opacity = 0;
        SegmentedHudGrid.Opacity = 0;
        LeftSideEq.Opacity = 0;
        RightSideEq.Opacity = 0;
    }

    private void UpdateInlineDesignMeters(double energy)
    {
        string design = CurrentDesign;
        if (design == "CapsulePill")
        {
            double lvl = Math.Clamp(_smoothedPeak * 0.75 + energy * 0.25, 0, 1);
            CapsuleEqBar0.Height = 6 + (lvl * 10);
            CapsuleEqBar1.Height = 8 + (lvl * 15);
            CapsuleEqBar2.Height = 10 + (lvl * 18);
            CapsuleEqBar3.Height = 8 + (lvl * 15);
            CapsuleEqBar4.Height = 6 + (lvl * 10);
        }
        else if (design == "StudioBadge")
        {
            double maxTrackWidth = Math.Max(StudioVuTrack.ActualWidth, 194.0);
            StudioVuFill.Width = Math.Clamp(_smoothedPeak * maxTrackWidth, 0, maxTrackWidth);
        }
    }

    private void UpdateMultiRippleEffect()
    {
        SoftAuraEllipse.Opacity = 0;
        WaveRing4.Opacity = 0;

        DateTime now = DateTime.UtcNow;
        if (_smoothedPeak > 0.10 && (now - _lastRippleUtc).TotalMilliseconds >= 360)
        {
            _lastRippleUtc = now;

            (Border ring, ScaleTransform scale) = _rippleRingIndex switch
            {
                0 => (WaveRing1, WaveRing1Scale),
                1 => (WaveRing2, WaveRing2Scale),
                _ => (WaveRing3, WaveRing3Scale)
            };
            _rippleRingIndex = (_rippleRingIndex + 1) % 3;

            ring.BorderThickness = new Thickness(2.0);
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
        Border ring,
        ScaleTransform scale,
        double level,
        double baseScale,
        double maxOpacity)
    {
        ring.BorderThickness = new Thickness(1.35);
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

        WaveRing1.BorderThickness = new Thickness(2.2);
        double innerScale = 1.04 + (_smoothedPeak * 0.18);
        WaveRing1Scale.ScaleX = innerScale;
        WaveRing1Scale.ScaleY = innerScale;
        WaveRing1.Opacity = _smoothedPeak > 0.02 ? Math.Min(0.55, 0.10 + (_smoothedPeak * 0.48)) : 0.0;

        DateTime now = DateTime.UtcNow;
        if (_smoothedPeak > 0.12 && (now - _lastRippleUtc).TotalMilliseconds >= 720)
        {
            _lastRippleUtc = now;
            WaveRing2.BorderThickness = new Thickness(1.6);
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

    private void UpdateSideBarsEffect(double energy, double delta)
    {
        SoftAuraEllipse.Opacity = 0;
        WaveRing1.Opacity = 0;
        WaveRing2.Opacity = 0;
        WaveRing3.Opacity = 0;
        WaveRing4.Opacity = 0;

        if (_smoothedPeak <= 0.015)
        {
            LeftSideEq.Opacity = 0;
            RightSideEq.Opacity = 0;
            return;
        }

        double containerOpacity = Math.Min(0.96, 0.25 + (_smoothedPeak * 0.75));
        LeftSideEq.Opacity = containerOpacity;
        RightSideEq.Opacity = containerOpacity;

        double t = Environment.TickCount64 / 1000.0;
        for (int i = 0; i < 5; i++)
        {
            double shimmer = 0.78 + (0.22 * Math.Sin((t * (6.5 + i * 1.4)) + (i * 1.1)));
            double target = Math.Clamp(((_smoothedPeak * 0.72) + (energy * 0.28) + (delta * 0.35)) * SideEqWeights[i] * shimmer, 0.0, 1.0);
            _sideEqLevels[i] = target > _sideEqLevels[i]
                ? (_sideEqLevels[i] * 0.42) + (target * 0.58)
                : (_sideEqLevels[i] * 0.80) + (target * 0.20);

            double hLeft = 8.0 + (_sideEqLevels[i] * 44.0);
            double hRight = 8.0 + (_sideEqLevels[4 - i] * 44.0);
            _leftEqBars[i].Height = hLeft;
            _rightEqBars[4 - i].Height = hRight;
        }
    }

    private void UpdateRadialBarsEffect(double energy, double delta)
    {
        SoftAuraEllipse.Opacity = 0;
        WaveRing1.Opacity = 0;
        WaveRing2.Opacity = 0;
        WaveRing3.Opacity = 0;
        WaveRing4.Opacity = 0;

        if (_smoothedPeak <= 0.015)
        {
            RadialBarsCanvas.Opacity = 0;
            return;
        }

        RadialBarsCanvas.Opacity = Math.Min(0.94, 0.20 + (_smoothedPeak * 0.78));
        double t = Environment.TickCount64 / 1000.0;

        // 18 bandas simétricas izquierda/derecha con caída orgánica
        for (int b = 0; b < 18; b++)
        {
            double envelope = 0.45 + (0.55 * Math.Sin((b / 17.0) * Math.PI));
            double motion = 0.65 + (0.35 * Math.Sin((t * (5.2 + (b * 0.35))) + (b * 0.7)));
            double target = Math.Clamp(((_smoothedPeak * 0.75) + (energy * 0.25) + (delta * 0.4)) * envelope * motion, 0.0, 1.0);

            _radialBandLevels[b] = target > _radialBandLevels[b]
                ? (_radialBandLevels[b] * 0.48) + (target * 0.52)
                : (_radialBandLevels[b] * 0.84) + (target * 0.16);
        }

        const double center = 140.0;
        const double innerRadius = 88.0;

        for (int i = 0; i < _radialBars.Length; i++)
        {
            int bandIdx = i < 18 ? i : 35 - i;
            double angle = (i * 2.0 * Math.PI) / _radialBars.Length;
            double cos = Math.Cos(angle);
            double sin = Math.Sin(angle);

            double extra = 2.0 + (_radialBandLevels[bandIdx] * 34.0);
            _radialBars[i].X2 = center + ((innerRadius + extra) * cos);
            _radialBars[i].Y2 = center + ((innerRadius + extra) * sin);
        }
    }

    private void UpdateOrbitArcsEffect()
    {
        SoftAuraEllipse.Opacity = 0;
        WaveRing1.Opacity = 0;
        WaveRing2.Opacity = 0;
        WaveRing3.Opacity = 0;
        WaveRing4.Opacity = 0;

        if (_smoothedPeak <= 0.015)
        {
            OrbitArcsCanvas.Opacity = 0;
            return;
        }

        OrbitArcsCanvas.Opacity = Math.Min(0.92, 0.16 + (_smoothedPeak * 0.84));
        _orbitAngle1 = (_orbitAngle1 + 1.8 + (_smoothedPeak * 5.2)) % 360.0;
        _orbitAngle2 = (_orbitAngle2 - 1.4 - (_smoothedPeak * 4.0)) % 360.0;

        OrbitInnerRotate.Angle = _orbitAngle1;
        OrbitOuterRotate.Angle = _orbitAngle2;

        double innerScale = 1.0 + (_smoothedPeak * 0.12);
        double outerScale = 1.0 + (_smoothedPeak * 0.18);
        OrbitInnerScale.ScaleX = OrbitInnerScale.ScaleY = innerScale;
        OrbitOuterScale.ScaleX = OrbitOuterScale.ScaleY = outerScale;
    }

    private void UpdateDoubleBeatEffect()
    {
        SoftAuraEllipse.Opacity = 0;

        DateTime now = DateTime.UtcNow;
        if (_smoothedPeak > 0.11 && (now - _lastRippleUtc).TotalMilliseconds >= 780)
        {
            _lastRippleUtc = now;

            bool useFirstPair = (_doubleBeatPair++ % 2) == 0;
            (Border leadRing, ScaleTransform leadScale) = useFirstPair ? (WaveRing1, WaveRing1Scale) : (WaveRing3, WaveRing3Scale);
            (Border trailRing, ScaleTransform trailScale) = useFirstPair ? (WaveRing2, WaveRing2Scale) : (WaveRing4, WaveRing4Scale);

            double clamped = Math.Clamp(_smoothedPeak, 0.14, 1.0);
            double targetScale = 1.44 + (clamped * 0.22);
            double startOpacity = 0.54 + (clamped * 0.34);

            CubicEase ease = new() { EasingMode = EasingMode.EaseOut };
            Duration dur = new(TimeSpan.FromMilliseconds(950));

            leadRing.BorderThickness = new Thickness(2.4);
            DoubleAnimation leadScaleAnim = new(1.04, targetScale, dur) { EasingFunction = ease };
            DoubleAnimation leadOpacityAnim = new(startOpacity, 0.0, dur) { EasingFunction = ease };
            leadScale.BeginAnimation(ScaleTransform.ScaleXProperty, leadScaleAnim);
            leadScale.BeginAnimation(ScaleTransform.ScaleYProperty, leadScaleAnim);
            leadRing.BeginAnimation(OpacityProperty, leadOpacityAnim);

            trailRing.BorderThickness = new Thickness(1.5);
            TimeSpan delay = TimeSpan.FromMilliseconds(160);
            DoubleAnimation trailScaleAnim = new(1.04, targetScale + 0.06, dur) { BeginTime = delay, EasingFunction = ease };
            DoubleAnimation trailOpacityAnim = new(startOpacity * 0.72, 0.0, dur) { BeginTime = delay, EasingFunction = ease };
            trailScale.BeginAnimation(ScaleTransform.ScaleXProperty, trailScaleAnim);
            trailScale.BeginAnimation(ScaleTransform.ScaleYProperty, trailScaleAnim);
            trailRing.BeginAnimation(OpacityProperty, trailOpacityAnim);
        }
    }

    private void UpdateSegmentedRingEffect()
    {
        SoftAuraEllipse.Opacity = 0;
        WaveRing1.Opacity = 0;
        WaveRing2.Opacity = 0;
        WaveRing3.Opacity = 0;
        WaveRing4.Opacity = 0;

        if (_smoothedPeak <= 0.015)
        {
            SegmentedHudGrid.Opacity = 0;
            return;
        }

        SegmentedHudGrid.Opacity = Math.Min(0.90, 0.16 + (_smoothedPeak * 0.80));
        _segAngle1 = (_segAngle1 + 1.1 + (_smoothedPeak * 3.4)) % 360.0;
        _segAngle2 = (_segAngle2 - 0.9 - (_smoothedPeak * 2.6)) % 360.0;

        SegInnerRotate.Angle = _segAngle1;
        SegOuterRotate.Angle = _segAngle2;

        double sInner = 1.0 + (_smoothedPeak * 0.10);
        double sOuter = 1.0 + (_smoothedPeak * 0.15);
        SegInnerScale.ScaleX = SegInnerScale.ScaleY = sInner;
        SegOuterScale.ScaleX = SegOuterScale.ScaleY = sOuter;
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
        ApplyVoiceEffectSelection(_settings.VoiceEffect);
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

    private void DesignMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem item && item.Tag is string designKey)
        {
            ApplySelectedDesign(designKey);
            ApplySelectedTheme(_settings.Theme);
            UpdateVisualState();
            SaveSettings();
        }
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

    private void TransparentBgMenuItem_Click(object sender, RoutedEventArgs e)
    {
        _settings.TransparentBackground = TransparentBgMenuItem.IsChecked;
        ApplySelectedTheme(_settings.Theme);
        UpdateVisualState();
        SaveSettings();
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
        EnsureTopmost();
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
