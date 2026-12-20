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

        await Assert.That(ReadArgs(fs, MuxJson)).IsEqualTo(@"--output|D:\Out\Tron Legacy.3d.tab.mkv|--title|Tron: Legacy (3D)");
        await Assert.That(ReadArgs(fs, @"P:\Proj\MKV3D\_CUSTOM_MUX_3D_OPTIONS.json")).IsEqualTo(@"--output|D:\Out\Tron Legacy.3d.tab.custom.mkv|--title|Tron: Legacy (3D)");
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
        fs.AddFile(@"M:\Movie.fre.srt");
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
    public async Task PatchForNvenc_RewritesEncodeCmdTagsAndMuxTrackName()
    {
        FakeFileSystem fs = new();
        fs.AddFile(@"P:\Proj\MKV3D\__ENCODE_3D.cmd", """
            @echo off
            set path=C:\tools\plugins64bit;%path%
            @echo on
            "C:\tools\x265_x64.exe" --crf 18 --output "MKV3D_3D.265" "__ENCODE_3D_MOVIE.avs"
            @echo off
            if exist "__MUX_3D.cmd" cmd /c "__MUX_3D.cmd"
            """);
        fs.AddFile(@"P:\Proj\MKV3D\__TAGS_3D.xml", """
            <Tags>
              <Tag>
                <Simple>
                  <Name>ENCODER</Name>
                  <String>x265_x64.exe</String>
                </Simple>
                <Simple>
                  <Name>ENCODER_SETTINGS</Name>
                  <String>--crf 18 --preset slow</String>
                </Simple>
              </Tag>
            </Tags>
            """);
        fs.AddFile(@"P:\Proj\MKV3D\__MUX_3D_OPTIONS.json", """["--output","out.mkv","--track-name","0:3D Half-T&B (x265)","--stereo-mode","0:3","--language","0:eng","--default-duration","0:24000/1001p","MKV3D_3D.265"]""");
        OrchestratorPipeline pipeline = CreatePipeline(fs);

        pipeline.PatchForNvenc(@"P:\Proj\MKV3D", qp: 19, StereoStyle.HalfTab);

        string cmd = fs.ReadAllText(@"P:\Proj\MKV3D\__ENCODE_3D.cmd");
        await Assert.That(cmd).Contains(@"""C:\tools\ffmpeg.exe"" -y -i ""__ENCODE_3D_MOVIE.avs"" -vf ""setparams=range=tv:colorspace=bt709:color_primaries=bt709:color_trc=bt709,format=p010le"" -c:v hevc_nvenc");
        await Assert.That(cmd).Contains("-level 5.1 -tier high");
        await Assert.That(cmd).Contains("-rc vbr -cq 19 -b:v 0 -multipass fullres -spatial-aq 1 -aq-strength 4 -temporal-aq 1 -rc-lookahead 32 -bf 4 -b_ref_mode middle -qmin 0 -qmax 21");
        await Assert.That(cmd).Contains("-qp_cb_offset -2 -qp_cr_offset -2");
        await Assert.That(cmd).Contains("-color_range tv -colorspace bt709 -color_primaries bt709 -color_trc bt709");
        await Assert.That(cmd).Contains(@"-f hevc ""MKV3D_3D.265""");
        await Assert.That(cmd).DoesNotContain("x265_x64.exe");

        string tags = fs.ReadAllText(@"P:\Proj\MKV3D\__TAGS_3D.xml");
        await Assert.That(tags).Contains("ffmpeg (hevc_nvenc)");
        await Assert.That(tags).Contains("-c:v hevc_nvenc");
        await Assert.That(tags).DoesNotContain("x265_x64.exe");
        await Assert.That(tags).DoesNotContain("--crf 18");

        string mux = fs.ReadAllText(@"P:\Proj\MKV3D\__MUX_3D_OPTIONS.json");
        await Assert.That(mux).Contains("0:3D Half-T&B (HEVC 10-bit NVENC CQ 19)");
    }

    [Test]
    [Arguments(0, true)]
    [Arguments(-1, false)]
    public async Task ProbeNvencAsync_ReturnsTrueOnlyOnZeroExit(int exitCode, bool expected)
    {
        FakeFileSystem fs = new();
        FakeProcessRunner runner = new FakeProcessRunner().EnqueueResult(exitCode: exitCode);
        OrchestratorPipeline pipeline = CreatePipeline(fs, runner);

        bool actual = await pipeline.ProbeNvencAsync();

        await Assert.That(actual).IsEqualTo(expected);
        await Assert.That(runner.Calls[0].Executable).IsEqualTo(@"C:\tools\ffmpeg.exe");
        await Assert.That(runner.Calls[0].Arguments).Contains("-c:v hevc_nvenc");
    }

    [Test]
    public async Task PatchForQsv_RewritesEncodeCmdTagsAndMuxTrackName()
    {
        FakeFileSystem fs = new();
        fs.AddFile(@"P:\Proj\MKV3D\__ENCODE_3D.cmd", """
            @echo off
            set path=C:\tools\plugins64bit;%path%
            @echo on
            "C:\tools\x265_x64.exe" --crf 18 --output "MKV3D_3D.265" "__ENCODE_3D_MOVIE.avs"
            @echo off
            if exist "__MUX_3D.cmd" cmd /c "__MUX_3D.cmd"
            """);
        fs.AddFile(@"P:\Proj\MKV3D\__TAGS_3D.xml", """
            <Tags>
              <Tag>
                <Simple>
                  <Name>ENCODER</Name>
                  <String>x265_x64.exe</String>
                </Simple>
                <Simple>
                  <Name>ENCODER_SETTINGS</Name>
                  <String>--crf 18 --preset slow</String>
                </Simple>
              </Tag>
            </Tags>
            """);
        fs.AddFile(@"P:\Proj\MKV3D\__MUX_3D_OPTIONS.json", """["--output","out.mkv","--track-name","0:3D Half-T&B (x265)","--stereo-mode","0:3","--language","0:eng","--default-duration","0:24000/1001p","MKV3D_3D.265"]""");
        OrchestratorPipeline pipeline = CreatePipeline(fs);

        pipeline.PatchForQsv(@"P:\Proj\MKV3D", qp: 32, useVpp: false, StereoStyle.HalfTab);

        string cmd = fs.ReadAllText(@"P:\Proj\MKV3D\__ENCODE_3D.cmd");
        await Assert.That(cmd).Contains(@"""C:\tools\ffmpeg.exe"" -y -i ""__ENCODE_3D_MOVIE.avs"" -vf ""setparams=range=tv:colorspace=bt709:color_primaries=bt709:color_trc=bt709,format=p010le"" -c:v hevc_qsv");
        await Assert.That(cmd).Contains("-low_power 0 -preset veryslow -q:v 32");
        await Assert.That(cmd).Contains("-i_qfactor 1 -i_qoffset -2 -b_qfactor 1 -b_qoffset 1");
        await Assert.That(cmd).Contains("-color_range tv -colorspace bt709 -color_primaries bt709 -color_trc bt709");
        await Assert.That(cmd).Contains(@"-f hevc ""MKV3D_3D.265""");
        await Assert.That(cmd).DoesNotContain("x265_x64.exe");

        string tags = fs.ReadAllText(@"P:\Proj\MKV3D\__TAGS_3D.xml");
        await Assert.That(tags).Contains("ffmpeg (hevc_qsv)");
        await Assert.That(tags).Contains("-c:v hevc_qsv");
        await Assert.That(tags).DoesNotContain("x265_x64.exe");
        await Assert.That(tags).DoesNotContain("--crf 18");

        string mux = fs.ReadAllText(@"P:\Proj\MKV3D\__MUX_3D_OPTIONS.json");
        await Assert.That(mux).Contains("0:3D Half-T&B (HEVC 10-bit QSV CQP 32)");
    }

    [Test]
    [Arguments(0, true)]
    [Arguments(-1, false)]
    public async Task ProbeQsvAsync_ReturnsTrueOnlyOnZeroExit(int exitCode, bool expected)
    {
        FakeFileSystem fs = new();
        FakeProcessRunner runner = new FakeProcessRunner().EnqueueResult(exitCode: exitCode);
        OrchestratorPipeline pipeline = CreatePipeline(fs, runner);

        bool actual = await pipeline.ProbeQsvAsync();

        await Assert.That(actual).IsEqualTo(expected);
        await Assert.That(runner.Calls[0].Executable).IsEqualTo(@"C:\tools\ffmpeg.exe");
        await Assert.That(runner.Calls[0].Arguments).Contains("-c:v hevc_qsv");
    }

    [Test]
    [Arguments(0, true)]
    [Arguments(-9, false)]
    public async Task ProbeQsvVppAsync_ReturnsTrueOnlyOnZeroExit(int exitCode, bool expected)
    {
        FakeFileSystem fs = new();
        FakeProcessRunner runner = new FakeProcessRunner().EnqueueResult(exitCode: exitCode);
        OrchestratorPipeline pipeline = CreatePipeline(fs, runner);

        bool actual = await pipeline.ProbeQsvVppAsync();

        await Assert.That(actual).IsEqualTo(expected);
        await Assert.That(runner.Calls[0].Arguments).Contains("vpp_qsv=format=p010le");
    }

    [Test]
    public async Task PatchForQsv_WithVppEnabled_UsesDxva2AndVppQsv()
    {
        FakeFileSystem fs = new();
        fs.AddFile(@"P:\Proj\MKV3D\__ENCODE_3D.cmd", """
            @echo off
            @echo on
            "C:\tools\x265_x64.exe" --output "MKV3D_3D.265" "__ENCODE_3D_MOVIE.avs"
            @echo off
            """);
        OrchestratorPipeline pipeline = CreatePipeline(fs);

        pipeline.PatchForQsv(@"P:\Proj\MKV3D", qp: 31, useVpp: true, StereoStyle.HalfTab);

        string cmd = fs.ReadAllText(@"P:\Proj\MKV3D\__ENCODE_3D.cmd");
        await Assert.That(cmd).Contains("-init_hw_device qsv=hw -filter_hw_device hw");
        await Assert.That(cmd).Contains("vpp_qsv=format=p010le:out_color_matrix=bt709:out_color_primaries=bt709:out_color_transfer=bt709:out_range=tv");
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
        fs.AddFile(@"P:\Proj\MKV3D\__MUX_3D_OPTIONS.json", """["--output","C:\\Out\\Movie.3d.mvhevc.mkv","--track-name","0:3D Full-T&B (x265)","--stereo-mode","0:3","MKV3D_3D.265","--language","0:eng","audio.ec3","--chapters","chapters.txt"]""");
        OrchestratorPipeline pipeline = CreatePipeline(fs);

        pipeline.PatchForMvHevc(@"P:\Proj\MKV3D", crf: 18, StereoStyle.MvHevc);
        pipeline.PatchMuxForMvHevc(@"P:\Proj\MKV3D", crf: 18);

        string mvCfg = fs.ReadAllText(@"P:\Proj\MKV3D\mv_config.cfg");
        await Assert.That(mvCfg).Contains("--num-views 2").And.Contains("--format 2").And.Contains("--input -");

        string encodeCmd = fs.ReadAllText(@"P:\Proj\MKV3D\__ENCODE_3D.cmd");
        await Assert.That(encodeCmd).Contains("avs2yuv64.exe\" \"__ENCODE_3D_MOVIE.avs\" -o -");
        await Assert.That(encodeCmd).Contains("x265_mv_x64.exe\" --y4m --multiview-config \"mv_config.cfg\"");
        await Assert.That(encodeCmd).Contains("--no-weightp").And.Contains("--min-keyint 1").And.Contains("--crf 18");
        await Assert.That(encodeCmd).Contains("--csv \"x265_mv.csv\"").And.Contains("--output \"MKV3D_3D.265\"");

        string tags = fs.ReadAllText(@"P:\Proj\MKV3D\__TAGS_3D.xml");
        await Assert.That(tags).Contains("x265_mv_x64.exe (multiview)").And.Contains("--no-weightp").And.Contains("--min-keyint 1");

        string extras = fs.ReadAllText(@"P:\Proj\MKV3D\_MV_EXTRAS_OPTIONS.json");
        await Assert.That(extras).Contains("MKV3D_3D_extras.mkv").And.Contains("audio.ec3").And.Contains("chapters.txt");
        await Assert.That(extras).DoesNotContain("MKV3D_3D.265").And.DoesNotContain("--stereo-mode");

        string muxCmd = fs.ReadAllText(@"P:\Proj\MKV3D\__MUX_3D.cmd");
        await Assert.That(muxCmd).Contains("mp4box.exe").And.Contains("MKV3D_3D.265:fps=24000/1001:").And.Contains("MKV3D_3D_mv.mp4");
        await Assert.That(muxCmd).Contains("mkvmerge.exe\" \"@_MV_EXTRAS_OPTIONS.json\"");
        await Assert.That(muxCmd).Contains("-map_metadata 1").And.Contains("-map_chapters 1");
        await Assert.That(muxCmd).Contains("-bsf:v:0 hevc_mp4toannexb").And.Contains("stereo_mode=block_lr");
        await Assert.That(muxCmd).Contains(@"C:\Out\Movie.3d.mvhevc.mkv");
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
        await Assert.That(muxCmd).Contains("\"CUSTOM_3D.265:fps=24:colr=nclx,bt709,bt709,bt709,off\"");
        await Assert.That(muxCmd).Contains("-map_metadata 1").And.Contains("-map_chapters 1");
        await Assert.That(muxCmd).Contains("\"@_CUSTOM_MV_EXTRAS_OPTIONS.json\"");
    }
}
