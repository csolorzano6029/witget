using System.Windows.Media;

namespace MicMuteWidget;

public class MicWidgetSettings
{
    public string PreferredDeviceId { get; set; } = "AUTO";
    public string? Design { get; set; }
    public string Theme { get; set; } = "K688Glass";
    public string VoiceEffect { get; set; } = "MultiRipple";
    public bool TransparentBackground { get; set; } = false;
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

internal static class WidgetThemeCatalog
{
    public static string NormalizeDesign(string? designKey, string? fallbackThemeKey = null)
    {
        if (string.IsNullOrWhiteSpace(designKey))
        {
            if (string.Equals(fallbackThemeKey, "AuraWave", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(fallbackThemeKey, "TransparentMinimal", StringComparison.OrdinalIgnoreCase))
            {
                return "AuraMinimal";
            }
            return "ClassicCircle";
        }

        return designKey switch
        {
            "AuraMinimal" => "AuraMinimal",
            "CapsulePill" => "CapsulePill",
            "HexCyber" => "HexCyber",
            "SquircleDeck" => "SquircleDeck",
            "StudioBadge" => "StudioBadge",
            _ => "ClassicCircle"
        };
    }

    public static string NormalizeTheme(string? themeKey) => themeKey switch
    {
        "CyberNeon" => "CyberNeon",
        "StealthCarbon" => "StealthCarbon",
        "FrostLight" => "FrostLight",
        "SunsetGold" => "SunsetGold",
        "AuraWave" => "AuraWave",
        "TransparentMinimal" => "TransparentMinimal",
        "SakuraPink" => "SakuraPink",
        "AmethystViolet" => "AmethystViolet",
        "LavaOrange" => "LavaOrange",
        "ArcticIce" => "ArcticIce",
        "EmeraldMatrix" => "EmeraldMatrix",
        _ => "K688Glass"
    };

    public static WidgetTheme GetTheme(string key) => key switch
    {
        "TransparentMinimal" => new WidgetTheme(
            Bg0: "#02000000", Bg1: "#02000000", Bg2: "#02000000", Bg3: "#02000000",
            BorderTop: "#00FFFFFF", BorderMid: "#00FFFFFF", BorderBottom: "#00FFFFFF",
            ReflectionOpacity: 0.0,
            InnerBorderStroke: "#00FFFFFF",
            RingTrackStroke: "#16FFFFFF",
            DeviceLabelColor: "#B0C8DC",
            SlashBackdropColor: "#01000000",
            StatusShadowOpacity: 0.65,
            ActiveRingCore: "#4CE8FF", ActiveRingGlow: "#18C8FF", ActiveRim: "#00000000", ActiveIcon: "#F4FAFF",
            MutedRingCore: "#D92638", MutedRingGlow: "#A81224", MutedRim: "#00000000", MutedIcon: "#E2E8F0", MutedSlash: "#D92638",
            DiscRingCore: "#8A9AA8", DiscRingGlow: "#6A7A88", DiscRim: "#00000000", DiscIcon: "#A8B8C6"),

        "SakuraPink" => new WidgetTheme(
            Bg0: "#D436182C", Bg1: "#DE261020", Bg2: "#E81B0B17", Bg3: "#F0140812",
            BorderTop: "#AAFFD6EC", BorderMid: "#44FF85C0", BorderBottom: "#66FF4090",
            ReflectionOpacity: 0.85,
            InnerBorderStroke: "#24FFB8DC",
            RingTrackStroke: "#22FFFFFF",
            DeviceLabelColor: "#F2B8D4",
            SlashBackdropColor: "#EC1B0B17",
            StatusShadowOpacity: 0.55,
            ActiveRingCore: "#FF7EB6", ActiveRingGlow: "#FF4B96", ActiveRim: "#55FF4B96", ActiveIcon: "#FFF0F7",
            MutedRingCore: "#C9182B", MutedRingGlow: "#8C0D1B", MutedRim: "#668C0D1B", MutedIcon: "#FFD4DC", MutedSlash: "#C9182B",
            DiscRingCore: "#B08A9C", DiscRingGlow: "#846474", DiscRim: "#44846474", DiscIcon: "#C8A8B8"),

        "AmethystViolet" => new WidgetTheme(
            Bg0: "#D8261642", Bg1: "#E21B0F30", Bg2: "#EC130A23", Bg3: "#F20D071B",
            BorderTop: "#AAE8D0FF", BorderMid: "#44C77DFF", BorderBottom: "#669D4EDD",
            ReflectionOpacity: 0.88,
            InnerBorderStroke: "#28D4A5FF",
            RingTrackStroke: "#22FFFFFF",
            DeviceLabelColor: "#C8B2F0",
            SlashBackdropColor: "#EC130A23",
            StatusShadowOpacity: 0.55,
            ActiveRingCore: "#C77DFF", ActiveRingGlow: "#9D4EDD", ActiveRim: "#559D4EDD", ActiveIcon: "#F6EBFF",
            MutedRingCore: "#D92040", MutedRingGlow: "#9A1028", MutedRim: "#669A1028", MutedIcon: "#FFD6DF", MutedSlash: "#D92040",
            DiscRingCore: "#9A8CB8", DiscRingGlow: "#72648E", DiscRim: "#4472648E", DiscIcon: "#B6A8D2"),

        "LavaOrange" => new WidgetTheme(
            Bg0: "#DC321810", Bg1: "#E424110B", Bg2: "#EE1A0B07", Bg3: "#F4140805",
            BorderTop: "#AAFFD2A6", BorderMid: "#44FF9E3D", BorderBottom: "#66FF5500",
            ReflectionOpacity: 0.80,
            InnerBorderStroke: "#24FFB066",
            RingTrackStroke: "#22FFFFFF",
            DeviceLabelColor: "#E8B490",
            SlashBackdropColor: "#EC1A0B07",
            StatusShadowOpacity: 0.55,
            ActiveRingCore: "#FF9E3D", ActiveRingGlow: "#FF6B1A", ActiveRim: "#58FF6B1A", ActiveIcon: "#FFF1E0",
            MutedRingCore: "#C81628", MutedRingGlow: "#8A0B18", MutedRim: "#668A0B18", MutedIcon: "#FFD2D8", MutedSlash: "#C81628",
            DiscRingCore: "#A88C82", DiscRingGlow: "#7C645C", DiscRim: "#447C645C", DiscIcon: "#C0A8A0"),

        "ArcticIce" => new WidgetTheme(
            Bg0: "#CC142C42", Bg1: "#D80E2032", Bg2: "#E40B1927", Bg3: "#EB081422",
            BorderTop: "#CCE0F7FF", BorderMid: "#5580E5FF", BorderBottom: "#7728C8FF",
            ReflectionOpacity: 0.95,
            InnerBorderStroke: "#2C9CEEFF",
            RingTrackStroke: "#22FFFFFF",
            DeviceLabelColor: "#A4D4EE",
            SlashBackdropColor: "#E80B1927",
            StatusShadowOpacity: 0.50,
            ActiveRingCore: "#7CE8FF", ActiveRingGlow: "#28C8FF", ActiveRim: "#5528C8FF", ActiveIcon: "#ECFBFF",
            MutedRingCore: "#D42238", MutedRingGlow: "#941022", MutedRim: "#66941022", MutedIcon: "#FFD8DE", MutedSlash: "#D42238",
            DiscRingCore: "#8EA6B8", DiscRingGlow: "#687E90", DiscRim: "#44687E90", DiscIcon: "#AAC0D0"),

        "EmeraldMatrix" => new WidgetTheme(
            Bg0: "#DA0F261A", Bg1: "#E40B1C13", Bg2: "#EE08150E", Bg3: "#F406100A",
            BorderTop: "#AA9EFFC8", BorderMid: "#4439FF88", BorderBottom: "#6600C853",
            ReflectionOpacity: 0.78,
            InnerBorderStroke: "#2440FF98",
            RingTrackStroke: "#20FFFFFF",
            DeviceLabelColor: "#8ED8AE",
            SlashBackdropColor: "#EC08150E",
            StatusShadowOpacity: 0.55,
            ActiveRingCore: "#39FF88", ActiveRingGlow: "#00D65B", ActiveRim: "#5500D65B", ActiveIcon: "#E6FFF0",
            MutedRingCore: "#D61F32", MutedRingGlow: "#920E1D", MutedRim: "#66920E1D", MutedIcon: "#FFD6DC", MutedSlash: "#D61F32",
            DiscRingCore: "#829E8E", DiscRingGlow: "#5E786A", DiscRim: "#445E786A", DiscIcon: "#A0BCAE"),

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
            MutedRingCore: "#D92638", MutedRingGlow: "#A81224", MutedRim: "#00000000", MutedIcon: "#CBD5E0", MutedSlash: "#D62436",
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

    public static Color ParseColor(string hex) => (Color)ColorConverter.ConvertFromString(hex);
}
