using System;
using System.Text.Json;
using System.Threading.Tasks;
using BD3DOrchestrator.Tests.Fakes;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace BD3DOrchestrator.Tests;

public sealed class OrchestratorPipelineTests
{
    private const string ProjectDir = @"P:\Proj\MKV3D";
    private const string MuxJson = @"P:\Proj\MKV3D\__MUX_3D_OPTIONS.json";

    private static OrchestratorPipeline CreatePipeline(FakeFileSystem fs, FakeProcessRunner? runner = null, FakeEncodeProfile? profile = null) =>
        new(
            new() { FfmpegExecutable = @"C:\tools\ffmpeg.exe" },
            profile ?? new FakeEncodeProfile { OutputNameTemplate = "{title}.3d.tab.mkv", MkvTitleTemplate = "{title} (3D)" },
            new FakeMessageLogger(),
            fs,
            runner ?? new FakeProcessRunner()
        );

    /// <summary>The mux arguments joined with '|', so a whole argument list can be compared in order.</summary>
    private static string ReadArgs(FakeFileSystem fs, string path) =>
        string.Join("|", JsonSerializer.Deserialize<string[]>(fs.ReadAllText(path))!);

    private static int CountOccurrences(string text, string value)
    {
        int count = 0;
        for (int i = text.IndexOf(value, StringComparison.Ordinal); i >= 0; i = text.IndexOf(value, i + value.Length, StringComparison.Ordinal))
        {
            count++;
        }
        return count;
    }

    // ---- ApplyOutputNaming ----

    [Test]
    public async Task ApplyOutputNaming_UpdatesStandardAndCustomMuxJson()
    {
        FakeFileSystem fs = new();
        fs.AddFile(MuxJson, """["--output","D:\\Out\\Orig.mkv","--title","Orig"]""");
        fs.AddFile(@"P:\Proj\MKV3D\_CUSTOM_MUX_3D_OPTIONS.json", """["--output","D:\\Out\\Orig.mkv","--title","Orig"]""");
        OrchestratorPipeline pipeline = CreatePipeline(fs);

        pipeline.ApplyOutputNaming(ProjectDir, "Tron: Legacy", StereoStyle.HalfTab);

        await Assert.That(ReadArgs(fs, MuxJson)).IsEqualTo(@"--output|D:\Out\output\Tron Legacy.3d.tab.mkv|--title|Tron: Legacy (3D)");
        await Assert.That(ReadArgs(fs, @"P:\Proj\MKV3D\_CUSTOM_MUX_3D_OPTIONS.json")).IsEqualTo(@"--output|D:\Out\output\Tron Legacy.3d.tab.custom.mkv|--title|Tron: Legacy (3D)");
        await Assert.That(fs.DirectoryExists(@"D:\Out\output")).IsTrue();
    }

    [Test]
    public async Task ApplyOutputNaming_RelativeOutput_PlacesFileInOutputSubfolderAndIsIdempotent()
    {
        FakeFileSystem fs = new();
        fs.AddFile(MuxJson, """["--output","Orig.mkv","--title","Orig"]""");
        OrchestratorPipeline pipeline = CreatePipeline(fs);

        pipeline.ApplyOutputNaming(ProjectDir, "Finding Nemo (2003)", StereoStyle.MvHevc);
        await Assert.That(ReadArgs(fs, MuxJson)).IsEqualTo(@"--output|output\Finding Nemo (2003).3d.tab.mkv|--title|Finding Nemo (2003) (3D)");
        await Assert.That(fs.DirectoryExists(@"P:\Proj\MKV3D\output")).IsTrue();

        pipeline.ApplyOutputNaming(ProjectDir, "Finding Nemo (2003)", StereoStyle.MvHevc);
        await Assert.That(ReadArgs(fs, MuxJson)).IsEqualTo(@"--output|output\Finding Nemo (2003).3d.tab.mkv|--title|Finding Nemo (2003) (3D)");
    }

    // ---- FindDemuxedDtsFile ----

    [Test]
    public async Task FindDemuxedDtsFile_PrefersFileReferencedByMuxJson()
    {
        FakeFileSystem fs = new();
        fs.AddFile(MuxJson, """["--output","x.mkv","track2.dts"]""");
        fs.AddFile(@"P:\Proj\MKV3D\track2.dts", length: 100);
        fs.AddFile(@"P:\Proj\MKV3D\bigger.dtshd", length: 50_000);
        OrchestratorPipeline pipeline = CreatePipeline(fs);

        string? found = pipeline.FindDemuxedDtsFile(ProjectDir);

        await Assert.That(found).IsEqualTo(@"P:\Proj\MKV3D\track2.dts");
    }

    [Test]
    public async Task FindDemuxedDtsFile_FallsBackToLargestDtsFileInFolder()
    {
        FakeFileSystem fs = new();
        fs.AddFile(@"P:\Proj\MKV3D\small.dts", length: 100);
        fs.AddFile(@"P:\Proj\MKV3D\main.dtshd", length: 50_000);
        OrchestratorPipeline pipeline = CreatePipeline(fs);

        string? found = pipeline.FindDemuxedDtsFile(ProjectDir);

        await Assert.That(found).IsEqualTo(@"P:\Proj\MKV3D\main.dtshd");
    }

    // ---- InjectAvsTweak ----

    [Test]
    public async Task InjectAvsTweak_CreatesBackupAndIsIdempotent()
    {
        const string original = "LoadPlugin(\"x.dll\")\r\nReturn(last)\r\n";
        FakeFileSystem fs = new();
        fs.AddFile(@"P:\Proj\MKV3D\__ENCODE_3D_MOVIE.avs", original);
        OrchestratorPipeline pipeline = CreatePipeline(fs);

        bool first = pipeline.InjectAvsTweak(ProjectDir);
        bool second = pipeline.InjectAvsTweak(ProjectDir);

        await Assert.That(first).IsTrue();
        await Assert.That(second).IsTrue();
        await Assert.That(fs.ReadAllText(@"P:\Proj\MKV3D\__ENCODE_3D_MOVIE.avs.bak")).IsEqualTo(original);
        string avs = fs.ReadAllText(@"P:\Proj\MKV3D\__ENCODE_3D_MOVIE.avs");
        await Assert.That(avs).IsEqualTo("LoadPlugin(\"x.dll\")\r\nTweak(sat=1.1, cont=1.05)\r\nReturn(last)\r\n");
        await Assert.That(CountOccurrences(avs, "Tweak(")).IsEqualTo(1);
    }

    [Test]
    public async Task InjectAvsTweak_MissingAvs_ReturnsFalse()
    {
        FakeFileSystem fs = new();
        fs.AddDirectory(ProjectDir);
        OrchestratorPipeline pipeline = CreatePipeline(fs);

        await Assert.That(pipeline.InjectAvsTweak(ProjectDir)).IsFalse();
    }

    // ---- NeutralizePostProcessCmd ----

    [Test]
    public async Task NeutralizePostProcessCmd_RewritesExistingScriptsOnly()
    {
        FakeFileSystem fs = new();
        fs.AddFile(@"P:\Proj\MKV3D\__POSTPROCESS_3D.cmd", "start \"\" .\r\npause\r\n");
        fs.AddFile(@"P:\Proj\MKV3D\_POSTPROCESS_2D.cmd", "pause\r\n");
        OrchestratorPipeline pipeline = CreatePipeline(fs);

        pipeline.NeutralizePostProcessCmd(ProjectDir);

        const string neutralized = "@echo off\r\nREM Neutralized Explorer popup and pause\r\nexit /B 0\r\n";
        await Assert.That(fs.ReadAllText(@"P:\Proj\MKV3D\__POSTPROCESS_3D.cmd")).IsEqualTo(neutralized);
        await Assert.That(fs.ReadAllText(@"P:\Proj\MKV3D\_POSTPROCESS_2D.cmd")).IsEqualTo(neutralized);
        await Assert.That(fs.FileExists(@"P:\Proj\MKV3D\_CUSTOM_POSTPROCESS_3D.cmd")).IsFalse();
    }

    [Test]
    [Arguments(StereoStyle.FullTab)]
    [Arguments(StereoStyle.FullSbs)]
    public async Task NeutralizePostProcessCmd_FullRes_AddsMkvpropeditFor3dOnly(StereoStyle style)
    {
        FakeFileSystem fs = new();
        fs.AddFile(@"C:\tools\mkvpropedit.exe");
        fs.AddFile(@"P:\Proj\MKV3D\__POSTPROCESS_3D.cmd", "start \"\" .\r\npause\r\n");
        fs.AddFile(@"P:\Proj\MKV3D\_CUSTOM_POSTPROCESS_3D.cmd", "pause\r\n");
        fs.AddFile(@"P:\Proj\MKV3D\_POSTPROCESS_2D.cmd", "pause\r\n");
        fs.AddFile(MuxJson, """["--output","D:\\Out\\Movie.3d.mkv","--title","Movie"]""");
        fs.AddFile(@"P:\Proj\MKV3D\_CUSTOM_MUX_3D_OPTIONS.json", """["--output","D:\\Out\\Movie.3d.custom.mkv"]""");
        OrchestratorPipeline pipeline = new(
            new() { ToolsetDirectory = @"C:\tools", FfmpegExecutable = @"C:\tools\ffmpeg.exe" },
            new FakeEncodeProfile(),
            new FakeMessageLogger(),
            fs,
            new FakeProcessRunner());

        pipeline.NeutralizePostProcessCmd(ProjectDir, style);

        string post3d = fs.ReadAllText(@"P:\Proj\MKV3D\__POSTPROCESS_3D.cmd");
        await Assert.That(post3d).Contains("""
            "C:\tools\mkvpropedit.exe" "D:\Out\Movie.3d.mkv" --edit track:v1 --delete display-width --delete display-height
            """);
        await Assert.That(post3d).DoesNotContain("\npause");
        await Assert.That(post3d).DoesNotContain("start \"\"");

        string custom3d = fs.ReadAllText(@"P:\Proj\MKV3D\_CUSTOM_POSTPROCESS_3D.cmd");
        await Assert.That(custom3d).Contains("""
            "C:\tools\mkvpropedit.exe" "D:\Out\Movie.3d.custom.mkv" --edit track:v1 --delete display-width --delete display-height
            """);

        const string neutralized = "@echo off\r\nREM Neutralized Explorer popup and pause\r\nexit /B 0\r\n";
        await Assert.That(fs.ReadAllText(@"P:\Proj\MKV3D\_POSTPROCESS_2D.cmd")).IsEqualTo(neutralized);
    }

    [Test]
    [Arguments(StereoStyle.HalfTab)]
    [Arguments(StereoStyle.HalfSbs)]
    public async Task NeutralizePostProcessCmd_HalfRes_DoesNotAddMkvpropedit(StereoStyle style)
    {
        FakeFileSystem fs = new();
        fs.AddFile(@"C:\tools\mkvpropedit.exe");
        fs.AddFile(@"P:\Proj\MKV3D\__POSTPROCESS_3D.cmd", "start \"\" .\r\npause\r\n");
        fs.AddFile(MuxJson, """["--output","D:\\Out\\Movie.3d.mkv"]""");
        OrchestratorPipeline pipeline = CreatePipeline(fs);

        pipeline.NeutralizePostProcessCmd(ProjectDir, style);

        const string neutralized = "@echo off\r\nREM Neutralized Explorer popup and pause\r\nexit /B 0\r\n";
        await Assert.That(fs.ReadAllText(@"P:\Proj\MKV3D\__POSTPROCESS_3D.cmd")).IsEqualTo(neutralized);
    }

    // ---- UpdateMuxJson ----

    [Test]
    public async Task UpdateMuxJson_StripsDtsWithItsSwitches_InjectsEac3AndForcedSpanishSubtitle()
    {
        FakeFileSystem fs = new();
        fs.AddFile(MuxJson, """
            [
              "--output", "D:\\Out\\Movie.mkv",
              "--language", "0:eng", "--default-track", "0:yes", "track2.dtshd"
            ]
            """);
        fs.AddFile(@"P:\Proj\MKV3D\converted.ec3");
        fs.AddFile(@"M:\Movie.spa.forced.srt", "1\n00:00:01,000 --> 00:00:02,000\nHola");
        OrchestratorPipeline pipeline = CreatePipeline(fs);

        bool updated = pipeline.UpdateMuxJson(ProjectDir, @"P:\Proj\MKV3D\converted.ec3", [@"M:\Movie.spa.forced.srt"]);

        await Assert.That(updated).IsTrue();
        await Assert.That(ReadArgs(fs, MuxJson)).IsEqualTo(string.Join("|",
            "--output", @"D:\Out\Movie.mkv",
            "--track-name", "0:English (E-AC-3 5.1 640k)", "--language", "0:eng", "--default-track", "0:yes", "converted.ec3",
            "--language", "0:spa", "--forced-track", "0:yes", "--default-track", "0:yes", "--track-name", "0:SPA (Forced)", "Movie.spa.forced.srt"));
        await Assert.That(fs.FileExists(@"P:\Proj\MKV3D\Movie.spa.forced.srt")).IsTrue();
    }

    [Test]
    public async Task UpdateMuxJson_NoAudioTrack_RecoversOrphanedDemuxedAudio()
    {
        FakeFileSystem fs = new();
        fs.AddFile(MuxJson, """["--output","x.mkv","video.h264"]""");
        fs.AddFile(@"P:\Proj\MKV3D\video.h264");
        fs.AddFile(@"P:\Proj\MKV3D\audio.ac3");
        OrchestratorPipeline pipeline = CreatePipeline(fs);

        pipeline.UpdateMuxJson(ProjectDir, null, []);

        await Assert.That(ReadArgs(fs, MuxJson)).IsEqualTo(
            "--output|x.mkv|video.h264|--track-name|0:English (AC3)|--language|0:eng|--default-track|0:yes|audio.ac3");
    }

    [Test]
    public async Task UpdateMuxJson_ExistingAudio_CompanionAudioIsNotDefault_AndFrenchSubtitleTagged()
    {
        FakeFileSystem fs = new();
        fs.AddFile(MuxJson, """["--output","x.mkv","track1.ac3"]""");
        fs.AddFile(@"M:\Movie.Commentary.ec3");
        fs.AddFile(@"M:\Movie.fre.srt", "1\n00:00:01,000 --> 00:00:02,000\nBonjour\n");
        OrchestratorPipeline pipeline = CreatePipeline(fs);

        pipeline.UpdateMuxJson(ProjectDir, null, [@"M:\Movie.Commentary.ec3", @"M:\Movie.fre.srt", @"M:\Missing.eng.srt"]);

        await Assert.That(ReadArgs(fs, MuxJson)).IsEqualTo(string.Join("|",
            "--output", "x.mkv", "track1.ac3",
            "--track-name", "0:English (EC3)", "--language", "0:eng", "--default-track", "0:no", "Movie.Commentary.ec3",
            "--language", "0:fre", "Movie.fre.srt"));
    }

    // ---- ConvertAudioToEac3Async ----

    [Test]
    [Arguments("dts,DTS-HD MA,8", "-af pan=5.1|FL=FL|FR=FR|FC=1.1*FC|LFE=LFE|BL=0.707*SL+0.707*BL|BR=0.707*SR+0.707*BR -c:a eac3 -b:a 640k")]
    [Arguments("dts,DTS-ES,7", "-af pan=5.1|FL=FL|FR=FR|FC=1.1*FC|LFE=LFE|BL=0.707*SL+0.707*BC|BR=0.707*SR+0.707*BC -c:a eac3 -b:a 640k")]
    [Arguments("dts,DTS,6", "-c:a eac3 -b:a 640k -ac 6")]
    public async Task ConvertAudioToEac3Async_ChoosesDownmixByChannelCount(string probeOutput, string expectedAudioArgs)
    {
        FakeFileSystem fs = new();
        fs.AddFile(@"C:\tools\ffprobe.exe");
        FakeProcessRunner runner = new FakeProcessRunner()
            .EnqueueResult(exitCode: 0, stdout: probeOutput)
            .EnqueueHandler(_ =>
            {
                fs.AddFile(@"P:\Proj\MKV3D\out.ec3");
                return (0, "", "");
            });
        OrchestratorPipeline pipeline = CreatePipeline(fs, runner);

        string? result = await pipeline.ConvertAudioToEac3Async(@"P:\Proj\MKV3D\main.dtshd", @"P:\Proj\MKV3D\out.ec3");

        await Assert.That(result).IsEqualTo(@"P:\Proj\MKV3D\out.ec3");
        await Assert.That(runner.Calls.Count).IsEqualTo(2);
        await Assert.That(runner.Calls[0].Executable).IsEqualTo(@"C:\tools\ffprobe.exe");
        await Assert.That(runner.Calls[1].Executable).IsEqualTo(@"C:\tools\ffmpeg.exe");
        await Assert.That(runner.Calls[1].Arguments).IsEqualTo(
            $"-y -i \"P:\\Proj\\MKV3D\\main.dtshd\" -map 0:a:0 {expectedAudioArgs} \"P:\\Proj\\MKV3D\\out.ec3\"");
    }

    [Test]
    public async Task ConvertAudioToEac3Async_ProbeFails_UsesFfprobeOnPathAndDefaults51()
    {
        FakeFileSystem fs = new();
        FakeProcessRunner runner = new FakeProcessRunner()
            .EnqueueResult(exitCode: 1)
            .EnqueueHandler(_ =>
            {
                fs.AddFile(@"P:\Proj\MKV3D\out.ec3");
                return (0, "", "");
            });
        OrchestratorPipeline pipeline = CreatePipeline(fs, runner);

        string? result = await pipeline.ConvertAudioToEac3Async(@"P:\Proj\MKV3D\main.dts", @"P:\Proj\MKV3D\out.ec3");

        await Assert.That(result).IsEqualTo(@"P:\Proj\MKV3D\out.ec3");
        await Assert.That(runner.Calls[0].Executable).IsEqualTo("ffprobe.exe");
        await Assert.That(runner.Calls[1].Arguments).Contains("-c:a eac3 -b:a 640k -ac 6");
    }

    [Test]
    public async Task ConvertAudioToEac3Async_FfmpegFails_ReturnsNull()
    {
        FakeFileSystem fs = new();
        FakeProcessRunner runner = new FakeProcessRunner()
            .EnqueueResult(exitCode: 0, stdout: "dts,DTS,6")
            .EnqueueResult(exitCode: 1, stderr: "Invalid data found");
        OrchestratorPipeline pipeline = CreatePipeline(fs, runner);

        string? result = await pipeline.ConvertAudioToEac3Async(@"P:\Proj\MKV3D\main.dts", @"P:\Proj\MKV3D\out.ec3");

        await Assert.That(result).IsNull();
    }

    [Test]
    public async Task ExtractTracksAsync_MissingDonor_ReturnsNullWithoutRunningMkvmerge()
    {
        FakeFileSystem fs = new();
        FakeProcessRunner runner = new();
        OrchestratorPipeline pipeline = CreatePipeline(fs, runner);

        string? result = await pipeline.ExtractTracksAsync(@"M:\Old\Missing.mkv", @"P:\Proj\MKV3D\stolen_tracks.mks", includeAudio: true, includeSubtitles: true);

        await Assert.That(result).IsNull();
        await Assert.That(runner.Calls.Count).IsEqualTo(0);
    }

    [Test]
    public async Task ExtractTracksAsync_BothAudioAndSubtitles_RunsSingleMkvmergeCommand()
    {
        FakeFileSystem fs = new();
        fs.AddFile(@"M:\Old\Movie.mkv");
        FakeProcessRunner runner = new FakeProcessRunner()
            .EnqueueHandler(_ =>
            {
                fs.AddFile(@"P:\Proj\MKV3D\stolen_tracks.mks");
                return (0, "", "");
            });
        OrchestratorPipeline pipeline = CreatePipeline(fs, runner);

        string? result = await pipeline.ExtractTracksAsync(@"M:\Old\Movie.mkv", @"P:\Proj\MKV3D\stolen_tracks.mks", includeAudio: true, includeSubtitles: true);

        await Assert.That(result).IsEqualTo(@"P:\Proj\MKV3D\stolen_tracks.mks");
        await Assert.That(runner.Calls.Count).IsEqualTo(1);
        await Assert.That(runner.Calls[0].Executable).IsEqualTo("mkvmerge.exe");
        await Assert.That(runner.Calls[0].Arguments).DoesNotContain("--no-audio");
        await Assert.That(runner.Calls[0].Arguments).DoesNotContain("--no-subtitles");
        await Assert.That(runner.Calls[0].Arguments).Contains(@"--no-video --no-chapters --no-attachments --no-global-tags --no-track-tags -o ""P:\Proj\MKV3D\stolen_tracks.mks"" ""M:\Old\Movie.mkv""");
    }

    [Test]
    public async Task ExtractTracksAsync_AudioOnly_ExcludesSubtitles()
    {
        FakeFileSystem fs = new();
        fs.AddFile(@"M:\Old\Movie.mkv");
        FakeProcessRunner runner = new FakeProcessRunner()
            .EnqueueHandler(_ =>
            {
                fs.AddFile(@"P:\Proj\MKV3D\stolen_tracks.mks");
                return (0, "", "");
            });
        OrchestratorPipeline pipeline = CreatePipeline(fs, runner);

        string? result = await pipeline.ExtractTracksAsync(@"M:\Old\Movie.mkv", @"P:\Proj\MKV3D\stolen_tracks.mks", includeAudio: true, includeSubtitles: false);

        await Assert.That(result).IsEqualTo(@"P:\Proj\MKV3D\stolen_tracks.mks");
        await Assert.That(runner.Calls[0].Arguments).Contains("--no-subtitles");
        await Assert.That(runner.Calls[0].Arguments).DoesNotContain("--no-audio");
    }

    [Test]
    public async Task ExtractTracksAsync_WithTrackIds_PassesSubtitleTracksFilter()
    {
        FakeFileSystem fs = new();
        fs.AddFile(@"M:\Movies\Source.mkv");
        FakeProcessRunner runner = new FakeProcessRunner()
            .EnqueueHandler(_ =>
            {
                fs.AddFile(@"P:\Proj\MKV3D\embedded_srt.mks");
                return (0, "", "");
            });
        OrchestratorPipeline pipeline = CreatePipeline(fs, runner);

        string? result = await pipeline.ExtractTracksAsync(@"M:\Movies\Source.mkv", @"P:\Proj\MKV3D\embedded_srt.mks", includeAudio: false, includeSubtitles: true, [3, 5]);

        await Assert.That(result).IsEqualTo(@"P:\Proj\MKV3D\embedded_srt.mks");
        await Assert.That(runner.Calls[0].Arguments).Contains("--no-audio");
        await Assert.That(runner.Calls[0].Arguments).Contains("--subtitle-tracks 3,5");
    }

    [Test]
    public async Task ExtractTracksAsync_LogsProgressMilestonesFromStdout()
    {
        FakeFileSystem fs = new();
        fs.AddFile(@"M:\Old\Movie.mkv");
        FakeMessageLogger logger = new();
        FakeProcessRunner runner = new FakeProcessRunner()
            .EnqueueHandler(_ =>
            {
                fs.AddFile(@"P:\Proj\MKV3D\stolen_tracks.mks");
                return (0, "Progress: 0%\nProgress: 5%\nProgress: 10%\nProgress: 15%\nProgress: 50%\nProgress: 100%\n", "");
            });
        OrchestratorPipeline pipeline = new(
            new() { FfmpegExecutable = @"C:\tools\ffmpeg.exe" },
            new FakeEncodeProfile { OutputNameTemplate = "{title}.3d.tab.mkv", MkvTitleTemplate = "{title} (3D)" },
            logger,
            fs,
            runner);

        await pipeline.ExtractTracksAsync(@"M:\Old\Movie.mkv", @"P:\Proj\MKV3D\stolen_tracks.mks", includeAudio: true, includeSubtitles: true);

        await Assert.That(logger.Messages).Contains("[Steal] Progress: 10%");
        await Assert.That(logger.Messages).Contains("[Steal] Progress: 50%");
        await Assert.That(logger.Messages).Contains("[Steal] Progress: 100%");
        await Assert.That(logger.Messages).DoesNotContain("[Steal] Progress: 5%");
        await Assert.That(logger.Messages).DoesNotContain("[Steal] Progress: 15%");
    }

    [Test]
    public async Task UpdateMuxJson_WithStolenTracksMks_AppendsFileWithoutLanguageOverride()
    {
        FakeFileSystem fs = new();
        fs.AddFile(@"P:\Proj\MKV3D\__MUX_3D_OPTIONS.json", """["--output", "out.mkv", "video.264"]""");
        fs.AddFile(@"P:\Proj\MKV3D\stolen_tracks.mks");
        OrchestratorPipeline pipeline = CreatePipeline(fs, new FakeProcessRunner());

        bool updated = pipeline.UpdateMuxJson(@"P:\Proj\MKV3D", customEac3File: null, companionFiles: [], extraMksFiles: [@"P:\Proj\MKV3D\stolen_tracks.mks"], stolenHasAudio: true);

        await Assert.That(updated).IsTrue();
        string json = fs.ReadAllText(@"P:\Proj\MKV3D\__MUX_3D_OPTIONS.json");
        await Assert.That(json).Contains("stolen_tracks.mks");
        await Assert.That(json).DoesNotContain("--language");
    }

    [Test]
    public async Task PatchForMvHevc_WritesConfigRewritesCmdTagsAndMux()
    {
        FakeFileSystem fs = new();
        fs.AddFile(@"C:\BD3D\toolset\avs2yuv64.exe", "");
        fs.AddFile(@"C:\BD3D\toolset\x265_mv_x64.exe", "");
        fs.AddFile(@"C:\BD3D\toolset\gpac\mp4box.exe", "");
        fs.AddFile(@"C:\BD3D\toolset\mkvmerge.exe", "");
        fs.AddFile(@"P:\Proj\MKV3D\__ENCODE_3D.cmd", """
            @echo off
            @echo on
            "C:\tools\x265_x64.exe" --output "MKV3D_3D.265" "__ENCODE_3D_MOVIE.avs"
            @echo off
            """);
        fs.AddFile(@"P:\Proj\MKV3D\__TAGS_3D.xml", """
            <Tags>
              <Tag>
                <Simple><Name>ENCODER</Name><String>x265_x64.exe</String></Simple>
                <Simple><Name>ENCODER_SETTINGS</Name><String>--crf 18</String></Simple>
              </Tag>
            </Tags>
            """);
        fs.AddFile(@"P:\Proj\MKV3D\__MUX_3D_OPTIONS.json", """["--output","C:\\Out\\Movie.3d.mvhevc.mkv","--track-name","0:3D Full-T&B (x265)","--stereo-mode","0:3","MKV3D_3D.265","--language","0:eng","MKV3D.track_3_eng.sup","--language","0:eng","audio.ec3","--chapters","chapters.txt"]""");
        OrchestratorPipeline pipeline = CreatePipeline(fs);

        pipeline.PatchForMvHevc(@"P:\Proj\MKV3D", crf: 18, StereoStyle.MvHevc);
        pipeline.PatchMuxForMvHevc(@"P:\Proj\MKV3D", crf: 18);

        string mvCfg = fs.ReadAllText(@"P:\Proj\MKV3D\mv_config.cfg");
        await Assert.That(mvCfg).Contains("--num-views 2").And.Contains("--format 2").And.Contains("--input -");

        string encodeCmd = fs.ReadAllText(@"P:\Proj\MKV3D\__ENCODE_3D.cmd");
        await Assert.That(encodeCmd).Contains("avs2yuv64.exe\" \"__ENCODE_3D_MOVIE.avs\" -o -");
        await Assert.That(encodeCmd).Contains("x265_mv_x64.exe\" --y4m --multiview-config \"mv_config.cfg\"");
        await Assert.That(encodeCmd).Contains("--no-weightp").And.Contains("--min-keyint 1").And.Contains("--psy-rdoq 6.0").And.Contains("--crf 18");
        await Assert.That(encodeCmd).Contains("--csv \"x265_mv.csv\"").And.Contains("--output \"MKV3D_3D.265\"");

        string tags = fs.ReadAllText(@"P:\Proj\MKV3D\__TAGS_3D.xml");
        await Assert.That(tags).Contains("x265_mv_x64.exe (multiview)").And.Contains("--no-weightp").And.Contains("--min-keyint 1").And.Contains("--psy-rdoq 6.0");

        string muxCmd = fs.ReadAllText(@"P:\Proj\MKV3D\__MUX_3D.cmd");
        await Assert.That(muxCmd).Contains("if not exist \"C:\\Out\" mkdir \"C:\\Out\"");
        await Assert.That(muxCmd).Contains("mp4box.exe");
        await Assert.That(muxCmd).Contains("-add \"MKV3D_3D.265:fps=24000/1001:colr=nclx,bt709,bt709,bt709,off\" -new \"MKV3D_3D_mv.mp4\"");
        await Assert.That(muxCmd).Contains("mkvmerge.exe");
        await Assert.That(muxCmd).Contains("\"@_MV_EXTRAS_OPTIONS.json\"");
        await Assert.That(muxCmd).Contains("-map 0:v:0 -map 1 -map_metadata 1 -map_chapters 1 -c copy -bsf:v:0 hevc_mp4toannexb -max_interleave_delta 0 -metadata:s:v:0 stereo_mode=block_lr");
        await Assert.That(muxCmd).Contains("\"C:\\Out\\Movie.3d.mvhevc.mkv\"");
        await Assert.That(muxCmd).Contains("del /f /q \"MKV3D_3D_mv.mp4\" \"MKV3D_3D_extras.mkv\" 2>nul");

        string extrasJson = fs.ReadAllText(@"P:\Proj\MKV3D\_MV_EXTRAS_OPTIONS.json");
        await Assert.That(extrasJson).Contains("MKV3D_3D_extras.mkv").And.Contains("audio.ec3").And.Contains("MKV3D.track_3_eng.sup").And.Contains("chapters.txt");
        await Assert.That(extrasJson).DoesNotContain("MKV3D_3D.265");
    }

    [Test]
    public async Task PatchMuxForMvHevc_UsesCustomVideoFileAndDetectedFrameRate()
    {
        FakeFileSystem fs = new();
        fs.AddFile(@"C:\BD3D\toolset\gpac\mp4box.exe", "");
        fs.AddFile(@"C:\BD3D\toolset\mkvmerge.exe", "");
        fs.AddFile(@"P:\Proj\MKV3D\_CUSTOM_MUX_3D_OPTIONS.json", """["--output","C:\\Out\\Movie.3d.mvhevc.mkv","--default-duration","0:24p","--stereo-mode","0:3","CUSTOM_3D.265","--language","0:eng","audio.ec3"]""");
        OrchestratorPipeline pipeline = CreatePipeline(fs);

        pipeline.PatchMuxForMvHevc(@"P:\Proj\MKV3D", crf: 18);

        string muxCmd = fs.ReadAllText(@"P:\Proj\MKV3D\_CUSTOM_MUX_3D.cmd");
        await Assert.That(muxCmd).Contains("if not exist \"C:\\Out\" mkdir \"C:\\Out\"");
        await Assert.That(muxCmd).Contains("\"CUSTOM_3D.265:fps=24:colr=nclx,bt709,bt709,bt709,off\"");
        await Assert.That(muxCmd).Contains("-max_interleave_delta 0");
        await Assert.That(muxCmd).Contains("-map_metadata 1").And.Contains("-map_chapters 1");
        await Assert.That(muxCmd).Contains("\"@_CUSTOM_MV_EXTRAS_OPTIONS.json\"");
    }

    [Test]
    public async Task PatchForMvHevc_WithRemoteHost_WritesRemoteScriptAndPatchesCmdAndTags()
    {
        FakeFileSystem fs = new();
        fs.AddFile(@"C:\BD3D\toolset\avs2yuv64.exe", "");
        fs.AddFile(@"P:\Proj\MKV3D\__ENCODE_3D.cmd", """
            @echo off
            @echo on
            "C:\tools\x265_x64.exe" --output "MKV3D_3D.265" "__ENCODE_3D_MOVIE.avs"
            @echo off
            """);
        fs.AddFile(@"P:\Proj\MKV3D\__TAGS_3D.xml", """
            <Tags>
              <Tag>
                <Simple><Name>ENCODER</Name><String>x265_x64.exe</String></Simple>
                <Simple><Name>ENCODER_SETTINGS</Name><String>--crf 18</String></Simple>
              </Tag>
            </Tags>
            """);
        fs.AddFile(MuxJson, """["--output","Movie.3d.mvhevc.mkv","--track-name","0:3D","MKV3D_3D.265"]""");
        OrchestratorPipeline pipeline = new(
            new() { ToolsetDirectory = @"C:\BD3D\toolset", FfmpegExecutable = @"C:\tools\ffmpeg.exe", RemoteEncoderHost = "192.168.64.1", RemoteEncoderPort = 5055 },
            new FakeEncodeProfile { OutputNameTemplate = "{title}.3d.tab.mkv", MkvTitleTemplate = "{title} (3D)" },
            new FakeMessageLogger(),
            fs,
            new FakeProcessRunner());

        pipeline.PatchForMvHevc(ProjectDir, crf: 18, StereoStyle.MvHevc);

        string encodeCmd = fs.ReadAllText(@"P:\Proj\MKV3D\__ENCODE_3D.cmd");
        await Assert.That(encodeCmd).Contains("remote_mvhevc.ps1");
        await Assert.That(encodeCmd).DoesNotContain("x265_mv_x64.exe");

        string remoteScript = fs.ReadAllText(@"P:\Proj\MKV3D\remote_mvhevc.ps1");
        await Assert.That(remoteScript).Contains("192.168.64.1");
        await Assert.That(remoteScript).Contains("$remotePort = 5055");
        await Assert.That(remoteScript).Contains("avs2yuv64.exe");
        await Assert.That(remoteScript).Contains("MKV3D_3D.265");
        await Assert.That(remoteScript).Contains("x265_mv.csv");
        await Assert.That(remoteScript).Contains("aborting so truncated output is never muxed");
        await Assert.That(remoteScript).Contains("Frame count mismatch");
        await Assert.That(remoteScript).Contains("ack_token");

        string tags = fs.ReadAllText(@"P:\Proj\MKV3D\__TAGS_3D.xml");
        await Assert.That(tags).Contains("x265_mv remote (192.168.64.1:5055)");
    }

    [Test]
    public async Task PatchForRemoteX264_WritesRemoteScriptAndStripsOutputQpfileFramesFps()
    {
        FakeFileSystem fs = new();
        fs.AddFile(@"C:\BD3D\toolset\avs2yuv64.exe", "");
        fs.AddFile(@"P:\Proj\MKV3D\chapters_3D.qpfile", "0 I\n1000 I\n");
        fs.AddFile(@"P:\Proj\MKV3D\__ENCODE_3D.cmd", """
            @echo off
            @echo on
            "C:\tools\x264_x64.exe" --output-depth 8 ^
              --crf 18 --preset slow --no-fast-pskip ^
              --qpfile chapters_3D.qpfile --frames 12345 --fps 24000/1001 ^
              --output "MKV3D_3D.264" "__ENCODE_3D_MOVIE.avs"
            @echo off
            """);
        fs.AddFile(@"P:\Proj\MKV3D\__TAGS_3D.xml", """
            <Tags>
              <Tag>
                <Simple><Name>ENCODER</Name><String>x264_x64.exe</String></Simple>
              </Tag>
            </Tags>
            """);
        OrchestratorPipeline pipeline = new(
            new() { ToolsetDirectory = @"C:\BD3D\toolset", FfmpegExecutable = @"C:\tools\ffmpeg.exe", RemoteEncoderHost = "192.168.64.1", RemoteEncoderPort = 5055 },
            new FakeEncodeProfile { OutputNameTemplate = "{title}.3d.tab.mkv", MkvTitleTemplate = "{title} (3D)" },
            new FakeMessageLogger(),
            fs,
            new FakeProcessRunner());

        pipeline.PatchForRemoteX264(ProjectDir);

        string encodeCmd = fs.ReadAllText(@"P:\Proj\MKV3D\__ENCODE_3D.cmd");
        await Assert.That(encodeCmd).Contains("remote_x264.ps1");
        await Assert.That(encodeCmd).DoesNotContain("x264_x64.exe");

        string remoteScript = fs.ReadAllText(@"P:\Proj\MKV3D\remote_x264.ps1");
        await Assert.That(remoteScript).Contains("192.168.64.1");
        await Assert.That(remoteScript).Contains("\"codec\":\"x264\"");
        await Assert.That(remoteScript).Contains("--no-fast-pskip");
        await Assert.That(remoteScript).Contains("0 I\\n1000 I");
        await Assert.That(remoteScript).Contains("MKV3D_3D.264");
        await Assert.That(remoteScript).DoesNotContain("--frames 12345");
        await Assert.That(remoteScript).DoesNotContain("--fps 24000/1001");

        string tags = fs.ReadAllText(@"P:\Proj\MKV3D\__TAGS_3D.xml");
        await Assert.That(tags).Contains("x264 remote (192.168.64.1:5055)");
    }

    [Test]
    public async Task UpgradeHalfResResizer_ReplacesVerticalReduceBy2WithSpline36Resize()
    {
        FakeFileSystem fs = new();
        fs.AddFile(@"P:\Proj\MKV3D\__ENCODE_3D_MOVIE.avs", "StackVertical(VerticalReduceBy2(Left), VerticalReduceBy2(Right))\r\nAssumeFPS(\"ntsc_film\")\r\n");
        fs.AddFile(@"P:\Proj\MKV3D\__TAGS_3D.xml", "<Tags>\r\n  <Tag>\r\n    <Simple><Name>ENCODER</Name><String>x264</String></Simple>\r\n  </Tag>\r\n</Tags>\r\n");
        OrchestratorPipeline pipeline = CreatePipeline(fs);

        bool changed = pipeline.UpgradeHalfResResizer(ProjectDir);
        bool changedAgain = pipeline.UpgradeHalfResResizer(ProjectDir);

        await Assert.That(changed).IsTrue();
        await Assert.That(changedAgain).IsFalse();
        string avs = fs.ReadAllText(@"P:\Proj\MKV3D\__ENCODE_3D_MOVIE.avs");
        await Assert.That(avs).Contains("StackVertical(Spline36Resize(Left, 1920, 540), Spline36Resize(Right, 1920, 540))");
        await Assert.That(avs).DoesNotContain("VerticalReduceBy2");
        string tags = fs.ReadAllText(@"P:\Proj\MKV3D\__TAGS_3D.xml");
        await Assert.That(tags).Contains("<Name>AVS_RESIZER</Name>");
        await Assert.That(tags).Contains("<String>Spline36Resize(1920, 540)</String>");
    }

    [Test]
    public async Task UpgradeHalfResResizer_ReplacesHorizontalReduceBy2WithSpline36Resize()
    {
        FakeFileSystem fs = new();
        fs.AddFile(@"P:\Proj\MKV3D\__ENCODE_3D_MOVIE.avs", "StackHorizontal(HorizontalReduceBy2(Left), HorizontalReduceBy2(Right))\r\nAssumeFPS(\"ntsc_film\")\r\n");
        fs.AddFile(@"P:\Proj\MKV3D\__TAGS_3D.xml", "<Tags>\r\n  <Tag>\r\n    <Simple><Name>ENCODER</Name><String>x264</String></Simple>\r\n  </Tag>\r\n</Tags>\r\n");
        OrchestratorPipeline pipeline = CreatePipeline(fs);

        bool changed = pipeline.UpgradeHalfResResizer(ProjectDir);
        bool changedAgain = pipeline.UpgradeHalfResResizer(ProjectDir);

        await Assert.That(changed).IsTrue();
        await Assert.That(changedAgain).IsFalse();
        string avs = fs.ReadAllText(@"P:\Proj\MKV3D\__ENCODE_3D_MOVIE.avs");
        await Assert.That(avs).Contains("StackHorizontal(Spline36Resize(Left, 960, 1080), Spline36Resize(Right, 960, 1080))");
        await Assert.That(avs).DoesNotContain("HorizontalReduceBy2");
        string tags = fs.ReadAllText(@"P:\Proj\MKV3D\__TAGS_3D.xml");
        await Assert.That(tags).Contains("<Name>AVS_RESIZER</Name>");
        await Assert.That(tags).Contains("<String>Spline36Resize(960, 1080)</String>");
    }

    [Test]
    public async Task UpgradeHalfResResizer_LeavesFullTabUntouched()
    {
        FakeFileSystem fs = new();
        const string original = "StackVertical(Left, Right)\r\nAssumeFPS(\"ntsc_film\")\r\n";
        fs.AddFile(@"P:\Proj\MKV3D\__ENCODE_3D_MOVIE.avs", original);
        OrchestratorPipeline pipeline = CreatePipeline(fs);

        bool changed = pipeline.UpgradeHalfResResizer(ProjectDir);

        await Assert.That(changed).IsFalse();
        await Assert.That(fs.ReadAllText(@"P:\Proj\MKV3D\__ENCODE_3D_MOVIE.avs")).IsEqualTo(original);
    }

    [Test]
    public async Task PatchForMvHevc_DecimalCrfAndNewFlags_EmitsAllThreeVerbatim()
    {
        FakeFileSystem fs = new();
        fs.AddFile(@"P:\Proj\MKV3D\__ENCODE_3D.cmd", "@echo on\r\n\"x264.exe\" old\r\n@echo off\r\n");
        fs.AddFile(@"P:\Proj\MKV3D\__TAGS_3D.xml", "<Tags><Tag><Simple><Name>ENCODER</Name><String>old</String></Simple><Simple><Name>ENCODER_SETTINGS</Name><String>old</String></Simple></Tag></Tags>");
        fs.AddFile(@"C:\app\profile.json", """
            {
              "Hevc": {
                "MvHevc": {
                  "Crf": 18.45,
                  "Flags": "--preset medium --crf {quality} --rskip 0 --pbratio 1.15"
                }
              }
            }
            """);
        EncodeProfile profile = new(new() { ProfilePath = @"C:\app\profile.json" }, fs);
        OrchestratorPipeline pipeline = new(
            new() { ToolsetDirectory = @"C:\BD3D\toolset", FfmpegExecutable = @"C:\tools\ffmpeg.exe" },
            profile,
            new FakeMessageLogger(),
            fs,
            new FakeProcessRunner());

        pipeline.PatchForMvHevc(ProjectDir, profile.Hevc.MvHevc.Crf, StereoStyle.MvHevc);

        string cmd = fs.ReadAllText(@"P:\Proj\MKV3D\__ENCODE_3D.cmd");
        await Assert.That(cmd).Contains("--crf 18.45");
        await Assert.That(cmd).Contains("--rskip 0");
        await Assert.That(cmd).Contains("--pbratio 1.15");
    }

    [Test]
    public async Task PatchForMvHevc_EnableRskip_ReplacesRskip0WithRskip1()
    {
        FakeFileSystem fs = new();
        fs.AddFile(@"P:\Proj\MKV3D\__ENCODE_3D.cmd", "@echo on\r\n\"x264.exe\" old\r\n@echo off\r\n");
        fs.AddFile(@"P:\Proj\MKV3D\__TAGS_3D.xml", "<Tags><Tag><Simple><Name>ENCODER</Name><String>old</String></Simple><Simple><Name>ENCODER_SETTINGS</Name><String>old</String></Simple></Tag></Tags>");
        fs.AddFile(@"C:\app\profile.json", """
            {
              "Hevc": {
                "MvHevc": {
                  "Crf": 18.45,
                  "Flags": "--preset medium --crf {quality} --rskip 0 --pbratio 1.15"
                }
              }
            }
            """);
        EncodeProfile profile = new(new() { ProfilePath = @"C:\app\profile.json" }, fs);
        OrchestratorPipeline pipeline = new(
            new() { ToolsetDirectory = @"C:\BD3D\toolset", FfmpegExecutable = @"C:\tools\ffmpeg.exe" },
            profile,
            new FakeMessageLogger(),
            fs,
            new FakeProcessRunner());

        pipeline.PatchForMvHevc(ProjectDir, profile.Hevc.MvHevc.Crf, StereoStyle.MvHevc, enableRskip: true);

        string cmd = fs.ReadAllText(@"P:\Proj\MKV3D\__ENCODE_3D.cmd");
        await Assert.That(cmd).Contains("--rskip 1");
        await Assert.That(cmd).DoesNotContain("--rskip 0");
        await Assert.That(cmd).Contains("--crf 18.45");
        await Assert.That(cmd).Contains("--pbratio 1.15");
    }

    [Test]
    public async Task UpdateMuxJson_DropsZeroByteSubtitleTracksAndKeepsEmbeddedSrtMks()
    {
        FakeFileSystem fs = new();
        string jsonPath = MuxJson;
        string dir = System.IO.Path.GetDirectoryName(jsonPath)!;
        fs.AddFile(jsonPath, """
            [
              "--title", "Puss In Boots (2011)",
              "--output", "out.mkv",
              "--track-name", "0:English 2D (BD SUP)",
              "--language", "0:eng",
              "--default-track", "0:no",
              "--forced-track", "0:no",
              "--sync", "0:0",
              "--compression", "0:none",
              "MKV3D.track_3_eng.sup",
              "--track-name", "0:English 2D (BD SUP)",
              "--language", "0:eng",
              "--default-track", "0:no",
              "--forced-track", "0:no",
              "--sync", "0:0",
              "--compression", "0:none",
              "MKV3D.track_4_eng.sup",
              "MKV3D_3D.265"
            ]
            """);
        fs.AddFile(System.IO.Path.Combine(dir, "MKV3D.track_3_eng.sup"), "");
        fs.AddFile(System.IO.Path.Combine(dir, "MKV3D.track_4_eng.sup"), "");
        fs.AddFile(System.IO.Path.Combine(dir, "embedded_srt.mks"), "non-empty-mks");
        OrchestratorPipeline pipeline = CreatePipeline(fs);

        bool ok = pipeline.UpdateMuxJson(ProjectDir, null, [], [System.IO.Path.Combine(dir, "embedded_srt.mks")]);

        await Assert.That(ok).IsTrue();
        string updated = fs.ReadAllText(jsonPath);
        await Assert.That(updated).DoesNotContain("MKV3D.track_3_eng.sup");
        await Assert.That(updated).DoesNotContain("MKV3D.track_4_eng.sup");
        await Assert.That(updated).DoesNotContain("English 2D (BD SUP)");
        await Assert.That(updated).Contains("MKV3D_3D.265");
        await Assert.That(updated).Contains("embedded_srt.mks");
    }
}
