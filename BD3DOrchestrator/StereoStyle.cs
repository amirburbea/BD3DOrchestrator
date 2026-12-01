using System;

namespace BD3DOrchestrator;

public enum StereoStyle
{
    HalfTab,
    FullTab,
    HalfSbs,
    FullSbs
}

public static class StereoStyleExtensions
{
    public static bool IsFull(this StereoStyle style) => style is StereoStyle.FullTab or StereoStyle.FullSbs;

    public static bool IsSbs(this StereoStyle style) => style is StereoStyle.HalfSbs or StereoStyle.FullSbs;

    /// <summary>BD3D2MK3D <c>half</c> setting: 1 for Half, 0 for Full.</summary>
    public static int Bd3dHalfValue(this StereoStyle style) => style.IsFull() ? 0 : 1;

    /// <summary>BD3D2MK3D <c>stereomode</c> setting: 0 for TAB, 1 for SBS.</summary>
    public static int Bd3dStereoModeValue(this StereoStyle style) => style.IsSbs() ? 1 : 0;

    /// <summary>Filename token substituted for <c>{style}</c>: <c>tab</c> or <c>sbs</c>.</summary>
    public static string FileTag(this StereoStyle style) => style.IsSbs() ? "sbs" : "tab";

    /// <summary>Video track name prefix used in MKV mux options.</summary>
    public static string TrackPrefix(this StereoStyle style) => style switch
    {
        StereoStyle.HalfTab => "3D Half-T&B",
        StereoStyle.FullTab => "3D Full-T&B",
        StereoStyle.HalfSbs => "3D Half-SBS",
        StereoStyle.FullSbs => "3D Full-SBS",
        _ => throw new ArgumentOutOfRangeException(nameof(style), style, null)
    };
}
