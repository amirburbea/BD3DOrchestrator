using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.Intrinsics.X86;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace BD3DOrchestrator;

public partial class OrchestratorPipeline(AppSettings settings, IEncodeProfile profile, IMessageLogger logger, IFileSystem fileSystem, IProcessRunner processRunner)
{
    public const string OutputDirectoryName = "output";

    private static readonly string[] _mux3DOptionsFiles = ["__MUX_3D_OPTIONS.json", "_CUSTOM_MUX_3D_OPTIONS.json"];

    private static readonly string[] _tags3DFiles = ["__TAGS_3D.xml", "_CUSTOM_TAGS_3D.xml"];

    private static readonly string[] _postProcessFiles = ["__POSTPROCESS_3D.cmd", "_CUSTOM_POSTPROCESS_3D.cmd", "_POSTPROCESS_2D.cmd"];

    private static readonly HashSet<string> _trackOptionSwitches =
    [
        with(StringComparer.OrdinalIgnoreCase),
        "--track-name",
        "--language",
        "--default-track",
        "--forced-track",
        "--sync",
        "--compression",
        "--audio-tracks",
        "--cues",
        "--stereo-mode",
        "--aspect-ratio",
        "--default-duration",
    ];

    private static readonly JsonSerializerOptions _writeOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    /// <summary>
    /// Replaces BD3D2MK3D's generated output file name (Title + stereo/resolution/director
    /// suffixes) and MKV segment title in the mux option files with the profile's naming template,
    /// placing the final output inside a subfolder named after the sanitized movie title.
    /// </summary>
    public void ApplyOutputNaming(string projectMkv3dDir, string title, StereoStyle stereoStyle)
    {
        string cleanTitle = PathMethods.SanitizeFileName(title);
        foreach (string name in _mux3DOptionsFiles)
        {
            string jsonPath = Path.Combine(projectMkv3dDir, name);
            if (!fileSystem.FileExists(jsonPath))
            {
                continue;
            }
            try
            {
                JsonDocumentOptions options = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };
                List<string> args = [];
                using (JsonDocument doc = JsonDocument.Parse(fileSystem.ReadAllText(jsonPath), options))
                {
                    args.AddRange(doc.RootElement.EnumerateArray().Select(element => element.GetString() ?? ""));
                }
                bool custom = name.StartsWith("_CUSTOM", StringComparison.OrdinalIgnoreCase);
                for (int i = 0; i < args.Count - 1; i++)
                {
                    switch (args[i])
                    {
                        case "--output":
                            {
                                string fileName = profile.OutputNameTemplate
                                    .Replace("{title}", cleanTitle)
                                    .Replace("{style}", stereoStyle.FileTag);
                                if (custom)
                                {
                                    fileName = $"{Path.ChangeExtension(fileName, null)}.custom{Path.GetExtension(fileName)}";
                                }
                                string existingDir = Path.GetDirectoryName(args[i + 1]) ?? string.Empty;
                                string outputDir = existingDir.Length > 0
                                    ? (string.Equals(Path.GetFileName(existingDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)), "output", StringComparison.OrdinalIgnoreCase)
                                        ? existingDir
                                        : Path.Combine(existingDir, "output"))
                                    : "output";
                                string absoluteOutputDir = Path.IsPathRooted(outputDir)
                                    ? outputDir
                                    : Path.Combine(projectMkv3dDir, outputDir);
                                fileSystem.CreateDirectory(absoluteOutputDir);
                                string newPath = Path.Combine(outputDir, fileName);
                                logger.Log($"[Naming] {args[i + 1]} -> {newPath}");
                                args[i + 1] = newPath;
                            }
                            break;
                        case "--title":
                            args[i + 1] = profile.MkvTitleTemplate.Replace("{title}", title);
                            break;
                    }
                }
                fileSystem.WriteAllText(jsonPath, JsonSerializer.Serialize(args, _writeOptions));
            }
            catch (Exception ex)
            {
                logger.Log($"[Naming] Error renaming output in {name}: {ex.Message}");
            }
        }
    }

    /// <summary>
    /// Converts a locally demuxed DTS file to E-AC3 5.1. The input is the raw elementary stream
    /// from the project folder, so no data is read from the (network-hosted) source MKV.
    /// </summary>
    public async Task<string?> ConvertAudioToEac3Async(string inputMkv, string outputEac3Path, CancellationToken cancellationToken = default)
    {
        logger.Log($"[Audio] Checking audio streams for {Path.GetFileName(inputMkv)}...");
        string probeArgs = $"-v error -select_streams a:0 -show_entries stream=codec_name,profile,channels -of csv=p=0 \"{inputMkv}\"";
        string ffprobeExe = Path.Combine(Path.GetDirectoryName(settings.FfmpegExecutable) ?? "", "ffprobe.exe");
        if (!fileSystem.FileExists(ffprobeExe))
        {
            ffprobeExe = "ffprobe.exe";
        }
        (int probeCode, string probeData, _) = await processRunner.RunAsync(ffprobeExe, probeArgs, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (probeCode != 0 || string.IsNullOrWhiteSpace(probeData))
        {
            logger.Log("[Audio] Warning: Could not ffprobe audio streams, falling back to 5.1 EAC3 direct copy/downmix.");
        }
        string[] parts = probeData.Trim().ToLower().Split(',');
        string codec = parts is [{ } token, ..] ? token.Trim() : "";
        int channels = parts is [_, _, { } count, ..] && int.TryParse(count.Trim(), out int ch) ? ch : 6;
        logger.Log($"[Audio] Detected audio: Codec={codec}, Channels={channels}");
        List<string> audioArgs = [];
        switch (channels)
        {
            case 8:
                logger.Log("[Audio] 7.1 detected -> Converting to EAC3 5.1 with Gain-Safe Fold...");
                audioArgs.AddRange(["-af", "pan=5.1|FL=FL|FR=FR|FC=1.1*FC|LFE=LFE|BL=0.707*SL+0.707*BL|BR=0.707*SR+0.707*BR", "-c:a", "eac3", "-b:a", "640k"]);
                break;
            case 7:
                logger.Log("[Audio] 6.1 detected -> Converting to EAC3 5.1 with Rear-Center fold...");
                audioArgs.AddRange(["-af", "pan=5.1|FL=FL|FR=FR|FC=1.1*FC|LFE=LFE|BL=0.707*SL+0.707*BC|BR=0.707*SR+0.707*BC", "-c:a", "eac3", "-b:a", "640k"]);
                break;
            default:
                logger.Log("[Audio] Converting to EAC3 5.1 640k...");
                audioArgs.AddRange(["-c:a", "eac3", "-b:a", "640k", "-ac", "6"]);
                break;
        }
        string ffmpegArgs = $"-y -i \"{inputMkv}\" -map 0:a:0 {string.Join(" ", audioArgs)} \"{outputEac3Path}\"";
        (int exitCode, _, string stderr) = await processRunner.RunAsync(
            settings.FfmpegExecutable,
            ffmpegArgs,
            onStderr: line =>
            {
                if (line.Contains("size="))
                {
                    logger.Log($"[FFmpeg] {line}");
                }
            },
            cancellationToken: cancellationToken
        ).ConfigureAwait(false);
        if (exitCode is not 0 || !fileSystem.FileExists(outputEac3Path))
        {
            logger.Log($"[Audio] Error converting audio with FFmpeg: {stderr}");
            return null;
        }
        logger.Log($"[Audio] Successfully converted to EAC3: {Path.GetFileName(outputEac3Path)}");
        return outputEac3Path;
    }

    /// <summary>
    /// Locates the DTS / DTS-HD file that BD3D2MK3D (tsMuxeR) already demuxed into the project
    /// folder, by reading the audio entry from __MUX_3D_OPTIONS.json. Falls back to scanning the
    /// project folder for a demuxed .dts/.dtshd file. Never touches the source MKV.
    /// </summary>
    public string? FindDemuxedDtsFile(string projectMkv3dDir)
    {
        string jsonPath = Path.Combine(projectMkv3dDir, "__MUX_3D_OPTIONS.json");
        if (fileSystem.FileExists(jsonPath))
        {
            try
            {
                JsonDocumentOptions options = new()
                {
                    CommentHandling = JsonCommentHandling.Skip,
                    AllowTrailingCommas = true
                };
                using JsonDocument doc = JsonDocument.Parse(fileSystem.ReadAllText(jsonPath), options);
                foreach (JsonElement element in doc.RootElement.EnumerateArray())
                {
                    string arg = element.GetString() ?? "";
                    if (arg.EndsWith(".dts", StringComparison.OrdinalIgnoreCase) ||
                        arg.EndsWith(".dtshd", StringComparison.OrdinalIgnoreCase))
                    {
                        string candidate = Path.Combine(projectMkv3dDir, arg);
                        if (fileSystem.FileExists(candidate))
                        {
                            logger.Log($"[Audio] __MUX_3D_OPTIONS.json references demuxed DTS: {arg}");
                            return candidate;
                        }
                        logger.Log($"[Audio] Warning: JSON references '{arg}' but it is not on disk.");
                    }
                }
            }
            catch (Exception ex)
            {
                logger.Log($"[Audio] Could not parse __MUX_3D_OPTIONS.json: {ex.Message}");
            }
        }
        // Local-only fallback (e.g. JSON already patched by a previous run)
        string? scanned = fileSystem.GetFiles(projectMkv3dDir)
            .Where(f => f.EndsWith(".dts", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".dtshd", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(fileSystem.GetFileLength)
            .FirstOrDefault();
        if (scanned != null)
        {
            logger.Log($"[Audio] Using demuxed DTS found in project folder: {Path.GetFileName(scanned)}");
        }
        return scanned;
    }

    /// <summary>
    /// Replaces BD3D2MK3D's soft default <c>VerticalReduceBy2</c> / <c>HorizontalReduceBy2</c> (1/4-1/2-1/4 blur)
    /// with <c>Spline36Resize</c> for sharper Half-TAB (1920x540 per eye) and Half-SBS (960x1080 per eye) encodes.
    /// </summary>
    public bool UpgradeHalfResResizer(string projectMkv3dDir)
    {
        string avsFile = Path.Combine(projectMkv3dDir, "__ENCODE_3D_MOVIE.avs");
        if (!fileSystem.FileExists(avsFile))
        {
            logger.Log($"[AVS Resize] File not found: {avsFile}");
            return false;
        }
        string content = fileSystem.ReadAllText(avsFile);
        string updated = HalfTabResizeRegex().Replace(content, "StackVertical(Spline36Resize($1, 1920, 540), Spline36Resize($2, 1920, 540))");
        string label = "Half-TAB (1920x540)";
        string resizerTag = "Spline36Resize(1920, 540)";
        if (updated == content)
        {
            updated = HalfSbsResizeRegex().Replace(content, "StackHorizontal(Spline36Resize($1, 960, 1080), Spline36Resize($2, 960, 1080))");
            label = "Half-SBS (960x1080)";
            resizerTag = "Spline36Resize(960, 1080)";
        }
        if (updated == content)
        {
            return false;
        }
        fileSystem.WriteAllText(avsFile, updated);
        logger.Log($"[AVS Resize] Replaced ReduceBy2 with Spline36Resize for {label}.");
        this.StampAvsResizerTag(projectMkv3dDir, resizerTag);
        return true;
    }

    private void StampAvsResizerTag(string projectMkv3dDir, string resizerValue)
    {
        foreach (string tagsName in _tags3DFiles)
        {
            string tagsPath = Path.Combine(projectMkv3dDir, tagsName);
            if (!fileSystem.FileExists(tagsPath))
            {
                continue;
            }
            string xml = fileSystem.ReadAllText(tagsPath);
            if (xml.Contains("<Name>AVS_RESIZER</Name>", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            int insertAt = xml.LastIndexOf("</Tag>", StringComparison.OrdinalIgnoreCase);
            if (insertAt < 0)
            {
                continue;
            }
            string escaped = System.Security.SecurityElement.Escape(resizerValue) ?? resizerValue;
            string entry = $"    <Simple>\r\n      <Name>AVS_RESIZER</Name>\r\n      <String>{escaped}</String>\r\n    </Simple>\r\n  ";
            fileSystem.WriteAllText(tagsPath, xml.Insert(insertAt, entry));
            logger.Log($"[AVS Resize] Stamped AVS_RESIZER={resizerValue} in {tagsName}.");
        }
    }

    public bool InjectAvsTweak(string projectMkv3dDir)
    {
        string avsFile = Path.Combine(projectMkv3dDir, "__ENCODE_3D_MOVIE.avs");
        if (!fileSystem.FileExists(avsFile))
        {
            logger.Log($"[AVS Patch] File not found: {avsFile}");
            return false;
        }
        string content = fileSystem.ReadAllText(avsFile);
        string tweakLine = "Tweak(sat=1.1, cont=1.05)";
        if (content.Contains(tweakLine))
        {
            logger.Log("[AVS Patch] Tweak already exists in AVS file. Skipping.");
            return true;
        }
        string backupFile = $"{avsFile}.bak";
        fileSystem.CopyFile(avsFile, backupFile, overwrite: true);
        logger.Log($"[AVS Patch] Created backup at {Path.GetFileName(backupFile)}");
        string newContent = AvsEndRegex().Replace(content, $"{tweakLine}\r\nReturn(last)");
        fileSystem.WriteAllText(avsFile, newContent);
        logger.Log($"[AVS Patch] Injected '{tweakLine}' right before Return(last)!");
        return true;
    }

    public void NeutralizePostProcessCmd(string projectMkv3dDir, StereoStyle stereoStyle = StereoStyle.HalfTab)
    {
        foreach (string name in _postProcessFiles)
        {
            string targetFile = Path.Combine(projectMkv3dDir, name);
            if (!fileSystem.FileExists(targetFile))
            {
                continue;
            }
            string script = "@echo off\r\nREM Neutralized Explorer popup and pause\r\n";
            if (stereoStyle.IsFull && !stereoStyle.IsMvHevc && this.TryGetMuxOutputPathForPostProcess(projectMkv3dDir, name) is { } outputMkv)
            {
                string mkvpropeditExe = this.ResolveToolsetExecutable("mkvpropedit.exe");
                script += $"\"{EscapeBatchArg(mkvpropeditExe)}\" \"{EscapeBatchArg(outputMkv)}\" --edit track:v1 --delete display-width --delete display-height\r\n";
                script += "exit /B %ERRORLEVEL%\r\n";
                logger.Log($"[PostProcess] Updated {Path.GetFileName(targetFile)} to strip display-width/display-height for {stereoStyle}.");
            }
            else
            {
                script += "exit /B 0\r\n";
                logger.Log($"[PostProcess] Neutralized {Path.GetFileName(targetFile)} (disabled 'pause' and Explorer popups).");
            }
            // BD3D puts "start "" ." and "pause" at the end of post-process scripts which pops
            // Explorer and blocks exit!
            fileSystem.WriteAllText(targetFile, script);
        }
    }

    private string ResolveToolsetExecutable(string exeName)
    {
        string fullPath = Path.Combine(settings.ToolsetDirectory, exeName);
        return fileSystem.FileExists(fullPath) ? fullPath : exeName;
    }

    private static string EscapeBatchArg(string value) => value.Replace("%", "%%");

    private string? TryGetMuxOutputPathForPostProcess(string projectMkv3dDir, string postProcessFileName)
    {
        string? muxFileName = postProcessFileName switch
        {
            "__POSTPROCESS_3D.cmd" => "__MUX_3D_OPTIONS.json",
            "_CUSTOM_POSTPROCESS_3D.cmd" => "_CUSTOM_MUX_3D_OPTIONS.json",
            _ => null
        };
        if (muxFileName is null)
        {
            return null;
        }
        string jsonPath = Path.Combine(projectMkv3dDir, muxFileName);
        if (!fileSystem.FileExists(jsonPath))
        {
            return null;
        }
        try
        {
            JsonDocumentOptions options = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };
            using JsonDocument doc = JsonDocument.Parse(fileSystem.ReadAllText(jsonPath), options);
            List<string> args = [.. doc.RootElement.EnumerateArray().Select(element => element.GetString() ?? "")];
            for (int i = 0; i < args.Count - 1; i++)
            {
                if (args[i] is "--output" or "-o" && !string.IsNullOrWhiteSpace(args[i + 1]))
                {
                    return args[i + 1];
                }
            }
        }
        catch (Exception ex)
        {
            logger.Log($"[PostProcess] Could not read output path from {muxFileName}: {ex.Message}");
        }
        return null;
    }

    /// <summary>
    /// Extracts audio and/or subtitle tracks (preserving languages, track names, and forced/default flags) from a
    /// donor .mkv or .mks into a local .mks file using the bundled mkvmerge.exe in a single pass.
    /// </summary>
    public async Task<string?> ExtractTracksAsync(
        string donorPath,
        string outputMksPath,
        bool includeAudio,
        bool includeSubtitles,
        IReadOnlyList<int>? subtitleTrackIds = null,
        CancellationToken cancellationToken = default)
    {
        if (!includeAudio && !includeSubtitles)
        {
            return null;
        }
        if (!fileSystem.FileExists(donorPath))
        {
            logger.Log($"[Steal] Donor file not found: '{donorPath}'. Skipping track extraction.");
            return null;
        }
        string mkvmergeExe = Path.Combine(settings.ToolsetDirectory, "mkvmerge.exe");
        if (!fileSystem.FileExists(mkvmergeExe))
        {
            mkvmergeExe = "mkvmerge.exe";
        }
        string what = (includeAudio, includeSubtitles) switch
        {
            (true, true) => "audio + subtitle",
            (true, false) => "audio",
            _ => "subtitle"
        };
        logger.Log($"[Steal] Extracting {what} tracks from '{Path.GetFileName(donorPath)}'...");
        string audioFlag = includeAudio ? "" : " --no-audio";
        string subFlag = includeSubtitles
            ? (subtitleTrackIds is { Count: > 0 } ? $" --subtitle-tracks {string.Join(',', subtitleTrackIds)}" : "")
            : " --no-subtitles";
        string args = $"--no-video --no-chapters --no-attachments --no-global-tags --no-track-tags{audioFlag}{subFlag} -o \"{outputMksPath}\" \"{donorPath}\"";
        int nextMilestone = 10;
        (int exitCode, string stdout, string stderr) = await processRunner.RunAsync(
            mkvmergeExe,
            args,
            onStdout: line =>
            {
                if (line.StartsWith("Progress:", StringComparison.OrdinalIgnoreCase) &&
                    int.TryParse(line.AsSpan("Progress:".Length).Trim().TrimEnd('%'), out int percent) &&
                    percent >= nextMilestone)
                {
                    logger.Log($"[Steal] Progress: {percent}%");
                    nextMilestone = (percent / 10 + 1) * 10;
                }
            },
            cancellationToken: cancellationToken).ConfigureAwait(false);
        if (exitCode <= 1 && fileSystem.FileExists(outputMksPath))
        {
            logger.Log($"[Steal] Extracted {what} tracks to '{Path.GetFileName(outputMksPath)}'.");
            return outputMksPath;
        }
        string detail = string.IsNullOrWhiteSpace(stderr) ? stdout : stderr;
        logger.Log($"[Steal] mkvmerge failed (exit {exitCode}): {detail.Trim()}");
        return null;
    }

    public bool UpdateMuxJson(
        string projectMkv3dDir,
        string? customEac3File,
        IReadOnlyList<string> companionFiles,
        IReadOnlyList<string>? extraMksFiles = null,
        bool stolenHasAudio = false)
    {
        bool anyUpdated = false;
        foreach (string targetName in _mux3DOptionsFiles)
        {
            string jsonPath = Path.Combine(projectMkv3dDir, targetName);
            if (!fileSystem.FileExists(jsonPath))
            {
                continue;
            }
            if (this.UpdateSingleMuxJson(jsonPath, projectMkv3dDir, customEac3File, companionFiles, extraMksFiles, stolenHasAudio))
            {
                anyUpdated = true;
            }
        }
        return anyUpdated;
    }

    [GeneratedRegex(@"(?m)^Return\(last\)")]
    private static partial Regex AvsEndRegex();

    [GeneratedRegex(@"(@echo on\r?\n)[\s\S]*?(\r?\n@echo off)", RegexOptions.IgnoreCase)]
    private static partial Regex EncodeCmdBlockRegex();

    [GeneratedRegex(@"(<Name>ENCODER</Name>\s*<String>)[\s\S]*?(</String>)", RegexOptions.IgnoreCase)]
    private static partial Regex EncoderTagRegex();

    [GeneratedRegex(@"(<Name>ENCODER_SETTINGS</Name>\s*<String>)[\s\S]*?(</String>)", RegexOptions.IgnoreCase)]
    private static partial Regex EncoderSettingsTagRegex();

    [GeneratedRegex(@"StackVertical\s*\(\s*VerticalReduceBy2\s*\(\s*(\w+)\s*\)\s*,\s*VerticalReduceBy2\s*\(\s*(\w+)\s*\)\s*\)", RegexOptions.IgnoreCase)]
    private static partial Regex HalfTabResizeRegex();

    [GeneratedRegex(@"StackHorizontal\s*\(\s*HorizontalReduceBy2\s*\(\s*(\w+)\s*\)\s*,\s*HorizontalReduceBy2\s*\(\s*(\w+)\s*\)\s*\)", RegexOptions.IgnoreCase)]
    private static partial Regex HalfSbsResizeRegex();

    /// <summary>
    /// Rewrites a BD3D2MK3D project generated with <c>use_x265=1</c> and Full-TAB AVS to encode 8-bit MV-HEVC via
    /// <c>avs2yuv64.exe | x265_mv_x64.exe</c> (preserving BD3D2MK3D's exact <c>SelectEven</c>/<c>SelectOdd</c> eye order),
    /// and updates <c>__TAGS_3D.xml</c> + the video track name in <c>__MUX_3D_OPTIONS.json</c>.
    /// </summary>
    public void PatchForMvHevc(string projectMkv3dDir, decimal crf, StereoStyle stereoStyle, bool enableRskip = false)
    {
        string mvConfigPath = Path.Combine(projectMkv3dDir, "mv_config.cfg");
        fileSystem.WriteAllText(mvConfigPath, "--num-views 2\r\n--format 2\r\n--input -\r\n");

        string avs2yuvExe = this.ResolveToolsetExecutable("avs2yuv64.exe");
        string x265MvExe = this.ResolveToolsetExecutable("x265_mv_x64.exe");
        string pluginsDir = Path.Combine(settings.ToolsetDirectory, "plugins64bit");
        string formattedCrf = EncodeProfile.FormatCrf(crf);
        string flags = profile.Hevc.MvHevc.Flags
            .Replace("{quality}", formattedCrf);
        if (enableRskip)
        {
            flags = Regex.IsMatch(flags, @"--rskip\s+\S+", RegexOptions.IgnoreCase)
                ? Regex.Replace(flags, @"--rskip\s+\S+", "--rskip 1", RegexOptions.IgnoreCase)
                : $"{flags} --rskip 1";
            logger.Log("[MV-HEVC] EnableRskip checked: using --rskip 1 (faster, slightly softer dark scenes).");
        }
        string remoteHost = settings.RemoteEncoderHost.Trim();
        bool useRemote = !string.IsNullOrEmpty(remoteHost);
        string encodeBlock;
        string encoderLabel;
        if (useRemote)
        {
            int remotePort = settings.RemoteEncoderPort > 0 ? settings.RemoteEncoderPort : 5055;
            string jobName = Path.GetFileName(Path.GetDirectoryName(projectMkv3dDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)) ?? projectMkv3dDir);
            string remoteScriptPath = Path.Combine(projectMkv3dDir, "remote_mvhevc.ps1");
            fileSystem.WriteAllText(remoteScriptPath, BuildRemoteMvHevcScript(remoteHost, remotePort, avs2yuvExe, flags, jobName));
            encodeBlock =
                $"set \"PATH={EscapeBatchArg(settings.ToolsetDirectory)};{EscapeBatchArg(pluginsDir)};%PATH%\"\r\n" +
                "powershell -NoProfile -ExecutionPolicy Bypass -File \"remote_mvhevc.ps1\"";
            encoderLabel = $"x265_mv remote ({remoteHost}:{remotePort})";
        }
        else
        {
            string asmFlag = Avx512F.IsSupported && Avx512BW.IsSupported && Avx512DQ.IsSupported && Avx512F.VL.IsSupported
                ? "--asm avx512 "
                : string.Empty;
            encodeBlock =
                $"set \"PATH={EscapeBatchArg(settings.ToolsetDirectory)};{EscapeBatchArg(pluginsDir)};%PATH%\"\r\n" +
                $"\"{EscapeBatchArg(avs2yuvExe)}\" \"__ENCODE_3D_MOVIE.avs\" -o - | \"{EscapeBatchArg(x265MvExe)}\" --y4m --multiview-config \"mv_config.cfg\" {asmFlag}{flags} --csv \"x265_mv.csv\" --output \"MKV3D_3D.265\"";
            encoderLabel = "x265_mv_x64.exe (multiview)";
        }
        string trackName = $"0:{stereoStyle.TrackPrefix} (HEVC 8-bit x265 CRF {formattedCrf})";

        string encodeCmdPath = Path.Combine(projectMkv3dDir, "__ENCODE_3D.cmd");
        if (fileSystem.FileExists(encodeCmdPath))
        {
            string cmd = fileSystem.ReadAllText(encodeCmdPath);
            string patchedCmd = EncodeCmdBlockRegex().Replace(cmd, $"$1{encodeBlock}$2", 1);
            if (!ReferenceEquals(cmd, patchedCmd) && patchedCmd != cmd)
            {
                fileSystem.WriteAllText(encodeCmdPath, patchedCmd);
                logger.Log(useRemote
                    ? $"[MV-HEVC] Rewrote __ENCODE_3D.cmd for remote MV-HEVC encode on {remoteHost}:{(settings.RemoteEncoderPort > 0 ? settings.RemoteEncoderPort : 5055)} (CRF {crf})."
                    : $"[MV-HEVC] Rewrote __ENCODE_3D.cmd for 8-bit x265 multiview (CRF {crf}, --no-weightp, --min-keyint 1).");
            }
            else
            {
                logger.Log("[MV-HEVC] Warning: Could not locate encoder block in __ENCODE_3D.cmd.");
            }
        }
        foreach (string tagsName in _tags3DFiles)
        {
            string tagsPath = Path.Combine(projectMkv3dDir, tagsName);
            if (!fileSystem.FileExists(tagsPath))
            {
                continue;
            }
            string xml = fileSystem.ReadAllText(tagsPath);
            string escapedFlags = System.Security.SecurityElement.Escape(flags) ?? flags;
            string patchedXml = EncoderTagRegex().Replace(xml, $"$1{encoderLabel}$2", 1);
            patchedXml = EncoderSettingsTagRegex().Replace(patchedXml, $"$1{escapedFlags}$2", 1);
            if (patchedXml != xml)
            {
                fileSystem.WriteAllText(tagsPath, patchedXml);
            }
        }
        this.UpdateVideoTrackName(projectMkv3dDir, "[MV-HEVC]", trackName);
    }

    /// <summary>
    /// Rewrites an x264 <c>__ENCODE_3D.cmd</c> to stream Y4M from <c>avs2yuv64.exe</c> over TCP to the remote macOS
    /// <c>encode_server.py</c> (native ARM64 <c>x264</c>), passing the exact flags and optional <c>chapters_3D.qpfile</c>.
    /// </summary>
    public void PatchForRemoteX264(string projectMkv3dDir)
    {
        string remoteHost = settings.RemoteEncoderHost.Trim();
        if (string.IsNullOrEmpty(remoteHost))
        {
            return;
        }
        string encodeCmdPath = Path.Combine(projectMkv3dDir, "__ENCODE_3D.cmd");
        if (!fileSystem.FileExists(encodeCmdPath))
        {
            logger.Log("[Remote x264] Warning: __ENCODE_3D.cmd not found.");
            return;
        }
        string cmd = fileSystem.ReadAllText(encodeCmdPath);
        Match blockMatch = EncodeCmdBlockRegex().Match(cmd);
        if (!blockMatch.Success)
        {
            logger.Log("[Remote x264] Warning: Could not locate encoder block in __ENCODE_3D.cmd.");
            return;
        }
        // Collapse cmd line continuations (^ + newline) inside the x264 invocation
        string flatBlock = Regex.Replace(blockMatch.Value, @"\^\r?\n\s*", " ");
        Match exeMatch = Regex.Match(flatBlock, @"x264(?:_x64)?\.exe""?\s+(?<args>.+?)(?:\r?\n|$)", RegexOptions.IgnoreCase);
        if (!exeMatch.Success)
        {
            logger.Log("[Remote x264] Warning: Could not parse x264 command line; leaving local encode intact.");
            return;
        }
        string rawArgs = exeMatch.Groups["args"].Value.Trim();
        // Remove --output "...", --qpfile "...", --frames N, --fps X (y4m header supplies fps; qpfile sent inline)
        string flags = Regex.Replace(rawArgs, @"--output\s+(?:""[^""]*""|\S+)", "", RegexOptions.IgnoreCase);
        flags = Regex.Replace(flags, @"--qpfile\s+(?:""[^""]*""|\S+)", "", RegexOptions.IgnoreCase);
        flags = Regex.Replace(flags, @"--frames\s+\d+", "", RegexOptions.IgnoreCase);
        flags = Regex.Replace(flags, @"--fps\s+\S+", "", RegexOptions.IgnoreCase);
        flags = Regex.Replace(flags, @"""[^""]*\.avs""\s*$", "", RegexOptions.IgnoreCase);
        flags = Regex.Replace(flags, @"\s{2,}", " ").Trim();

        string? qpfileText = null;
        string qpPath = Path.Combine(projectMkv3dDir, "chapters_3D.qpfile");
        if (fileSystem.FileExists(qpPath))
        {
            qpfileText = fileSystem.ReadAllText(qpPath);
        }

        int remotePort = settings.RemoteEncoderPort > 0 ? settings.RemoteEncoderPort : 5055;
        string avs2yuvExe = this.ResolveToolsetExecutable("avs2yuv64.exe");
        string pluginsDir = Path.Combine(settings.ToolsetDirectory, "plugins64bit");
        string jobName = Path.GetFileName(Path.GetDirectoryName(projectMkv3dDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)) ?? projectMkv3dDir);
        string remoteScriptPath = Path.Combine(projectMkv3dDir, "remote_x264.ps1");
        fileSystem.WriteAllText(remoteScriptPath, BuildRemoteEncodeScript(remoteHost, remotePort, avs2yuvExe, "x264", flags, jobName, qpfileText));

        string encodeBlock =
            $"set \"PATH={EscapeBatchArg(settings.ToolsetDirectory)};{EscapeBatchArg(pluginsDir)};%PATH%\"\r\n" +
            "powershell -NoProfile -ExecutionPolicy Bypass -File \"remote_x264.ps1\"";
        string patchedCmd = EncodeCmdBlockRegex().Replace(cmd, $"$1{encodeBlock}$2", 1);
        fileSystem.WriteAllText(encodeCmdPath, patchedCmd);

        string encoderLabel = $"x264 remote ({remoteHost}:{remotePort})";
        foreach (string tagsName in _tags3DFiles)
        {
            string tagsPath = Path.Combine(projectMkv3dDir, tagsName);
            if (!fileSystem.FileExists(tagsPath))
            {
                continue;
            }
            string xml = fileSystem.ReadAllText(tagsPath);
            string patchedXml = EncoderTagRegex().Replace(xml, $"$1{encoderLabel}$2", 1);
            if (patchedXml != xml)
            {
                fileSystem.WriteAllText(tagsPath, patchedXml);
            }
        }
        logger.Log($"[Remote x264] Rewrote __ENCODE_3D.cmd for native remote x264 encode on {remoteHost}:{remotePort}.");
    }

    private static string BuildRemoteMvHevcScript(string host, int port, string avs2yuvExe, string flags, string jobName)
        => BuildRemoteEncodeScript(host, port, avs2yuvExe, "x265_mv", flags, jobName, qpfile: null);

    private static string BuildRemoteEncodeScript(string host, int port, string avs2yuvExe, string codec, string flags, string jobName, string? qpfile)
    {
        bool isX264 = codec.Equals("x264", StringComparison.OrdinalIgnoreCase);
        string headerJson = isX264
            ? JsonSerializer.Serialize(new { job = jobName, codec = "x264", flags, qpfile })
            : JsonSerializer.Serialize(new { job = jobName, codec = "x265_mv", flags });
        string psHost = host.Replace("'", "''");
        string psExe = avs2yuvExe.Replace("'", "''");
        string psHeader = headerJson.Replace("'", "''");
        string outFile = isX264 ? "MKV3D_3D.264" : "MKV3D_3D.265";
        string logFile = isX264 ? "remote_x264.log" : "remote_mvhevc.log";
        string tag = isX264 ? "[Remote x264]" : "[Remote MV-HEVC]";
        string encName = isX264 ? "x264" : "x265_mv";
        return $$"""
            $ErrorActionPreference = 'Stop'
            $remoteHost = '{{psHost}}'
            $remotePort = {{port}}
            $avs2yuvExe = '{{psExe}}'
            $headerLine = '{{psHeader}}' + "`n"
            $workdir = (Get-Location).Path

            function Read-ExactBytes($stream, [long]$count, [string]$outPath) {
                $fs = [IO.File]::Create($outPath)
                $buf = New-Object byte[] (4MB)
                [long]$remaining = $count
                try {
                    while ($remaining -gt 0) {
                        $toRead = [int][Math]::Min([long]$buf.Length, [long]$remaining)
                        $n = $stream.Read($buf, 0, $toRead)
                        if ($n -le 0) { throw "Unexpected EOF receiving $outPath ($remaining bytes remaining)" }
                        $fs.Write($buf, 0, $n)
                        $remaining -= $n
                    }
                } finally {
                    $fs.Close()
                }
            }

            $logPath = Join-Path $workdir '{{logFile}}'
            function Log-Msg([string]$msg) {
                $line = "[$(Get-Date -Format 'yyyy-MM-dd HH:mm:ss')] $msg"
                Write-Host $msg
                Add-Content -Path $logPath -Value $line -Encoding UTF8
            }

            try {
                Log-Msg "{{tag}} Connecting to ${remoteHost}:${remotePort}..."
                $tcp = [Net.Sockets.TcpClient]::new($remoteHost, $remotePort)
                $tcp.SendBufferSize = 4MB
                $tcp.ReceiveBufferSize = 4MB
                $tcp.Client.SetSocketOption([Net.Sockets.SocketOptionLevel]::Socket, [Net.Sockets.SocketOptionName]::KeepAlive, $true)
                $net = $tcp.GetStream()

                $headerBytes = [Text.Encoding]::UTF8.GetBytes($headerLine)
                $net.Write($headerBytes, 0, $headerBytes.Length)
                $net.Flush()

                Log-Msg "{{tag}} Streaming Y4M from avs2yuv64..."
                $psi = [Diagnostics.ProcessStartInfo]::new($avs2yuvExe, "`"$workdir\__ENCODE_3D_MOVIE.avs`" -o -")
                $psi.WorkingDirectory = $workdir
                $psi.UseShellExecute = $false
                $psi.RedirectStandardOutput = $true
                $psi.RedirectStandardError = $true
                $proc = [Diagnostics.Process]::Start($psi)

                $stderrTask = $proc.StandardError.ReadToEndAsync()
                $proc.StandardOutput.BaseStream.CopyTo($net, 4MB)
                $net.Flush()
                Log-Msg "{{tag}} Y4M CopyTo complete; shutting down send side."
                $tcp.Client.Shutdown([Net.Sockets.SocketShutdown]::Send)
                $proc.WaitForExit()
                $avsStderr = $stderrTask.GetAwaiter().GetResult()
                if ($avsStderr) { Log-Msg $avsStderr.Trim() }
                Log-Msg "{{tag}} avs2yuv64 exited with code $($proc.ExitCode)."
                if ($proc.ExitCode -ne 0) {
                    throw "avs2yuv64 exited with code $($proc.ExitCode); aborting so truncated output is never muxed."
                }
                $expectedFrames = $null
                if ($avsStderr -match '(\d+)\s+frames') {
                    $expectedFrames = [int]$Matches[1]
                }

                Log-Msg "{{tag}} Waiting for remote {{encName}} to finish..."
                $respBuf = New-Object IO.MemoryStream
                while ($true) {
                    $b = $net.ReadByte()
                    if ($b -lt 0) { throw "Remote host closed connection before sending status" }
                    if ($b -eq 10) { break }
                    $respBuf.WriteByte([byte]$b)
                }
                $resp = [Text.Encoding]::UTF8.GetString($respBuf.ToArray()) | ConvertFrom-Json
                [long]$outBytes = if ($null -ne $resp.output_bytes) { [long]$resp.output_bytes } else { [long]$resp.hevc_bytes }
                Log-Msg "{{tag}} Remote exit=$($resp.exit), out=$outBytes bytes, csv=$($resp.csv_bytes) bytes"

                $outPath = Join-Path $workdir '{{outFile}}'
                $csvPath = Join-Path $workdir 'x265_mv.csv'
                if ($outBytes -gt 0) {
                    Read-ExactBytes $net $outBytes $outPath
                }
                if ($resp.csv_bytes -gt 0) {
                    Read-ExactBytes $net ([long]$resp.csv_bytes) $csvPath
                }

                if ([int]$resp.exit -ne 0) {
                    throw "Remote {{encName}} exited with code $($resp.exit)"
                }
                if ($null -ne $expectedFrames) {
                    if ($null -ne $resp.encoded_frames) {
                        $encodedFrames = [int]$resp.encoded_frames
                        if ($encodedFrames -ne $expectedFrames) {
                            throw "Frame count mismatch: avs2yuv reported $expectedFrames, {{encName}} encoded $encodedFrames."
                        }
                        Log-Msg "{{tag}} Verified exact frame count: $encodedFrames frames."
                    } elseif (Test-Path $csvPath) {
                        $rows = Import-Csv $csvPath
                        if ($rows -and $rows.Count -gt 0) {
                            $row = $rows[0]
                            $iCount = 0; $pCount = 0; $bCount = 0
                            [int]::TryParse("$($row.'I count')".Trim(), [ref]$iCount) | Out-Null
                            [int]::TryParse("$($row.'P count')".Trim(), [ref]$pCount) | Out-Null
                            [int]::TryParse("$($row.'B count')".Trim(), [ref]$bCount) | Out-Null
                            $encodedFrames = $iCount + $pCount + $bCount
                            if ($encodedFrames -ne $expectedFrames) {
                                throw "Frame count mismatch: avs2yuv reported $expectedFrames, {{encName}} CSV encoded $encodedFrames."
                            }
                            Log-Msg "{{tag}} Verified exact frame count: $encodedFrames frames."
                        }
                    }
                }

                $net.Close()
                $tcp.Close()

                if ($resp.ack_token) {
                    $ackTcp = [Net.Sockets.TcpClient]::new($remoteHost, $remotePort)
                    $ackNet = $ackTcp.GetStream()
                    $ackLine = (@{ ack = "$($resp.ack_token)" } | ConvertTo-Json -Compress) + "`n"
                    $ackBytes = [Text.Encoding]::UTF8.GetBytes($ackLine)
                    $ackNet.Write($ackBytes, 0, $ackBytes.Length)
                    $ackNet.Flush()
                    $ackNet.Close()
                    $ackTcp.Close()
                    Log-Msg "{{tag}} Sent OK ACK token."
                }
                exit 0
            } catch {
                Log-Msg "{{tag}} ERROR: $_"
                throw
            }
            """;
    }

    /// <summary>
    /// Rewrites <c>__MUX_3D.cmd</c> to wrap the raw MV-HEVC stream via <c>MP4Box</c> (preserving <c>hvcC</c>+<c>lhvC</c>),
    /// mux audio/subtitles/chapters with <c>mkvmerge</c> (without video, since <c>mkvmerge</c> strips View 1),
    /// and combine both into the final <c>.mkv</c> via <c>ffmpeg -bsf:v:0 hevc_mp4toannexb -max_interleave_delta 0 -metadata:s:v:0 stereo_mode=block_lr</c>.
    /// <c>-max_interleave_delta 0</c> prevents audio/subtitle packets from being dumped between <c>V[0]</c> and <c>V[1]</c>
    /// (which otherwise emit <c>dts=N/A</c> after <c>hevc_mp4toannexb</c> and cause a startup stall on CoreELEC 22).
    /// Call after <see cref="UpdateMuxJson"/> so all final audio/subtitle options are included.
    /// </summary>
    public void PatchMuxForMvHevc(string projectMkv3dDir, decimal crf)
    {
        string mp4boxExe = Path.Combine(settings.ToolsetDirectory, "gpac", "mp4box.exe");
        if (!fileSystem.FileExists(mp4boxExe))
        {
            mp4boxExe = "mp4box.exe";
        }
        string mkvmergeExe = this.ResolveToolsetExecutable("mkvmerge.exe");

        foreach (string muxJsonName in _mux3DOptionsFiles)
        {
            string jsonPath = Path.Combine(projectMkv3dDir, muxJsonName);
            if (!fileSystem.FileExists(jsonPath))
            {
                continue;
            }
            string? outputMkv = null;
            string videoFile = "MKV3D_3D.265";
            string mp4boxFps = "24000/1001";
            List<string> extrasArgs = [];
            try
            {
                JsonDocumentOptions options = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };
                List<string> args = [];
                using (JsonDocument doc = JsonDocument.Parse(fileSystem.ReadAllText(jsonPath), options))
                {
                    args.AddRange(doc.RootElement.EnumerateArray().Select(element => element.GetString() ?? ""));
                }
                int videoIdx = args.FindIndex(a => a.EndsWith(".265", StringComparison.OrdinalIgnoreCase));
                if (videoIdx >= 0)
                {
                    videoFile = args[videoIdx];
                }
                int skipStart = videoIdx;
                if (videoIdx >= 2)
                {
                    for (int i = videoIdx - 2; i >= 0; i -= 2)
                    {
                        if (!_trackOptionSwitches.Contains(args[i]))
                        {
                            break;
                        }
                        if (args[i].Equals("--default-duration", StringComparison.OrdinalIgnoreCase)
                            && ParseMp4BoxFps(args[i + 1]) is { } parsedFps)
                        {
                            mp4boxFps = parsedFps;
                        }
                        skipStart = i;
                    }
                }
                for (int i = 0; i < args.Count; i++)
                {
                    if (videoIdx >= 0 && i >= skipStart && i <= videoIdx)
                    {
                        continue;
                    }
                    if (i + 1 < args.Count && (args[i] is "--output" or "-o"))
                    {
                        outputMkv = args[i + 1];
                        extrasArgs.Add(args[i]);
                        extrasArgs.Add("MKV3D_3D_extras.mkv");
                        i++;
                        continue;
                    }
                    extrasArgs.Add(args[i]);
                }
            }
            catch (Exception ex)
            {
                logger.Log($"[MV-HEVC] Warning: Could not build extras mux options from {muxJsonName}: {ex.Message}");
                continue;
            }
            if (string.IsNullOrWhiteSpace(outputMkv))
            {
                continue;
            }
            string outputDir = Path.GetDirectoryName(outputMkv) ?? string.Empty;
            string extrasJsonName = muxJsonName.StartsWith("_CUSTOM", StringComparison.OrdinalIgnoreCase)
                ? "_CUSTOM_MV_EXTRAS_OPTIONS.json"
                : "_MV_EXTRAS_OPTIONS.json";
            string muxCmdName = muxJsonName.StartsWith("_CUSTOM", StringComparison.OrdinalIgnoreCase)
                ? "_CUSTOM_MUX_3D.cmd"
                : "__MUX_3D.cmd";
            fileSystem.WriteAllText(Path.Combine(projectMkv3dDir, extrasJsonName), JsonSerializer.Serialize(extrasArgs, _writeOptions));

            string mkdirLine = !string.IsNullOrEmpty(outputDir)
                ? $"if not exist \"{EscapeBatchArg(outputDir)}\" mkdir \"{EscapeBatchArg(outputDir)}\"\r\n"
                : string.Empty;

            string script =
                "@echo off\r\n" +
                mkdirLine +
                $"\"{EscapeBatchArg(mp4boxExe)}\" -add \"{EscapeBatchArg(videoFile)}:fps={mp4boxFps}:colr=nclx,bt709,bt709,bt709,off\" -new \"MKV3D_3D_mv.mp4\"\r\n" +
                "if errorlevel 1 exit /B %ERRORLEVEL%\r\n" +
                $"\"{EscapeBatchArg(mkvmergeExe)}\" \"@{extrasJsonName}\"\r\n" +
                "if errorlevel 2 exit /B %ERRORLEVEL%\r\n" +
                $"\"{EscapeBatchArg(settings.FfmpegExecutable)}\" -y -i \"MKV3D_3D_mv.mp4\" -i \"MKV3D_3D_extras.mkv\" -map 0:v:0 -map 1 -map_metadata 1 -map_chapters 1 -c copy -bsf:v:0 hevc_mp4toannexb -max_interleave_delta 0 -metadata:s:v:0 stereo_mode=block_lr -metadata:s:v:0 \"title=3D MV-HEVC (HEVC 8-bit x265 CRF {crf})\" \"{EscapeBatchArg(outputMkv)}\"\r\n" +
                "if errorlevel 1 exit /B %ERRORLEVEL%\r\n" +
                "del /f /q \"MKV3D_3D_mv.mp4\" \"MKV3D_3D_extras.mkv\" 2>nul\r\n" +
                "exit /B 0\r\n";
            fileSystem.WriteAllText(Path.Combine(projectMkv3dDir, muxCmdName), script);
            logger.Log($"[MV-HEVC] Rewrote {muxCmdName} for MP4Box + mkvmerge extras + ffmpeg (-max_interleave_delta 0) block_lr MKV mux.");
        }
    }

    private static string? ParseMp4BoxFps(string defaultDurationArg)
    {
        int colon = defaultDurationArg.IndexOf(':');
        string value = colon >= 0 ? defaultDurationArg[(colon + 1)..] : defaultDurationArg;
        value = value.Trim();
        if (value.EndsWith("fps", StringComparison.OrdinalIgnoreCase))
        {
            value = value[..^3];
        }
        else if (value.EndsWith('p') || value.EndsWith('i'))
        {
            value = value[..^1];
        }
        value = value.Trim();
        return value.Length > 0 ? value : null;
    }

    private void UpdateVideoTrackName(string projectMkv3dDir, string logTag, string trackName)
    {
        foreach (string muxName in _mux3DOptionsFiles)
        {
            string jsonPath = Path.Combine(projectMkv3dDir, muxName);
            if (!fileSystem.FileExists(jsonPath))
            {
                continue;
            }
            try
            {
                JsonDocumentOptions options = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };
                List<string> args = [];
                using (JsonDocument doc = JsonDocument.Parse(fileSystem.ReadAllText(jsonPath), options))
                {
                    args.AddRange(doc.RootElement.EnumerateArray().Select(element => element.GetString() ?? ""));
                }
                int videoIdx = args.FindIndex(a => a.EndsWith(".265", StringComparison.OrdinalIgnoreCase));
                if (videoIdx >= 2)
                {
                    for (int i = videoIdx - 2; i >= 0; i -= 2)
                    {
                        if (!_trackOptionSwitches.Contains(args[i]))
                        {
                            break;
                        }
                        if (args[i].Equals("--track-name", StringComparison.OrdinalIgnoreCase))
                        {
                            args[i + 1] = trackName;
                            break;
                        }
                    }
                    fileSystem.WriteAllText(jsonPath, JsonSerializer.Serialize(args, _writeOptions));
                }
            }
            catch (Exception ex)
            {
                logger.Log($"{logTag} Warning: Could not update track name in {muxName}: {ex.Message}");
            }
        }
    }

    private bool UpdateSingleMuxJson(
        string jsonPath,
        string projectMkv3dDir,
        string? customEac3File,
        IReadOnlyList<string> companionFiles,
        IReadOnlyList<string>? extraMksFiles,
        bool stolenHasAudio)
    {
        try
        {
            string rawJson = fileSystem.ReadAllText(jsonPath);
            JsonDocumentOptions options = new()
            {
                CommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true
            };
            using JsonDocument doc = JsonDocument.Parse(rawJson, options);
            List<string> arguments = [.. doc.RootElement.EnumerateArray().Select(element => element.GetString() ?? "")];
            // If we converted DTS to custom EAC3, strip original DTS/DTS-HD audio tracks from arguments
            if (!string.IsNullOrEmpty(customEac3File) && fileSystem.FileExists(customEac3File))
            {
                while (true)
                {
                    int dtsIndex = -1;
                    for (int i = 0; i < arguments.Count; i++)
                    {
                        string arg = arguments[i];
                        if (arg.EndsWith(".dts", StringComparison.OrdinalIgnoreCase) ||
                            arg.EndsWith(".dtshd", StringComparison.OrdinalIgnoreCase))
                        {
                            dtsIndex = i;
                            break;
                        }
                    }
                    if (dtsIndex < 0)
                    {
                        break;
                    }
                    int startIndex = dtsIndex;
                    while (startIndex >= 2 && _trackOptionSwitches.Contains(arguments[startIndex - 2]))
                    {
                        startIndex -= 2;
                    }
                    int removeCount = dtsIndex - startIndex + 1;
                    logger.Log($"[Mux Options] Stripping original DTS track '{arguments[dtsIndex]}' and its switches from {Path.GetFileName(jsonPath)}.");
                    arguments.RemoveRange(startIndex, removeCount);
                }
            }
            // Check if any existing audio tracks remain in JSON (or if we're injecting stolen audio)
            bool hasAudioTrack = stolenHasAudio;
            if (!hasAudioTrack)
            {
                foreach (string arg in arguments)
                {
                    if (arg.EndsWith(".dts", StringComparison.OrdinalIgnoreCase) ||
                        arg.EndsWith(".dtshd", StringComparison.OrdinalIgnoreCase) ||
                        arg.EndsWith(".ac3", StringComparison.OrdinalIgnoreCase) ||
                        arg.EndsWith(".ec3", StringComparison.OrdinalIgnoreCase) ||
                        arg.EndsWith(".flac", StringComparison.OrdinalIgnoreCase) ||
                        arg.EndsWith(".wav", StringComparison.OrdinalIgnoreCase) ||
                        arg.EndsWith(".mka", StringComparison.OrdinalIgnoreCase))
                    {
                        hasAudioTrack = true;
                        break;
                    }
                }
            }
            // If we converted DTS to custom EAC3, inject it
            if (!string.IsNullOrEmpty(customEac3File) && fileSystem.FileExists(customEac3File))
            {
                string destEac3 = Path.Combine(projectMkv3dDir, Path.GetFileName(customEac3File));
                if (!destEac3.Equals(customEac3File, StringComparison.OrdinalIgnoreCase))
                {
                    fileSystem.CopyFile(customEac3File, destEac3, overwrite: true);
                }
                logger.Log($"[Mux Options] Injecting converted EAC3 audio: {Path.GetFileName(destEac3)}");
                arguments.Add("--track-name");
                arguments.Add("0:English (E-AC-3 5.1 640k)");
                arguments.Add("--language");
                arguments.Add("0:eng");
                arguments.Add("--default-track");
                arguments.Add(hasAudioTrack ? "0:no" : "0:yes");
                arguments.Add(Path.GetFileName(destEac3));
                hasAudioTrack = true;
            }
            // If still no audio track in JSON, check if tsMuxeR demuxed an audio file in the
            // project folder that BD3D2MK3D missed or failed to rename (e.g. *.ec3, *.ac3, *.dts)
            if (!hasAudioTrack)
            {
                List<string> audioCandidates = [];
                foreach (string f in fileSystem.GetFiles(projectMkv3dDir))
                {
                    if (f.EndsWith(".ec3", StringComparison.OrdinalIgnoreCase) ||
                        f.EndsWith(".ac3", StringComparison.OrdinalIgnoreCase) ||
                        f.EndsWith(".dts", StringComparison.OrdinalIgnoreCase) ||
                        f.EndsWith(".mka", StringComparison.OrdinalIgnoreCase))
                    {
                        audioCandidates.Add(f);
                    }
                }
                if (audioCandidates is [{ } primaryAudio, ..])
                {
                    string ext = Path.GetExtension(primaryAudio).TrimStart('.').ToUpperInvariant();
                    logger.Log($"[Mux Options] Auto-recovered orphaned demuxed audio: {Path.GetFileName(primaryAudio)}");
                    arguments.Add("--track-name");
                    arguments.Add($"0:English ({ext})");
                    arguments.Add("--language");
                    arguments.Add("0:eng");
                    arguments.Add("--default-track");
                    arguments.Add("0:yes");
                    arguments.Add(Path.GetFileName(primaryAudio));
                    hasAudioTrack = true;
                }
            }
            // Ingest all matching companion files (.ec3, .mka, .mks, .sup, .srt, .ass)
            foreach (string companion in companionFiles)
            {
                if (!fileSystem.FileExists(companion))
                {
                    continue;
                }
                string ext = Path.GetExtension(companion).ToLowerInvariant();
                string destCompanion = Path.Combine(projectMkv3dDir, Path.GetFileName(companion));
                if (!destCompanion.Equals(companion, StringComparison.OrdinalIgnoreCase))
                {
                    fileSystem.CopyFile(companion, destCompanion, overwrite: true);
                }
                logger.Log($"[Mux Options] Ingesting companion file into mux: {Path.GetFileName(destCompanion)}");
                if (ext is ".ec3" or ".ac3" or ".mka")
                {
                    arguments.Add("--track-name");
                    arguments.Add($"0:English ({ext.TrimStart('.').ToUpperInvariant()})");
                    arguments.Add("--language");
                    arguments.Add("0:eng");
                    arguments.Add("--default-track");
                    arguments.Add(hasAudioTrack ? "0:no" : "0:yes");
                    arguments.Add(Path.GetFileName(destCompanion));
                    hasAudioTrack = true;
                }
                else if (ext is ".mks" or ".sup" or ".srt" or ".ass")
                {
                    string lang = "eng";
                    string compLower = Path.GetFileName(companion).ToLowerInvariant();
                    if (compLower.Contains(".spa.") || compLower.Contains(".es."))
                    {
                        lang = "spa";
                    }
                    else if (compLower.Contains(".fre.") || compLower.Contains(".fra.") || compLower.Contains(".fr."))
                    {
                        lang = "fre";
                    }
                    else if (compLower.Contains(".ger.") || compLower.Contains(".deu.") || compLower.Contains(".de."))
                    {
                        lang = "ger";
                    }
                    arguments.Add("--language");
                    arguments.Add($"0:{lang}");
                    if (compLower.Contains("forced"))
                    {
                        arguments.Add("--forced-track");
                        arguments.Add("0:yes");
                        arguments.Add("--default-track");
                        arguments.Add("0:yes");
                        arguments.Add("--track-name");
                        arguments.Add($"0:{(lang == "eng" ? "English" : lang.ToUpperInvariant())} (Forced)");
                    }
                    arguments.Add(Path.GetFileName(destCompanion));
                }
            }
            if (extraMksFiles is not null)
            {
                foreach (string extraMks in extraMksFiles)
                {
                    if (string.IsNullOrEmpty(extraMks) || !fileSystem.FileExists(extraMks))
                    {
                        continue;
                    }
                    string destMks = Path.Combine(projectMkv3dDir, Path.GetFileName(extraMks));
                    if (!destMks.Equals(extraMks, StringComparison.OrdinalIgnoreCase))
                    {
                        fileSystem.CopyFile(extraMks, destMks, overwrite: true);
                    }
                    logger.Log($"[Mux Options] Injecting stolen tracks: {Path.GetFileName(destMks)}");
                    arguments.Add(Path.GetFileName(destMks));
                }
            }
            string outputJson = JsonSerializer.Serialize(arguments, _writeOptions);
            fileSystem.WriteAllText(jsonPath, outputJson);
            logger.Log($"[Mux Options] Successfully updated {Path.GetFileName(jsonPath)} with audio and companion tracks!");
            return true;
        }
        catch (Exception ex)
        {
            logger.Log($"[Mux Options] Error updating JSON options {Path.GetFileName(jsonPath)}: {ex.Message}");
            return false;
        }
    }
}
