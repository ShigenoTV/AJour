using System.ComponentModel;

namespace AJour.App;

/// <summary>Une mise à jour de logiciel, avec sa case à cocher.</summary>
public sealed class SoftwareRow(SoftwareUpdate update, IgnoreList ignored) : INotifyPropertyChanged
{
    // Version installée inconnue : la mise à jour est peut-être inutile, l'utilisateur décide.
    private bool _isSelected = update.InstalledVersion is not null && !ignored.Contains(update);

    public SoftwareUpdate Update { get; } = update;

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

    public bool IsIgnored => ignored.Contains(Update);
    public string IgnoreLabel => IsIgnored ? "Ne plus ignorer" : "Ignorer...";
    public string IgnoreVersionLabel => $"Ignorer la version {Update.AvailableVersion}";

    /// <summary>À appeler après une modification de la liste des logiciels ignorés.</summary>
    public void RefreshIgnored()
    {
        if (IsIgnored) IsSelected = false;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null)); // Tout a pu changer
    }

    public string Details => string.Join(", ", new[]
    {
        Update.Publisher, Update.Id,
        !IsIgnored ? null : ignored.IgnoresAllVersions(Update.Id) ? "logiciel ignoré" : "version ignorée",
    }.OfType<string>());
    public string Versions => $"{Update.InstalledVersion ?? "Version inconnue"}  →  {Update.AvailableVersion}";

    public event PropertyChangedEventHandler? PropertyChanged;
}
