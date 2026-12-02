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
                "Nvenc": { "Cq": 20, "Flags": "-c:v hevc_nvenc -cq {quality}" },
                "Qsv": { "Icq": 17, "SoftwareFilter": "-vf sw", "VppFilter": "-vf vpp", "Flags": "{filter} -global_quality {quality}" }
              },
              "Settings": { "x264crf": 18 }
            }
            """);

        EncodeProfile profile = new(new() { ProfilePath = @"C:\app\profile.json" }, fs);

        await Assert.That(profile.DefaultStereoStyle).IsEqualTo(StereoStyle.FullSbs);
        await Assert.That(profile.FullResX264Level).IsEqualTo("force 5.1");
        await Assert.That(profile.Hevc.Nvenc.Cq).IsEqualTo(20);
        await Assert.That(profile.Hevc.Nvenc.ExtraQualityCq).IsEqualTo(19);
        await Assert.That(profile.Hevc.Qsv.Icq).IsEqualTo(17);
        await Assert.That(profile.Hevc.Qsv.ExtraQualityIcq).IsEqualTo(16);
        await Assert.That(profile.Hevc.Qsv.VppFilter).IsEqualTo("-vf vpp");
    }

    [Test]
    public async Task EncodeProfile_AppSettingsDefaultStereoStyle_OverridesProfileDefault()
    {
        FakeFileSystem fs = new();
        fs.AddFile(@"C:\app\profile.json", """{ "DefaultStereoStyle": "HalfTab", "Settings": {} }""");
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
        await Assert.That(new NvencProfile(Cq: baseValue).ExtraQualityCq).IsEqualTo(expected);
        await Assert.That(new QsvProfile(Icq: baseValue).ExtraQualityIcq).IsEqualTo(expected);
    }
}
