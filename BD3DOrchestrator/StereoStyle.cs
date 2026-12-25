using System;

namespace BD3DOrchestrator;

public enum StereoStyle
{
    HalfTab,
    FullTab,
    HalfSbs,
    FullSbs,
    MvHevc
}

public static class StereoStyleExtensions
{
    extension(StereoStyle style)
    {
        public bool IsFull => style is StereoStyle.FullTab or StereoStyle.FullSbs or StereoStyle.MvHevc;

        public bool IsMvHevc => style is StereoStyle.MvHevc;

        public bool IsSbs => style is StereoStyle.HalfSbs or StereoStyle.FullSbs;

        /// <summary>BD3D2MK3D <c>half</c> setting: 1 for Half, 0 for Full (and MV-HEVC, which consumes Full-TAB).</summary>
        public int Bd3dHalfValue => style.IsFull ? 0 : 1;

        /// <summary>BD3D2MK3D <c>stereomode</c> setting: 0 for TAB (and MV-HEVC), 1 for SBS.</summary>
        public int Bd3dStereoModeValue => style.IsSbs ? 1 : 0;

        /// <summary>Filename token substituted for <c>{style}</c>: <c>tab</c>, <c>ftab</c>, <c>sbs</c>, <c>fsbs</c>, or <c>mvhevc</c>.</summary>
        public string FileTag => style switch
        {
            StereoStyle.HalfTab => "tab",
            StereoStyle.FullTab => "ftab",
            StereoStyle.HalfSbs => "sbs",
            StereoStyle.FullSbs => "fsbs",
            StereoStyle.MvHevc => "mvhevc",
            _ => throw new ArgumentOutOfRangeException(nameof(style), style, null)
        };

        /// <summary>Video track name prefix used in MKV mux options.</summary>
        public string TrackPrefix => style.IsMvHevc
            ? "3D MV-HEVC"
            : $"3D {(style.IsFull ? "Full" : "Half")}-{(style.IsSbs ? "SBS" : "T&B")}";
    }
}
