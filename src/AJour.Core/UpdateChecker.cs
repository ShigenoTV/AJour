using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace AJour;

/// <summary>Une mise à jour trouvée, avec l'objet COM nécessaire pour la télécharger et l'installer.</summary>
internal sealed class AvailableUpdate
{
    internal AvailableUpdate(UpdateInfo info, ComObject native) => (Info, Native) = (info, native);
    public UpdateInfo Info { get; }
    internal ComObject Native { get; }
}

/// <summary>
/// Module 2 : recherche des mises à jour de pilotes via l'agent Windows Update (WUA). Lecture seule.
/// Seule source interrogée : le service Windows Update configuré sur le PC.
/// </summary>
internal sealed partial class UpdateChecker : IDisposable
{
    private readonly SafetyManager _safety;
    private readonly List<AvailableUpdate> _found = [];

    public UpdateChecker(SafetyManager safety)
    {
        _safety = safety;
        Session = ComObject.Create("Microsoft.Update.Session");
        Session.Set("ClientApplicationID", "AJour");
    }

    /// <summary>Session partagée avec <see cref="DriverInstaller"/>.</summary>
    internal ComObject Session { get; }

    public IReadOnlyList<AvailableUpdate> Search(IReadOnlyList<DriverInfo> installed)
    {
        _safety.Log("Recherche des mises à jour auprès de Windows Update (cela peut prendre quelques minutes)...");
        using var searcher = Session.CallObject("CreateUpdateSearcher");
        searcher.Set("Online", true);

        ComObject result;
        try
        {
            result = searcher.CallObject("Search", "IsInstalled=0 and Type='Driver' and IsHidden=0");
        }
        catch (COMException ex)
        {
            throw new InvalidOperationException($"Recherche Windows Update impossible : {DescribeError(ex.HResult)}", ex);
        }

        using (result)
        {
            int code = result.Call("ResultCode") as int? ?? 0;
            if (code == 3) _safety.Log("Recherche terminée avec des avertissements : la liste peut être incomplète.", LogLevel.Warning);
            else if (code != 2) throw new InvalidOperationException($"La recherche Windows Update a échoué (code {code}).");

            using var updates = result.CallObject("Updates");
            foreach (var native in updates.Items(keepAlive: true))
            {
                try
                {
                    var info = Read(native, installed);
                    if (IsSameVersion(info))
                    {
                        _safety.Log($"{info.Title} : non proposé, cette version est déjà installée.");
                        native.Dispose();
                        continue;
                    }
                    _found.Add(new AvailableUpdate(info, native));
                }
                catch (Exception ex) when (ex is COMException or InvalidOperationException)
                {
                    // Une entrée illisible ne doit pas masquer les autres.
                    _safety.Log($"Mise à jour ignorée, car illisible : {ex.Message}", LogLevel.Warning);
                    native.Dispose();
                }
            }
        }
        _safety.Log($"{_found.Count} mise(s) à jour de pilote proposée(s).");
        return _found;
    }

    private static UpdateInfo Read(ComObject update, IReadOnlyList<DriverInfo> installed)
    {
        using var identity = update.CallObject("Identity");
        using var behavior = update.TryGet("InstallationBehavior") as ComObject;
        string title = update.TryGetString("Title") ?? "(sans titre)";
        string? hardwareId = update.TryGetString("DriverHardwareID");
        DateOnly? date = update.TryGet("DriverVerDate") is DateTime d ? DateOnly.FromDateTime(d) : null;
        var (device, comparison) = Compare(hardwareId, date, installed);

        return new UpdateInfo
        {
            UpdateId = identity.Call("UpdateID") as string ?? throw new InvalidOperationException("identifiant absent"),
            Title = title,
            DriverClass = update.TryGetString("DriverClass"),
            Provider = update.TryGetString("DriverProvider") ?? update.TryGetString("DriverManufacturer"),
            HardwareId = hardwareId,
            Date = date,
            VersionFromTitle = ParseVersion(title),
            MaxSizeBytes = update.TryGet("MaxDownloadSize") is decimal size ? (long)size : null,
            EulaAccepted = update.TryGet("EulaAccepted") as bool? ?? false,
            EulaText = update.TryGetString("EulaText"),
            // En cas de doute, on suppose qu'une saisie peut être demandée.
            CanRequestUserInput = behavior?.TryGet("CanRequestUserInput") as bool? ?? true,
            InstalledDevice = device?.Name,
            InstalledDeviceId = device?.DeviceId,
            InstalledVersion = device?.Version,
            InstalledDate = device?.Date,
            Comparison = comparison,
        };
    }

    /// <summary>
    /// Associe la mise à jour à un périphérique présent, puis compare les dates de pilote.
    /// Si plusieurs périphériques correspondent, on retient celui qui a le plus besoin de la mise à jour.
    /// </summary>
    internal static (DriverInfo? Device, UpdateComparison Result) Compare(
        string? hardwareId, DateOnly? offered, IReadOnlyList<DriverInfo> installed)
    {
        if (hardwareId is null) return (null, UpdateComparison.Unknown);

        var device = installed
            .Where(d => d.HardwareIds.Contains(hardwareId, StringComparer.OrdinalIgnoreCase)
                     || d.CompatibleIds.Contains(hardwareId, StringComparer.OrdinalIgnoreCase))
            .OrderBy(d => d.HasDriver)
            .ThenBy(d => d.Date ?? DateOnly.MaxValue)
            .FirstOrDefault();

        if (device is null) return (null, UpdateComparison.Unknown);
        if (!device.HasDriver) return (device, UpdateComparison.MissingDriver);
        if (offered is null || device.Date is null) return (device, UpdateComparison.Unknown);
        return (device, offered.Value.CompareTo(device.Date.Value) switch
        {
            > 0 => UpdateComparison.Newer,
            0 => UpdateComparison.SameDate,
            < 0 => UpdateComparison.Older,
        });
    }

    /// <summary>
    /// Windows Update repropose parfois la version déjà installée, avec seulement une date plus récente.
    /// </summary>
    internal static bool IsSameVersion(UpdateInfo update) =>
        Version.TryParse(update.VersionFromTitle, out var offered)
        && Version.TryParse(update.InstalledVersion, out var installed)
        && offered == installed;

    /// <summary>Extrait la version d'un titre du type « Intel - Net - 23.60.1.2 ».</summary>
    internal static string? ParseVersion(string title) =>
        VersionRegex().Matches(title) is { Count: > 0 } matches ? matches[^1].Value : null;

    [GeneratedRegex(@"\b\d+(?:\.\d+){2,3}\b")]
    private static partial Regex VersionRegex();

    /// <summary>Explique les erreurs Windows Update les plus fréquentes.</summary>
    internal static string DescribeError(int hr) => unchecked((uint)hr) switch
    {
        0x8024402C or 0x80072EE7 => "serveur Windows Update introuvable (vérifiez la connexion ou le proxy)",
        0x80072EE2 or 0x80072EFD => "le serveur Windows Update ne répond pas (vérifiez la connexion)",
        0x80070422 => "le service Windows Update est désactivé",
        0x80240016 => "une autre installation est déjà en cours",
        0x8024002E => "l'accès à Windows Update est bloqué par une stratégie",
        0x80246002 => "l'empreinte du fichier téléchargé est incorrecte",
        0x80070005 => "accès refusé (droits administrateur requis)",
        _ => "erreur Windows",
    } + $" [0x{hr:X8}]";

    public void Dispose()
    {
        foreach (var update in _found) update.Native.Dispose();
        _found.Clear();
        Session.Dispose();
    }
}
