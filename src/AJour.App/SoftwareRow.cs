using System.ComponentModel;

namespace AJour.App;

/// <summary>Une mise à jour de logiciel, avec sa case à cocher.</summary>
public sealed class SoftwareRow(SoftwareUpdate update) : INotifyPropertyChanged
{
    // Version installée inconnue : la mise à jour est peut-être inutile, l'utilisateur décide.
    private bool _isSelected = update.InstalledVersion is not null;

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

    public string Details => Update.Publisher is { } publisher ? $"{publisher}, {Update.Id}" : Update.Id;
    public string Versions => $"{Update.InstalledVersion ?? "Version inconnue"}  →  {Update.AvailableVersion}";

    public event PropertyChangedEventHandler? PropertyChanged;
}
