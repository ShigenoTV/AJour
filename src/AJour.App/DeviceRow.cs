using System.ComponentModel;

namespace AJour.App;

/// <summary>Où en est la recherche de mises à jour, pour l'état affiché sur chaque périphérique.</summary>
public enum CheckState { Pending, Done, Failed }

/// <summary>Un périphérique de la liste, avec la mise à jour proposée s'il y en a une.</summary>
public sealed class DeviceRow : INotifyPropertyChanged
{
    private readonly DriverInfo? _device;
    private readonly CheckState _state;
    private bool _isSelected;

    /// <param name="device">Null si la mise à jour ne correspond à aucun périphérique identifié.</param>
    public DeviceRow(DriverInfo? device, UpdateInfo? update, CheckState state)
    {
        (_device, Update, _state) = (device, update, state);
        // Seules les mises à jour clairement utiles sont cochées d'office.
        _isSelected = CanInstall && update?.Comparison is (UpdateComparison.Newer or UpdateComparison.MissingDriver);
        Category = HasUpdate || HasProblem ? DeviceCategories.ToHandle : DeviceCategories.Of(device?.DeviceClass);
    }

    /// <summary>
    /// Construit la liste complète : une ligne par périphérique, plus les mises à jour qui ne
    /// correspondent à aucun d'eux.
    /// </summary>
    public static List<DeviceRow> Build(
        IReadOnlyList<DriverInfo> devices, IReadOnlyList<UpdateInfo> updates, CheckState state)
    {
        var known = devices.Select(d => d.DeviceId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var byDevice = updates.ToLookup(
            u => u.InstalledDeviceId is { } id && known.Contains(id) ? id : "", StringComparer.OrdinalIgnoreCase);

        return
        [
            .. byDevice[""].Select(u => new DeviceRow(null, u, state))
                .Concat(devices.SelectMany(d => byDevice[d.DeviceId].DefaultIfEmpty().Select(u => new DeviceRow(d, u, state))))
                .OrderBy(r => DeviceCategories.Rank(r.Category))
                .ThenByDescending(r => r.IsSelected).ThenByDescending(r => r.HasUpdate)
                .ThenBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase),
        ];
    }

    public UpdateInfo? Update { get; }
    public string Category { get; }
    public bool HasUpdate => Update is not null;
    public bool HasProblem => _device?.ProblemCode is > 0;

    /// <summary>Faux si le pilote exige une saisie ; la licence, elle, est demandée à la confirmation.</summary>
    public bool CanInstall => Update is not null && SkipReason is null;
    private string? SkipReason => Update is null ? null : UpdateService.SkipReason(Update, acceptEula: true);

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

    public string Name => _device?.Name ?? Update?.Title ?? "";
    public string? HardwareId => _device?.HardwareIds.FirstOrDefault() ?? Update?.HardwareId;

    /// <summary>Deuxième ligne : fournisseur et pilote installé.</summary>
    public string Installed
    {
        get
        {
            if (_device is null) return "Périphérique non identifié";
            return string.Join(", ", new[]
            {
                _device.HasDriver ? _device.Provider : "Aucun pilote installé",
                // La version au format de NVIDIA (621.47) se compare à celle proposée, pas celle de Windows.
                _device.HasDriver ? Describe(Update is { OpensInstaller: true } ? Update.InstalledVersion : _device.Version, _device.Date) : null,
                _device.IsSigned == false ? "pilote non signé" : null,
                // L'état de droite parle alors de la mise à jour : le problème est rappelé ici.
                HasUpdate && HasProblem ? _device.Status : null,
            }.OfType<string>());
        }
    }

    /// <summary>Troisième ligne, seulement s'il y a une mise à jour.</summary>
    public string? Offered
    {
        get
        {
            if (Update is null) return null;
            // Le titre contient déjà la version ; on ajoute la source, la date et la taille.
            string details = string.Join(", ", new[]
            {
                Update.Source,
                Update.Date?.ToString("dd/MM/yyyy"),
                Update.MaxSizeBytes is { } bytes ? $"{bytes / 1048576.0:0.0} Mo max." : null,
            }.OfType<string>());
            string text = $"Proposé : {Update.Title}{(details.Length > 0 ? $" ({details})" : "")}";
            return SkipReason is { } reason ? $"{text}\nNon installable ici : {reason}" : text;
        }
    }

    public string Status => (Update?.Comparison, HasProblem) switch
    {
        (UpdateComparison.Newer, _) => "Mise à jour disponible",
        (UpdateComparison.MissingDriver, _) => "Pilote disponible",
        (UpdateComparison.Older, _) => "Version plus ancienne",
        (not null, _) => "Mise à jour proposée",
        (null, true) => _device!.Status,
        _ => _state switch
        {
            CheckState.Pending => "Vérification...",
            // Windows Update peut ignorer une version publiée ailleurs : on n'affirme pas « à jour ».
            CheckState.Done => "Aucune mise à jour",
            _ => "Non vérifié",
        },
    };

    /// <summary>Couleur de l'état : Action, Problem ou Neutral.</summary>
    public string Tone =>
        Update?.Comparison is UpdateComparison.Newer or UpdateComparison.MissingDriver ? "Action"
        : HasProblem || Update?.Comparison == UpdateComparison.Older ? "Problem"
        : "Neutral";

    /// <summary>Icône de la police Segoe Fluent Icons, fournie avec Windows 11.</summary>
    public string Icon => DeviceCategories.Of(_device?.DeviceClass) switch
    {
        "Cartes graphiques" or "Écrans" => "\uE7F4",
        "Réseau" => "\uE839",
        "Bluetooth" => "\uE702",
        "Audio" => "\uE767",
        "Stockage" => "\uEDA2",
        "Clavier, souris et saisie" => "\uE92E",
        "Caméras et scanners" => "\uE722",
        "Imprimantes" => "\uE749",
        "USB" => "\uE88E",
        "Sécurité" => "\uE72E",
        DeviceCategories.Unknown => "\uE9CE",
        _ => "\uE950",
    };

    public bool Matches(string text) =>
        new[] { Name, _device?.Provider, _device?.DeviceClass, _device?.Version, HardwareId, Update?.Title, DeviceCategories.Of(_device?.DeviceClass) }
            .Any(v => v?.Contains(text, StringComparison.CurrentCultureIgnoreCase) == true);

    private static string Describe(string? version, DateOnly? date) => (version, date) switch
    {
        (null, null) => "version inconnue",
        (null, _) => $"du {date:dd/MM/yyyy}",
        (_, null) => version,
        _ => $"{version} du {date:dd/MM/yyyy}",
    };

    public event PropertyChangedEventHandler? PropertyChanged;
}
