using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace BD3DOrchestrator;

public sealed record NvencProfile(
    int Cq = 19,
    string Flags = "-vf \"setparams=range=tv:colorspace=bt709:color_primaries=bt709:color_trc=bt709,format=p010le\" -c:v hevc_nvenc -preset p7 -tune hq -rc vbr -cq {quality} -b:v 0 -multipass fullres -spatial-aq 1 -aq-strength 4 -temporal-aq 1 -rc-lookahead 32 -bf 4 -b_ref_mode middle -qp_cb_offset -2 -qp_cr_offset -2 -color_range tv -colorspace bt709 -color_primaries bt709 -color_trc bt709")
{
    /// <summary>One CQ step below <see cref="Cq"/>, as Extra Quality is for x264 CRF. Never below 1: <c>-cq 0</c> means "auto".</summary>
    public int ExtraQualityCq => Math.Max(1, this.Cq - 1);
}

public sealed record QsvProfile(
    int Icq = 16,
    string SoftwareFilter = "-vf \"setparams=range=tv:colorspace=bt709:color_primaries=bt709:color_trc=bt709,format=p010le\"",
    string VppFilter = "-init_hw_device dxva2=dx -init_hw_device qsv=hw@dx -filter_hw_device hw -vf \"setparams=range=tv:colorspace=bt709:color_primaries=bt709:color_trc=bt709,format=nv12,hwupload=extra_hw_frames=16,vpp_qsv=format=p010le:out_color_matrix=bt709:out_color_primaries=bt709:out_color_transfer=bt709:out_range=tv\"",
    string Flags = "{filter} -c:v hevc_qsv -low_power 0 -preset veryslow -global_quality {quality} -extbrc 1 -look_ahead_depth 32 -bf 4 -b_strategy 1 -adaptive_i 1 -adaptive_b 1 -color_range tv -colorspace bt709 -color_primaries bt709 -color_trc bt709")
{
    /// <summary>One ICQ step below <see cref="Icq"/>, as Extra Quality is for x264 CRF. Never below 1, the lowest ICQ.</summary>
    public int ExtraQualityIcq => Math.Max(1, this.Icq - 1);
}

public sealed record HevcProfile(NvencProfile Nvenc, QsvProfile Qsv)
{
    public HevcProfile() : this(new NvencProfile(), new QsvProfile()) { }
}

public interface IEncodeProfile
{
    StereoStyle DefaultStereoStyle { get; }
    string FullResX264Level { get; }
    string Hash { get; }
    HevcProfile Hevc { get; }
    string MkvTitleTemplate { get; }
    string OutputNameTemplate { get; }
    /// <summary>BD3D2MK3D settings by name, in profile.json order. A name listed twice keeps its last value.</summary>
    IReadOnlyDictionary<string, string> Settings { get; }
    string SourcePath { get; }
    /// <summary>
    /// Tcl script lines that force every profile setting (both ::config(...) and the live ::var).
    /// </summary>
    string TclBlock { get; }

    /// <summary>
    /// The x264 CRF this profile encodes at, or null when it doesn't encode x264 in CRF mode (then there is no CRF to adjust).
    /// </summary>
    decimal? Crf { get; }

    /// <summary>
    /// The CRF for the "extra quality" option: one step below the profile's (lower CRF = higher quality), never below 0.
    /// Null when there is nothing lower to go to (see <see cref="ExtraQualityUnavailableReason"/>).
    /// </summary>
    decimal? ExtraQualityCrf => this.Crf is { } crf and > 0 ? Math.Max(0, crf - 1) : null;

    /// <summary>Why the "extra quality" option can't be used with this profile, or null when it can.</summary>
    string? ExtraQualityUnavailableReason => this.Crf switch
    {
        null => "the profile does not encode x264 in CRF mode",
        <= 0 => "the profile is already at CRF 0, the lowest",
        _ => null
    };
}

/// <summary>
/// Shared, machine-independent encoding profile. Replaces whatever happens to be saved in each PC's
/// BD3D2MK3D.cfg so every machine produces the same encode and the same file name.
/// </summary>
public sealed class EncodeProfile : IEncodeProfile
{
    // Ordered only so TclBlock reads like profile.json; Tcl variable names are case-sensitive, hence Ordinal.
    private readonly OrderedDictionary<string, string> _settings = [with(StringComparer.Ordinal)];

    public StereoStyle DefaultStereoStyle { get; } = StereoStyle.HalfTab;
    public string FullResX264Level { get; } = "force 5.0";
    public string Hash { get; }
    public HevcProfile Hevc { get; } = new();
    public string MkvTitleTemplate { get; } = "{title}";
    public string OutputNameTemplate { get; } = "{title}.3d.{style}.mkv";
    public IReadOnlyDictionary<string, string> Settings => this._settings;
    public string SourcePath { get; }
    public string TclBlock { get; }
    public decimal? Crf { get; }

    public EncodeProfile(AppSettings settings, IFileSystem fileSystem)
    {
        string path = settings.ResolvedProfilePath;
        this.SourcePath = path;
        string raw = fileSystem.ReadAllText(path);
        JsonDocumentOptions options = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };
        using JsonDocument doc = JsonDocument.Parse(raw, options);
        JsonElement root = doc.RootElement;
        if (root.TryGetProperty(nameof(this.OutputNameTemplate), out JsonElement nameElem) && nameElem.GetString() is { Length: > 0 } name)
        {
            this.OutputNameTemplate = name;
        }
        if (root.TryGetProperty(nameof(this.MkvTitleTemplate), out JsonElement titleElem) && titleElem.GetString() is { Length: > 0 } title)
        {
            this.MkvTitleTemplate = title;
        }
        StereoStyle profileDefaultStyle = StereoStyle.HalfTab;
        if (root.TryGetProperty(nameof(this.DefaultStereoStyle), out JsonElement styleElem)
            && styleElem.GetString() is { Length: > 0 } styleName
            && Enum.TryParse(styleName, ignoreCase: true, out StereoStyle parsedStyle))
        {
            profileDefaultStyle = parsedStyle;
        }
        this.DefaultStereoStyle = settings.DefaultStereoStyle ?? profileDefaultStyle;
        if (root.TryGetProperty(nameof(this.FullResX264Level), out JsonElement levelElem) && levelElem.GetString() is { Length: > 0 } fullResLevel)
        {
            this.FullResX264Level = fullResLevel;
        }
        this.Hevc = ParseHevcProfile(root);
        if (root.TryGetProperty(nameof(this.Settings), out JsonElement settingsElem) && settingsElem.ValueKind is JsonValueKind.Object)
        {
            foreach (JsonProperty prop in settingsElem.EnumerateObject())
            {
                string value = prop.Value.ValueKind switch
                {
                    JsonValueKind.True => "1",
                    JsonValueKind.False => "0",
                    JsonValueKind.Number => prop.Value.GetRawText(),
                    _ => prop.Value.GetString() ?? ""
                };
                this._settings[prop.Name] = value; // last one wins, as it would in Tcl
            }
        }
        // Hash only what affects output, so comments, whitespace and the order of the settings don't change it.
        // DefaultStereoStyle is left out: it only preselects the UI, and each run records its own stereo_style.
        StringBuilder canon = new();
        canon.Append(this.OutputNameTemplate).Append('\n')
            .Append(this.MkvTitleTemplate).Append('\n')
            .Append(this.FullResX264Level).Append('\n')
            .Append(this.Hevc.Nvenc.Cq).Append('/').Append(this.Hevc.Nvenc.Flags).Append('\n')
            .Append(this.Hevc.Qsv.Icq).Append('/').Append(this.Hevc.Qsv.SoftwareFilter).Append('/').Append(this.Hevc.Qsv.VppFilter).Append('/').Append(this.Hevc.Qsv.Flags).Append('\n');
        foreach ((string key, string value) in this._settings.OrderBy(setting => setting.Key, StringComparer.Ordinal))
        {
            canon.Append(key).Append('=').Append(value).Append('\n');
        }
        this.Hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canon.ToString())))[..12].ToLowerInvariant();
        this.TclBlock = this.BuildTclBlock();
        this.Crf = this.ReadCrf();
    }

    private static HevcProfile ParseHevcProfile(JsonElement root)
    {
        NvencProfile nvenc = new();
        QsvProfile qsv = new();
        if (!root.TryGetProperty(nameof(Hevc), out JsonElement hevcElem) || hevcElem.ValueKind is not JsonValueKind.Object)
        {
            return new HevcProfile(nvenc, qsv);
        }
        if (hevcElem.TryGetProperty(nameof(HevcProfile.Nvenc), out JsonElement nvencElem) && nvencElem.ValueKind is JsonValueKind.Object)
        {
            nvenc = nvenc with
            {
                Cq = ReadInt(nvencElem, nameof(NvencProfile.Cq), nvenc.Cq),
                Flags = ReadString(nvencElem, nameof(NvencProfile.Flags), nvenc.Flags)
            };
        }
        if (hevcElem.TryGetProperty(nameof(HevcProfile.Qsv), out JsonElement qsvElem) && qsvElem.ValueKind is JsonValueKind.Object)
        {
            qsv = qsv with
            {
                Icq = ReadInt(qsvElem, nameof(QsvProfile.Icq), qsv.Icq),
                SoftwareFilter = ReadString(qsvElem, nameof(QsvProfile.SoftwareFilter), qsv.SoftwareFilter),
                VppFilter = ReadString(qsvElem, nameof(QsvProfile.VppFilter), qsv.VppFilter),
                Flags = ReadString(qsvElem, nameof(QsvProfile.Flags), qsv.Flags)
            };
        }
        RequirePlaceholders("Hevc.Nvenc.Flags", nvenc.Flags, "{quality}");
        RequirePlaceholders("Hevc.Qsv.Flags", qsv.Flags, "{filter}", "{quality}");
        return new HevcProfile(nvenc, qsv);

        // Without these the encode would silently run with no quality setting (or no color/format filter).
        static void RequirePlaceholders(string name, string flags, params string[] placeholders)
        {
            string[] missing = [.. placeholders.Where(placeholder => !flags.Contains(placeholder, StringComparison.Ordinal))];
            if (missing.Length > 0)
            {
                throw new InvalidDataException($"profile.json {name} must contain {string.Join(" and ", missing)}.");
            }
        }

        static int ReadInt(JsonElement obj, string name, int fallback) =>
            obj.TryGetProperty(name, out JsonElement elem) && elem.ValueKind is JsonValueKind.Number && elem.TryGetInt32(out int v) ? v : fallback;

        static string ReadString(JsonElement obj, string name, string fallback) =>
            obj.TryGetProperty(name, out JsonElement elem) && elem.GetString() is { Length: > 0 } s ? s : fallback;
    }

    /// <summary>"18", "17.5": CRF values as x264 and the UI show them.</summary>
    public static string FormatCrf(decimal crf) => crf.ToString("0.##", CultureInfo.InvariantCulture);

    private decimal? ReadCrf()
    {
        if (this._settings.GetValueOrDefault("use_x265") == "1" || !"CRF".Equals(this._settings.GetValueOrDefault("x264mode"), StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        return decimal.TryParse(this._settings.GetValueOrDefault("x264crf"), NumberStyles.Number, CultureInfo.InvariantCulture, out decimal crf) ? crf : null;
    }

    private string BuildTclBlock()
    {
        StringBuilder sb = new();
        foreach ((string key, string value) in this._settings)
        {
            string v = TclMethods.Quote(value);
            sb.Append("set ::config(").Append(key).Append(") ").Append(v).Append('\n');
            sb.Append("set ::").Append(key).Append(' ').Append(v).Append('\n');
        }
        return sb.ToString();
    }
}
