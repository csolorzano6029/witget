using System.Runtime.InteropServices;

namespace MicMuteWidget;

public sealed record MicDeviceInfo(string Id, string Name, bool IsFifine, bool HasHardwareMute);

public sealed class CoreAudioMicController : IDisposable
{
    private const int eCapture = 1;
    private const int eConsole = 0;
    private const int eCommunications = 2;
    private const int DEVICE_STATE_ACTIVE = 1;
    private const int CLSCTX_ALL = 23;
    private const int STGM_READ = 0;
    private const uint ENDPOINT_HARDWARE_SUPPORT_MUTE = 0x2;

    private static readonly PROPERTYKEY PKEY_Device_FriendlyName = new()
    {
        fmtid = new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"),
        pid = 14
    };

    private static Guid IID_IAudioEndpointVolume = new("5CDF2C82-841E-4546-9722-0CF74078229A");
    private static Guid IID_IAudioMeterInformation = new("C02216F6-8C67-4B5B-9D00-D008E73E0064");
    private static Guid IID_IAudioClient = new("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2");

    [DllImport("ole32.dll")]
    private static extern int PropVariantClear(ref PROPVARIANT pvar);

    [DllImport("ole32.dll")]
    private static extern void CoTaskMemFree(IntPtr pv);

    private readonly object _sync = new();
    private IMMDeviceEnumerator? _enumerator;
    private IMMDevice? _activeDevice;
    private IAudioEndpointVolume? _endpointVolume;
    private IAudioMeterInformation? _meterInfo;
    private IAudioClient? _meterClient;
    private readonly VolumeCallback _volumeCallback;
    private readonly DeviceNotificationClient _notificationClient;
    private bool _notificationRegistered;
    private bool _disposed;

    public string PreferredDeviceId { get; private set; } = "AUTO";
    public bool SyncAllMics { get; set; }
    public bool EnableMeterStream { get; set; } = true;
    public bool IsConnected { get; private set; }
    public bool IsMuted { get; private set; }
    public bool HasHardwareMute { get; private set; }
    public string ActiveDeviceId { get; private set; } = string.Empty;
    public string ActiveDeviceName { get; private set; } = string.Empty;

    public event Action? StateChanged;
    public event Action? DevicesChanged;

    public CoreAudioMicController()
    {
        _volumeCallback = new VolumeCallback(OnVolumeNotify);
        _notificationClient = new DeviceNotificationClient(OnDevicesChangedNotify);

        try
        {
            _enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorCom();
            if (_enumerator.RegisterEndpointNotificationCallback(_notificationClient) == 0)
            {
                _notificationRegistered = true;
            }
        }
        catch
        {
            _enumerator = null;
        }
    }

    public void Attach(string preferredDeviceId = "AUTO")
    {
        lock (_sync)
        {
            if (_disposed) return;
            PreferredDeviceId = string.IsNullOrWhiteSpace(preferredDeviceId) ? "AUTO" : preferredDeviceId;
            AttachInternal();
        }

        StateChanged?.Invoke();
    }

    public void SelectDevice(string preferredDeviceId) => Attach(preferredDeviceId);

    public void RefreshMeterStream()
    {
        lock (_sync)
        {
            if (_disposed) return;
            if (IsConnected && !IsMuted && EnableMeterStream)
            {
                StartMeterClientInternal();
            }
            else
            {
                StopMeterClientInternal();
            }
        }
    }

    public bool SetMute(bool mute)
    {
        lock (_sync)
        {
            if (_disposed || _endpointVolume == null) return false;

            try
            {
                int hr = _endpointVolume.SetMute(mute, IntPtr.Zero);
                if (hr != 0) return false;

                if (SyncAllMics && _enumerator != null)
                {
                    MuteAllActiveCaptureDevices(mute, ActiveDeviceId);
                }

                if (_endpointVolume.GetMute(out bool actualMute) == 0)
                {
                    IsMuted = actualMute;
                }
                else
                {
                    IsMuted = mute;
                }

                if (!IsMuted && EnableMeterStream)
                {
                    StartMeterClientInternal();
                }
                else
                {
                    StopMeterClientInternal();
                }
            }
            catch
            {
                return false;
            }
        }

        StateChanged?.Invoke();
        return true;
    }

    public bool ToggleMute()
    {
        bool targetMute;
        lock (_sync)
        {
            if (_disposed || _endpointVolume == null) return false;
            if (_endpointVolume.GetMute(out bool currentMute) == 0)
            {
                IsMuted = currentMute;
            }
            targetMute = !IsMuted;
        }

        return SetMute(targetMute);
    }

    public float GetPeakLevel()
    {
        lock (_sync)
        {
            if (_disposed || !IsConnected || IsMuted || _meterInfo == null) return 0f;

            try
            {
                if (_meterInfo.GetPeakValue(out float peak) == 0)
                {
                    return Math.Clamp(peak, 0f, 1f);
                }
            }
            catch { }

            return 0f;
        }
    }

    public List<MicDeviceInfo> GetCaptureDevices()
    {
        List<MicDeviceInfo> devices = new();

        lock (_sync)
        {
            if (_disposed || _enumerator == null) return devices;

            try
            {
                if (_enumerator.EnumAudioEndpoints(eCapture, DEVICE_STATE_ACTIVE, out IMMDeviceCollection? col) != 0 || col == null)
                {
                    return devices;
                }

                try
                {
                    if (col.GetCount(out uint count) != 0) return devices;

                    for (uint i = 0; i < count; i++)
                    {
                        if (col.Item(i, out IMMDevice? dev) != 0 || dev == null) continue;
                        try
                        {
                            if (dev.GetId(out string id) != 0 || string.IsNullOrEmpty(id)) continue;
                            string name = ReadFriendlyName(dev);
                            bool isFifine = name.Contains("fifine", StringComparison.OrdinalIgnoreCase);
                            bool hasHwMute = CheckHardwareMuteSupport(dev);
                            devices.Add(new MicDeviceInfo(id, name, isFifine, hasHwMute));
                        }
                        finally
                        {
                            ReleaseCom(dev);
                        }
                    }
                }
                finally
                {
                    ReleaseCom(col);
                }
            }
            catch { }
        }

        devices.Sort((a, b) =>
        {
            int fifineCmp = b.IsFifine.CompareTo(a.IsFifine);
            return fifineCmp != 0 ? fifineCmp : string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
        });

        return devices;
    }

    private void AttachInternal()
    {
        DetachInternal();

        if (_enumerator == null) return;

        IMMDevice? target = ResolveTargetDevice();
        if (target == null) return;

        try
        {
            if (target.GetId(out string id) != 0 || string.IsNullOrEmpty(id))
            {
                ReleaseCom(target);
                return;
            }

            string name = ReadFriendlyName(target);

            if (target.Activate(ref IID_IAudioEndpointVolume, CLSCTX_ALL, IntPtr.Zero, out object? volObj) != 0 ||
                volObj is not IAudioEndpointVolume endpointVolume)
            {
                ReleaseCom(target);
                return;
            }

            _activeDevice = target;
            _endpointVolume = endpointVolume;
            ActiveDeviceId = id;
            ActiveDeviceName = name;

            if (_endpointVolume.GetMute(out bool muted) == 0)
            {
                IsMuted = muted;
            }

            if (_endpointVolume.QueryHardwareSupport(out uint hwMask) == 0)
            {
                HasHardwareMute = (hwMask & ENDPOINT_HARDWARE_SUPPORT_MUTE) != 0;
            }

            _endpointVolume.RegisterControlChangeNotify(_volumeCallback);

            try
            {
                if (target.Activate(ref IID_IAudioMeterInformation, CLSCTX_ALL, IntPtr.Zero, out object? meterObj) == 0 &&
                    meterObj is IAudioMeterInformation meter)
                {
                    _meterInfo = meter;
                }
            }
            catch
            {
                _meterInfo = null;
            }

            IsConnected = true;

            if (!IsMuted && EnableMeterStream)
            {
                StartMeterClientInternal();
            }
        }
        catch
        {
            DetachInternal();
        }
    }

    private void StartMeterClientInternal()
    {
        if (_meterClient != null || _activeDevice == null || !IsConnected || IsMuted || !EnableMeterStream)
        {
            return;
        }

        try
        {
            if (_activeDevice.Activate(ref IID_IAudioClient, CLSCTX_ALL, IntPtr.Zero, out object? clientObj) != 0 ||
                clientObj is not IAudioClient client)
            {
                return;
            }

            IntPtr formatPtr = IntPtr.Zero;
            try
            {
                if (client.GetMixFormat(out formatPtr) != 0 || formatPtr == IntPtr.Zero)
                {
                    ReleaseCom(client);
                    return;
                }

                if (client.Initialize(0, 0, 500_000, 0, formatPtr, IntPtr.Zero) != 0)
                {
                    ReleaseCom(client);
                    return;
                }

                if (client.Start() != 0)
                {
                    ReleaseCom(client);
                    return;
                }

                _meterClient = client;
            }
            finally
            {
                if (formatPtr != IntPtr.Zero)
                {
                    CoTaskMemFree(formatPtr);
                }
            }
        }
        catch
        {
            StopMeterClientInternal();
        }
    }

    private void StopMeterClientInternal()
    {
        if (_meterClient != null)
        {
            try { _meterClient.Stop(); } catch { }
            ReleaseCom(_meterClient);
            _meterClient = null;
        }
    }

    private void DetachInternal()
    {
        StopMeterClientInternal();

        if (_endpointVolume != null)
        {
            try { _endpointVolume.UnregisterControlChangeNotify(_volumeCallback); } catch { }
            ReleaseCom(_endpointVolume);
            _endpointVolume = null;
        }

        if (_meterInfo != null)
        {
            ReleaseCom(_meterInfo);
            _meterInfo = null;
        }

        if (_activeDevice != null)
        {
            ReleaseCom(_activeDevice);
            _activeDevice = null;
        }

        IsConnected = false;
        IsMuted = false;
        HasHardwareMute = false;
        ActiveDeviceId = string.Empty;
        ActiveDeviceName = string.Empty;
    }

    private IMMDevice? ResolveTargetDevice()
    {
        if (_enumerator == null) return null;

        if (!string.Equals(PreferredDeviceId, "AUTO", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                if (_enumerator.GetDevice(PreferredDeviceId, out IMMDevice? specific) == 0 && specific != null)
                {
                    if (specific.GetState(out int state) == 0 && state == DEVICE_STATE_ACTIVE)
                    {
                        return specific;
                    }
                    ReleaseCom(specific);
                }
            }
            catch { }
        }

        IMMDevice? fifineDevice = FindFifineDevice();
        if (fifineDevice != null) return fifineDevice;

        try
        {
            if (_enumerator.GetDefaultAudioEndpoint(eCapture, eCommunications, out IMMDevice? commDev) == 0 && commDev != null)
            {
                return commDev;
            }
        }
        catch { }

        try
        {
            if (_enumerator.GetDefaultAudioEndpoint(eCapture, eConsole, out IMMDevice? consoleDev) == 0 && consoleDev != null)
            {
                return consoleDev;
            }
        }
        catch { }

        return null;
    }

    private IMMDevice? FindFifineDevice()
    {
        if (_enumerator == null) return null;

        try
        {
            if (_enumerator.EnumAudioEndpoints(eCapture, DEVICE_STATE_ACTIVE, out IMMDeviceCollection? col) != 0 || col == null)
            {
                return null;
            }

            try
            {
                if (col.GetCount(out uint count) != 0) return null;

                for (uint i = 0; i < count; i++)
                {
                    if (col.Item(i, out IMMDevice? dev) != 0 || dev == null) continue;
                    string name = ReadFriendlyName(dev);
                    if (name.Contains("fifine", StringComparison.OrdinalIgnoreCase))
                    {
                        return dev;
                    }
                    ReleaseCom(dev);
                }
            }
            finally
            {
                ReleaseCom(col);
            }
        }
        catch { }

        return null;
    }

    private void MuteAllActiveCaptureDevices(bool mute, string excludeDeviceId)
    {
        if (_enumerator == null) return;

        try
        {
            if (_enumerator.EnumAudioEndpoints(eCapture, DEVICE_STATE_ACTIVE, out IMMDeviceCollection? col) != 0 || col == null)
            {
                return;
            }

            try
            {
                if (col.GetCount(out uint count) != 0) return;

                for (uint i = 0; i < count; i++)
                {
                    if (col.Item(i, out IMMDevice? dev) != 0 || dev == null) continue;
                    try
                    {
                        if (dev.GetId(out string id) == 0 &&
                            string.Equals(id, excludeDeviceId, StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        if (dev.Activate(ref IID_IAudioEndpointVolume, CLSCTX_ALL, IntPtr.Zero, out object? volObj) == 0 &&
                            volObj is IAudioEndpointVolume vol)
                        {
                            try
                            {
                                vol.SetMute(mute, IntPtr.Zero);
                            }
                            finally
                            {
                                ReleaseCom(vol);
                            }
                        }
                    }
                    catch { }
                    finally
                    {
                        ReleaseCom(dev);
                    }
                }
            }
            finally
            {
                ReleaseCom(col);
            }
        }
        catch { }
    }

    private static string ReadFriendlyName(IMMDevice device)
    {
        try
        {
            if (device.OpenPropertyStore(STGM_READ, out IPropertyStore? store) == 0 && store != null)
            {
                try
                {
                    PROPERTYKEY key = PKEY_Device_FriendlyName;
                    if (store.GetValue(ref key, out PROPVARIANT pv) == 0)
                    {
                        try
                        {
                            if (pv.vt == 31 && pv.ptr != IntPtr.Zero) // VT_LPWSTR
                            {
                                return Marshal.PtrToStringUni(pv.ptr) ?? "Micrófono";
                            }
                        }
                        finally
                        {
                            PropVariantClear(ref pv);
                        }
                    }
                }
                finally
                {
                    ReleaseCom(store);
                }
            }
        }
        catch { }

        return "Micrófono";
    }

    private static bool CheckHardwareMuteSupport(IMMDevice device)
    {
        try
        {
            if (device.Activate(ref IID_IAudioEndpointVolume, CLSCTX_ALL, IntPtr.Zero, out object? volObj) == 0 &&
                volObj is IAudioEndpointVolume vol)
            {
                try
                {
                    if (vol.QueryHardwareSupport(out uint mask) == 0)
                    {
                        return (mask & ENDPOINT_HARDWARE_SUPPORT_MUTE) != 0;
                    }
                }
                finally
                {
                    ReleaseCom(vol);
                }
            }
        }
        catch { }

        return false;
    }

    private void OnVolumeNotify()
    {
        bool changed = false;

        lock (_sync)
        {
            if (_disposed || _endpointVolume == null) return;

            try
            {
                if (_endpointVolume.GetMute(out bool muted) == 0)
                {
                    IsMuted = muted;
                    if (!IsMuted && EnableMeterStream)
                    {
                        StartMeterClientInternal();
                    }
                    else
                    {
                        StopMeterClientInternal();
                    }
                    changed = true;
                }
            }
            catch { }
        }

        if (changed)
        {
            StateChanged?.Invoke();
        }
    }

    private void OnDevicesChangedNotify()
    {
        if (!_disposed)
        {
            DevicesChanged?.Invoke();
        }
    }

    private static void ReleaseCom(object? obj)
    {
        if (obj != null && Marshal.IsComObject(obj))
        {
            try { Marshal.ReleaseComObject(obj); } catch { }
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;

            DetachInternal();

            if (_enumerator != null)
            {
                if (_notificationRegistered)
                {
                    try { _enumerator.UnregisterEndpointNotificationCallback(_notificationClient); } catch { }
                    _notificationRegistered = false;
                }

                ReleaseCom(_enumerator);
                _enumerator = null;
            }
        }
    }

    private sealed class VolumeCallback : IAudioEndpointVolumeCallback
    {
        private readonly Action _callback;

        public VolumeCallback(Action callback) => _callback = callback;

        public int OnNotify(IntPtr pNotify)
        {
            _callback();
            return 0;
        }
    }

    private sealed class DeviceNotificationClient : IMMNotificationClient
    {
        private readonly Action _onChange;

        public DeviceNotificationClient(Action onChange) => _onChange = onChange;

        public int OnDeviceStateChanged(string pwstrDeviceId, int dwNewState)
        {
            _onChange();
            return 0;
        }

        public int OnDeviceAdded(string pwstrDeviceId)
        {
            _onChange();
            return 0;
        }

        public int OnDeviceRemoved(string pwstrDeviceId)
        {
            _onChange();
            return 0;
        }

        public int OnDefaultDeviceChanged(int flow, int role, string pwstrDefaultDeviceId)
        {
            if (flow == eCapture) _onChange();
            return 0;
        }

        public int OnPropertyValueChanged(string pwstrDeviceId, PROPERTYKEY key) => 0;
    }

    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    private class MMDeviceEnumeratorCom { }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig]
        int EnumAudioEndpoints(int dataFlow, int dwStateMask, out IMMDeviceCollection? ppDevices);

        [PreserveSig]
        int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice? ppEndpoint);

        [PreserveSig]
        int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string pwstrId, out IMMDevice? ppDevice);

        [PreserveSig]
        int RegisterEndpointNotificationCallback(IMMNotificationClient pClient);

        [PreserveSig]
        int UnregisterEndpointNotificationCallback(IMMNotificationClient pClient);
    }

    [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceCollection
    {
        [PreserveSig]
        int GetCount(out uint pcDevices);

        [PreserveSig]
        int Item(uint nDevice, out IMMDevice? ppDevice);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig]
        int Activate(ref Guid iid, int dwClsCtx, IntPtr pActivationParams, [MarshalAs(UnmanagedType.IUnknown)] out object? ppInterface);

        [PreserveSig]
        int OpenPropertyStore(int stgmAccess, out IPropertyStore? ppProperties);

        [PreserveSig]
        int GetId([MarshalAs(UnmanagedType.LPWStr)] out string ppstrId);

        [PreserveSig]
        int GetState(out int pdwState);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROPERTYKEY
    {
        public Guid fmtid;
        public uint pid;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct PROPVARIANT
    {
        [FieldOffset(0)] public ushort vt;
        [FieldOffset(8)] public IntPtr ptr;
    }

    [ComImport, Guid("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        [PreserveSig]
        int GetCount(out uint cProps);

        [PreserveSig]
        int GetAt(uint iProp, out PROPERTYKEY pkey);

        [PreserveSig]
        int GetValue(ref PROPERTYKEY key, out PROPVARIANT pv);
    }

    [ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioEndpointVolume
    {
        [PreserveSig]
        int RegisterControlChangeNotify(IAudioEndpointVolumeCallback pNotify);

        [PreserveSig]
        int UnregisterControlChangeNotify(IAudioEndpointVolumeCallback pNotify);

        [PreserveSig]
        int GetChannelCount(out uint pnChannelCount);

        [PreserveSig]
        int SetMasterVolumeLevel(float fLevelDB, IntPtr pguidEventContext);

        [PreserveSig]
        int SetMasterVolumeLevelScalar(float fLevel, IntPtr pguidEventContext);

        [PreserveSig]
        int GetMasterVolumeLevel(out float pfLevelDB);

        [PreserveSig]
        int GetMasterVolumeLevelScalar(out float pfLevel);

        [PreserveSig]
        int SetChannelVolumeLevel(uint nChannel, float fLevelDB, IntPtr pguidEventContext);

        [PreserveSig]
        int SetChannelVolumeLevelScalar(uint nChannel, float fLevel, IntPtr pguidEventContext);

        [PreserveSig]
        int GetChannelVolumeLevel(uint nChannel, out float pfLevelDB);

        [PreserveSig]
        int GetChannelVolumeLevelScalar(uint nChannel, out float pfLevel);

        [PreserveSig]
        int SetMute([MarshalAs(UnmanagedType.Bool)] bool bMute, IntPtr pguidEventContext);

        [PreserveSig]
        int GetMute([MarshalAs(UnmanagedType.Bool)] out bool pbMute);

        [PreserveSig]
        int GetVolumeStepInfo(out uint pnStep, out uint pnStepCount);

        [PreserveSig]
        int VolumeStepUp(IntPtr pguidEventContext);

        [PreserveSig]
        int VolumeStepDown(IntPtr pguidEventContext);

        [PreserveSig]
        int QueryHardwareSupport(out uint pdwHardwareSupportMask);

        [PreserveSig]
        int GetVolumeRange(out float pflMindB, out float pflMaxdB, out float pflIncrementdB);
    }

    [ComImport, Guid("657804FA-D6AD-4496-8A60-352752AF4F89"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioEndpointVolumeCallback
    {
        [PreserveSig]
        int OnNotify(IntPtr pNotify);
    }

    [ComImport, Guid("C02216F6-8C67-4B5B-9D00-D008E73E0064"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioMeterInformation
    {
        [PreserveSig]
        int GetPeakValue(out float pfPeak);

        [PreserveSig]
        int GetMeteringChannelCount(out uint pnChannelCount);

        [PreserveSig]
        int GetChannelsPeakValues(uint u32ChannelCount, [Out, MarshalAs(UnmanagedType.LPArray)] float[] afPeakValues);

        [PreserveSig]
        int QueryHardwareSupport(out uint pdwHardwareSupportMask);
    }

    [ComImport, Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioClient
    {
        [PreserveSig]
        int Initialize(int shareMode, uint streamFlags, long hnsBufferDuration, long hnsPeriodicity, IntPtr pFormat, IntPtr audioSessionGuid);

        [PreserveSig]
        int GetBufferSize(out uint pNumBufferFrames);

        [PreserveSig]
        int GetStreamLatency(out long phnsLatency);

        [PreserveSig]
        int GetCurrentPadding(out uint pNumPaddingFrames);

        [PreserveSig]
        int IsFormatSupported(int shareMode, IntPtr pFormat, out IntPtr ppClosestMatch);

        [PreserveSig]
        int GetMixFormat(out IntPtr ppDeviceFormat);

        [PreserveSig]
        int GetDevicePeriod(out long phnsDefaultDevicePeriod, out long phnsMinimumDevicePeriod);

        [PreserveSig]
        int Start();

        [PreserveSig]
        int Stop();

        [PreserveSig]
        int Reset();
    }

    [ComImport, Guid("7991EEC9-7E89-4D85-8390-6C703CEC60C0"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMNotificationClient
    {
        [PreserveSig]
        int OnDeviceStateChanged([MarshalAs(UnmanagedType.LPWStr)] string pwstrDeviceId, int dwNewState);

        [PreserveSig]
        int OnDeviceAdded([MarshalAs(UnmanagedType.LPWStr)] string pwstrDeviceId);

        [PreserveSig]
        int OnDeviceRemoved([MarshalAs(UnmanagedType.LPWStr)] string pwstrDeviceId);

        [PreserveSig]
        int OnDefaultDeviceChanged(int flow, int role, [MarshalAs(UnmanagedType.LPWStr)] string pwstrDefaultDeviceId);

        [PreserveSig]
        int OnPropertyValueChanged([MarshalAs(UnmanagedType.LPWStr)] string pwstrDeviceId, PROPERTYKEY key);
    }
}
