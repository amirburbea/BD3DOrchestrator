using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Threading.Tasks;

namespace BD3DOrchestrator;

/// <summary>
/// Standalone state and actions for editing one <see cref="Job"/>. Hosted by <see
/// cref="MainWindowViewModel"/> today, and reusable in a future queue master-detail view or modal dialog.
/// </summary>
public sealed class JobEditorViewModel : ObservableObject
{
    private readonly IEncodeProfile _profile;
    private readonly IJobRunner _runner;
    private readonly IMessageLogger _logger;

    public JobEditorViewModel(IEncodeProfile profile, IJobRunner runner, IMessageLogger logger)
    {
        this._profile = profile;
        this._runner = runner;
        this._logger = logger;
        this.Job.PropertyChanged += this.OnJobPropertyChanged;
        this.Job.StereoStyle = profile.DefaultStereoStyle;
    }

    public IReadOnlyList<StereoStyle> AvailableStereoStyles { get; } = Enum.GetValues<StereoStyle>();

    public string ExtraQualityLabel
    {
        get
        {
            if (this.Job.StereoStyle.IsMvHevc)
            {
                return $"Extra quality: encode at CRF {EncodeProfile.FormatCrf(this._profile.Hevc.MvHevc.ExtraQualityCrf)} instead of {EncodeProfile.FormatCrf(this._profile.Hevc.MvHevc.Crf)} (bigger file)";
            }
            return this._profile is { Crf: { } crf, ExtraQualityCrf: { } extraQualityCrf }
                ? $"Extra quality: encode at CRF {EncodeProfile.FormatCrf(extraQualityCrf)} instead of {EncodeProfile.FormatCrf(crf)} (bigger file)"
                : $"Extra quality (unavailable: {this._profile.ExtraQualityUnavailableReason})";
        }
    }

    public bool IsEditable
    {
        get;
        set => this.SetField(ref field, value);
    } = true;

    /// <summary>
    /// MV-HEVC always has a 1-step CRF boost; x264 requires CRF mode above 0.
    /// </summary>
    public bool IsExtraQualityAvailable => this.Job.StereoStyle.IsMvHevc || this._profile.ExtraQualityCrf is not null;

    /// <summary>
    /// True when the selected 3D format is MV-HEVC (used to show MV-HEVC-only options).
    /// </summary>
    public bool IsMvHevc => this.Job.StereoStyle.IsMvHevc;

    /// <summary>
    /// Stealing tracks from a previous encode is disabled for MV-HEVC.
    /// </summary>
    public bool IsStealAvailable => !this.Job.StereoStyle.IsMvHevc;

    public Job Job
    {
        get;
        set
        {
            if (ReferenceEquals(field, value))
            {
                return;
            }
            field.PropertyChanged -= this.OnJobPropertyChanged;
            value.PropertyChanged += this.OnJobPropertyChanged;
            this.SetField(ref field, value);
        }
    } = new();

    public void ClearStealFile() => JobRunner.ClearStealFile(this.Job);

    public async Task LoadAsync(string path)
    {
        try
        {
            await this._runner.LoadAsync(this.Job, path);
        }
        catch (Exception ex)
        {
            this._logger.Log($"Could not load '{path}': {ex.Message}");
        }
    }

    public async Task LoadStealFileAsync(string path)
    {
        try
        {
            await this._runner.LoadStealFileAsync(this.Job, path);
        }
        catch (Exception ex)
        {
            this._logger.Log($"[Steal] Could not inspect '{path}': {ex.Message}");
        }
    }

    public void ResetJob()
    {
        this.Job = new() { StereoStyle = this._profile.DefaultStereoStyle };
        this.OnPropertyChanged(nameof(this.IsExtraQualityAvailable));
        this.OnPropertyChanged(nameof(this.ExtraQualityLabel));
        this.OnPropertyChanged(nameof(this.IsMvHevc));
        this.OnPropertyChanged(nameof(this.IsStealAvailable));
    }

    private void OnJobPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(Job.StereoStyle))
        {
            return;
        }
        if (this.Job.StereoStyle.IsMvHevc && !string.IsNullOrEmpty(this.Job.StealPath))
        {
            this.ClearStealFile();
        }
        this.OnPropertyChanged(nameof(this.IsExtraQualityAvailable));
        this.OnPropertyChanged(nameof(this.ExtraQualityLabel));
        this.OnPropertyChanged(nameof(this.IsMvHevc));
        this.OnPropertyChanged(nameof(this.IsStealAvailable));
    }
}
