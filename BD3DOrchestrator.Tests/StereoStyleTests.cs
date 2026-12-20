using System.Globalization;
using System.Threading.Tasks;
using BD3DOrchestrator.Tests.Fakes;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace BD3DOrchestrator.Tests;

public sealed class StereoStyleTests
{
    [Test]
    [Arguments(StereoStyle.HalfTab, "Half-TAB")]
    [Arguments(StereoStyle.FullTab, "Full-TAB")]
    [Arguments(StereoStyle.HalfSbs, "Half-SBS")]
    [Arguments(StereoStyle.FullSbs, "Full-SBS")]
    [Arguments(StereoStyle.MvHevc, "MV-HEVC")]
    public async Task LabelConverter_FormatsEnumNames(StereoStyle style, string expectedLabel)
    {
        StereoStyleLabelConverter converter = new();

        object formatted = converter.Convert(style, typeof(string), null, CultureInfo.InvariantCulture);

        await Assert.That(formatted).IsEqualTo(expectedLabel);
    }

    [Test]
    public async Task EncodeProfile_ParsesDefaultStereoStyleAndHevcSettings()
    {
        FakeFileSystem fs = new();
        fs.AddFile(@"C:\app\profile.json", """
            {
              "OutputNameTemplate": "{title}.3d.{style}.mkv",
              "DefaultStereoStyle": "FullSbs",
              "FullResX264Level": "force 5.1",
              "Hevc": {
                "Nvenc": { "Qp": 21, "Flags": "-c:v hevc_nvenc -init_qpP {quality}" },
                "Qsv": { "Qp": 31, "SoftwareFilter": "-vf sw", "VppFilter": "-vf vpp", "Flags": "{filter} -q:v {quality}" }
              },
              "Settings": { "x264crf": 18 }
            }
            """);

        EncodeProfile profile = new(new() { ProfilePath = @"C:\app\profile.json" }, fs);

        await Assert.That(profile.DefaultStereoStyle).IsEqualTo(StereoStyle.FullSbs);
        await Assert.That(profile.FullResX264Level).IsEqualTo("force 5.1");
        await Assert.That(profile.Hevc.Nvenc.Qp).IsEqualTo(21);
        await Assert.That(profile.Hevc.Nvenc.ExtraQualityQp).IsEqualTo(20);
        await Assert.That(profile.Hevc.Qsv.Qp).IsEqualTo(31);
        await Assert.That(profile.Hevc.Qsv.ExtraQualityQp).IsEqualTo(30);
        await Assert.That(profile.Hevc.Qsv.VppFilter).IsEqualTo("-vf vpp");
    }

    [Test]
    public async Task EncodeProfile_DefaultStereoStyle_DefaultsToMvHevcWhenOmitted()
    {
        FakeFileSystem fs = new();
        fs.AddFile(@"C:\app\profile.json", """{ "Settings": {} }""");
        AppSettings settings = new() { ProfilePath = @"C:\app\profile.json" };

        EncodeProfile profile = new(settings, fs);

        await Assert.That(profile.DefaultStereoStyle).IsEqualTo(StereoStyle.MvHevc);
    }

    [Test]
    public async Task EncodeProfile_AppSettingsDefaultStereoStyle_OverridesProfileDefault()
    {
        FakeFileSystem fs = new();
        fs.AddFile(@"C:\app\profile.json", """{ "DefaultStereoStyle": "MvHevc", "Settings": {} }""");
        AppSettings settings = new()
        {
            ProfilePath = @"C:\app\profile.json",
            DefaultStereoStyle = StereoStyle.FullSbs
        };

        EncodeProfile profile = new(settings, fs);

        await Assert.That(profile.DefaultStereoStyle).IsEqualTo(StereoStyle.FullSbs);
    }

    [Test]
    public async Task EncodeProfile_DefaultStereoStyle_DoesNotChangeHash()
    {
        FakeFileSystem tab = new();
        tab.AddFile(@"C:\app\profile.json", """{ "DefaultStereoStyle": "HalfTab", "Settings": {} }""");
        FakeFileSystem sbs = new();
        sbs.AddFile(@"C:\app\profile.json", """{ "DefaultStereoStyle": "FullSbs", "Settings": {} }""");
        AppSettings settings = new() { ProfilePath = @"C:\app\profile.json" };

        await Assert.That(new EncodeProfile(settings, tab).Hash).IsEqualTo(new EncodeProfile(settings, sbs).Hash);
    }

    [Test]
    [Arguments("""{ "Hevc": { "Nvenc": { "Flags": "-c:v hevc_nvenc -cq 19" } } }""", "Hevc.Nvenc.Flags must contain {quality}")]
    [Arguments("""{ "Hevc": { "Qsv": { "Flags": "-c:v hevc_qsv -global_quality {quality}" } } }""", "Hevc.Qsv.Flags must contain {filter}")]
    [Arguments("""{ "Hevc": { "Qsv": { "Flags": "-c:v hevc_qsv" } } }""", "Hevc.Qsv.Flags must contain {filter} and {quality}")]
    public async Task EncodeProfile_HevcFlagsMissingPlaceholder_Throws(string json, string expectedMessage)
    {
        FakeFileSystem fs = new();
        fs.AddFile(@"C:\app\profile.json", json);
        AppSettings settings = new() { ProfilePath = @"C:\app\profile.json" };

        await Assert.That(() => new EncodeProfile(settings, fs)).Throws<System.IO.InvalidDataException>().WithMessageContaining(expectedMessage);
    }

    [Test]
    [Arguments(19, 18)]
    [Arguments(2, 1)]
    [Arguments(1, 1)]
    public async Task HevcExtraQuality_IsOneStepBelowBase_NeverBelowOne(int baseValue, int expected)
    {
        await Assert.That(new NvencProfile(Qp: baseValue).ExtraQualityQp).IsEqualTo(expected);
        await Assert.That(new QsvProfile(Qp: baseValue).ExtraQualityQp).IsEqualTo(expected);
    }

    [Test]
    public async Task MvHevc_StereoStylePropertiesAndProfileParsing()
    {
        await Assert.That(StereoStyle.MvHevc.IsFull).IsTrue();
        await Assert.That(StereoStyle.MvHevc.IsMvHevc).IsTrue();
        await Assert.That(StereoStyle.MvHevc.IsSbs).IsFalse();
        await Assert.That(StereoStyle.MvHevc.Bd3dHalfValue).IsEqualTo(0);
        await Assert.That(StereoStyle.MvHevc.Bd3dStereoModeValue).IsEqualTo(0);
        await Assert.That(StereoStyle.MvHevc.FileTag).IsEqualTo("mvhevc");
        await Assert.That(StereoStyle.MvHevc.TrackPrefix).IsEqualTo("3D MV-HEVC");

        FakeFileSystem fs = new();
        fs.AddFile(@"C:\app\profile.json", """
            {
              "Hevc": {
                "MvHevc": { "Crf": 18, "Flags": "--preset medium --crf {quality} --no-weightp --min-keyint 1" }
              }
            }
            """);
        EncodeProfile profile = new(new() { ProfilePath = @"C:\app\profile.json" }, fs);
        await Assert.That(profile.Hevc.MvHevc.Crf).IsEqualTo(18);
        await Assert.That(profile.Hevc.MvHevc.ExtraQualityCrf).IsEqualTo(17);
        await Assert.That(profile.Hevc.MvHevc.Flags).Contains("--no-weightp").And.Contains("--min-keyint 1");
    }

    [Test]
    public async Task EncodeProfile_MvHevcMissingPlaceholder_Throws()
    {
        FakeFileSystem fs = new();
        fs.AddFile(@"C:\app\profile.json", """{ "Hevc": { "MvHevc": { "Flags": "--preset medium" } } }""");
        AppSettings settings = new() { ProfilePath = @"C:\app\profile.json" };

        await Assert.That(() => new EncodeProfile(settings, fs))
            .Throws<System.IO.InvalidDataException>()
            .WithMessageContaining("Hevc.MvHevc.Flags must contain {quality}");
    }
}
