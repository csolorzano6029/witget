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

public partial class MainWindow : Window
{
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WM_HOTKEY = 0x0312;

    private const int HOTKEY_MUTE_ID = 0x5104;
    private const int HOTKEY_TOGGLE_VISIBILITY_ID = 0x5105;

    private const uint MOD_CONTROL = 0x0002;
    private const uint MOD_SHIFT = 0x0004;
    private const uint MOD_NOREPEAT = 0x4000;
    private const uint VK_M = 0x4D;
    private const uint VK_K = 0x4B;

    private const double DragThresholdPx = 6.0;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    private readonly CoreAudioMicController _micController = new();
    private readonly DispatcherTimer _meterTimer;
    private readonly DispatcherTimer _instanceTimer;
    private readonly DispatcherTimer _reconnectTimer;
    private readonly string _baseDir;
    private readonly string _settingsPath;
    private readonly string _instanceFilePath;
    private readonly string _closeSignalPath;
    private readonly string _instanceId = Guid.NewGuid().ToString("N");

    private MicWidgetSettings _settings = new();
    private IntPtr _hwnd;
    private HwndSource? _hwndSource;
    private bool _isInitializing = true;
    private bool _closedBySignal;
    private bool _isHiddenByHotkey;
    private bool _isPointerDown;
    private bool _didDrag;
    private Point _pointerDownPos;
    private double _smoothedPeak;
    private double _baseGlowBlur = 26.0;
    private double _baseGlowOpacity = 0.48;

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
        _micController.StateChanged += () => Dispatcher.BeginInvoke(UpdateVisualState);
        _micController.DevicesChanged += () => Dispatcher.BeginInvoke(ScheduleReconnect);
        _micController.Attach(_settings.PreferredDeviceId);

        _meterTimer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(65)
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

            RegisterHotKey(_hwnd, HOTKEY_TOGGLE_VISIBILITY_ID, MOD_CONTROL | MOD_SHIFT | MOD_NOREPEAT, VK_K);
            UpdateMuteHotkeyRegistration();
        }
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
        ScaleSlider.Value = Math.Clamp(_settings.Scale, 0.50, 1.80);

        SyncAllMicsMenuItem.IsChecked = _settings.SyncAllMics;
        VoicePulseMenuItem.IsChecked = _settings.VoicePulse;
        GlobalHotkeyMenuItem.IsChecked = _settings.EnableMuteHotkey;

        Topmost = _settings.Topmost;
        TopmostMenuItem.IsChecked = _settings.Topmost;
        LockPositionMenuItem.IsChecked = _settings.LockPosition;
        StartWithWindowsMenuItem.IsChecked = _settings.StartWithWindows;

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
        if (!_micController.IsConnected)
        {
            ApplyTheme(
                ringCore: Color.FromRgb(154, 170, 186),
                ringGlow: Color.FromRgb(122, 138, 156),
                ambientRim: Color.FromArgb(0x44, 0x7A, 0x8A, 0x9C),
                iconFill: Color.FromRgb(176, 190, 204),
                statusText: "SIN MICRO",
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
            ApplyTheme(
                ringCore: Color.FromRgb(255, 92, 112),
                ringGlow: Color.FromRgb(255, 45, 70),
                ambientRim: Color.FromArgb(0x66, 0xFF, 0x2D, 0x46),
                iconFill: Color.FromRgb(255, 214, 220),
                statusText: "MUTEADO",
                showSlash: true,
                glowBlur: 28,
                glowOpacity: 0.56);

            ToggleMuteMenuItem.Header = _settings.EnableMuteHotkey
                ? "🎙️ Activar micrófono (Ctrl+Shift+M)"
                : "🎙️ Activar micrófono";
        }
        else
        {
            ApplyTheme(
                ringCore: Color.FromRgb(102, 255, 180),
                ringGlow: Color.FromRgb(34, 229, 136),
                ambientRim: Color.FromArgb(0x55, 0x22, 0xE5, 0x88),
                iconFill: Color.FromRgb(232, 255, 243),
                statusText: "ACTIVO",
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

    private void ApplyTheme(
        Color ringCore,
        Color ringGlow,
        Color ambientRim,
        Color iconFill,
        string statusText,
        bool showSlash,
        double glowBlur,
        double glowOpacity)
    {
        RingCoreEllipse.Stroke = new SolidColorBrush(ringCore);
        RingGlowEllipse.Stroke = new SolidColorBrush(Color.FromArgb(0xCC, ringGlow.R, ringGlow.G, ringGlow.B));
        AmbientGlowEllipse.Stroke = new SolidColorBrush(ambientRim);
        OuterGlowEffect.Color = ringGlow;
        _baseGlowBlur = glowBlur;
        _baseGlowOpacity = glowOpacity;
        OuterGlowEffect.BlurRadius = glowBlur;
        OuterGlowEffect.Opacity = glowOpacity;

        SolidColorBrush iconBrush = new(iconFill);
        MicCapsuleShape.Fill = iconBrush;
        MicCradlePath.Stroke = iconBrush;
        MicStemLine.Stroke = iconBrush;
        MicBaseLine.Stroke = iconBrush;
        StatusText.Foreground = iconBrush;
        StatusText.Text = statusText;

        Visibility slashVisibility = showSlash ? Visibility.Visible : Visibility.Collapsed;
        MicSlashPath.Visibility = slashVisibility;
        MicSlashBackdrop.Visibility = slashVisibility;
    }

    private static string FormatCompactDeviceName(string fullName)
    {
        if (string.IsNullOrWhiteSpace(fullName)) return "MICRÓFONO";
        if (fullName.Contains("fifine", StringComparison.OrdinalIgnoreCase)) return "FIFINE K688";

        int parenIdx = fullName.IndexOf('(');
        string clean = parenIdx > 0 ? fullName[..parenIdx].Trim() : fullName.Trim();
        return clean.ToUpperInvariant();
    }

    private void UpdateVoicePulse()
    {
        if (_isHiddenByHotkey || Visibility != Visibility.Visible) return;

        if (!_settings.VoicePulse || !_micController.IsConnected || _micController.IsMuted)
        {
            if (_smoothedPeak > 0.001)
            {
                _smoothedPeak = 0;
                OuterGlowEffect.BlurRadius = _baseGlowBlur;
                OuterGlowEffect.Opacity = _baseGlowOpacity;
            }
            return;
        }

        float rawPeak = _micController.GetPeakLevel();
        double boosted = Math.Min(1.0, Math.Pow(rawPeak, 0.55) * 1.35);
        _smoothedPeak = (_smoothedPeak * 0.65) + (boosted * 0.35);

        OuterGlowEffect.BlurRadius = _baseGlowBlur + (_smoothedPeak * 16.0);
        OuterGlowEffect.Opacity = Math.Clamp(_baseGlowOpacity + (_smoothedPeak * 0.34), 0.25, 0.88);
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
        if (ButtonSurface.IsMouseCaptured) ButtonSurface.ReleaseMouseCapture();

        bool shouldToggle = _isPointerDown && !_didDrag;
        _isPointerDown = false;
        _didDrag = false;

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
        SaveSettings();
    }

    private void GlobalHotkeyMenuItem_Click(object sender, RoutedEventArgs e)
    {
        _settings.EnableMuteHotkey = GlobalHotkeyMenuItem.IsChecked;
        UpdateMuteHotkeyRegistration();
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
        SaveSettings();
        Close();
    }

    private void Window_Closing(object sender, CancelEventArgs e)
    {
        SaveSettings();
    }

    private void Window_Closed(object sender, EventArgs e)
    {
        _meterTimer.Stop();
        _instanceTimer.Stop();
        _reconnectTimer.Stop();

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
