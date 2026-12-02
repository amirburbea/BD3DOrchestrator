using System.Collections.Generic;

namespace BD3DOrchestrator.Tests.Fakes;

public sealed class FakeEncodeProfile : IEncodeProfile
{
    public StereoStyle DefaultStereoStyle { get; init; } = StereoStyle.HalfTab;
    public string FullResX264Level { get; init; } = "force 5.0";
    public string Hash { get; init; } = "abc123def456";
    public HevcProfile Hevc { get; init; } = new();
    public string MkvTitleTemplate { get; init; } = "{title}";
    public string OutputNameTemplate { get; init; } = "{title}.3d.tab.mkv";
    public IReadOnlyDictionary<string, string> Settings { get; init; } = new Dictionary<string, string>();
    public string SourcePath { get; init; } = @"C:\app\profile.json";
    public string TclBlock { get; init; } = "";
    public decimal? Crf { get; init; } = 18;
}
