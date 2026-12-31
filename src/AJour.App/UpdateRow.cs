using System.ComponentModel;

namespace AJour.App;

/// <summary>Une mise à jour affichée dans la liste, avec sa case à cocher.</summary>
public sealed class UpdateRow : INotifyPropertyChanged
{
    private bool _isSelected;

    public UpdateRow(UpdateInfo info)
    {
        Info = info;
        // Seules les mises à jour clairement utiles sont cochées d'office.
        _isSelected = CanInstall && info.Comparison is (UpdateComparison.Newer or UpdateComparison.MissingDriver);
    }

    public UpdateInfo Info { get; }

    /// <summary>Faux si le pilote exige une saisie ; la licence, elle, est demandée à la confirmation.</summary>
    public bool CanInstall => SkipReason is null;
    public string? SkipReason => UpdateService.SkipReason(Info, acceptEula: true);

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected == value) return;
            _isSelected = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected)));
        }
    }

    public string Device => Info.InstalledDevice ?? "Périphérique non identifié";
    public string Installed => Info.Comparison == UpdateComparison.MissingDriver
        ? "aucun pilote"
        : Describe(Info.InstalledVersion, Info.InstalledDate);
    public string Offered => Describe(Info.VersionFromTitle, Info.Date);
    public string Badge => Info.Comparison switch
    {
        UpdateComparison.Newer => "Plus récent",
        UpdateComparison.MissingDriver => "Pilote manquant",
        UpdateComparison.Older => "Plus ancien",
        UpdateComparison.SameDate => "Même date",
        _ => "Non comparable",
    };
    public string Size => Info.MaxSizeBytes is { } bytes ? $"{bytes / 1048576.0:0.0} Mo max." : "";

    private static string Describe(string? version, DateOnly? date) => (version, date) switch
    {
        (null, null) => "version inconnue",
        (null, _) => $"du {date:dd/MM/yyyy}",
        (_, null) => version,
        _ => $"{version} du {date:dd/MM/yyyy}",
    };

    public event PropertyChangedEventHandler? PropertyChanged;
}
