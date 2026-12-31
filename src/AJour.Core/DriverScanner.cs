using System.Globalization;
using System.Runtime.InteropServices;

namespace AJour;

/// <summary>
/// Module 1 : inventaire des périphériques et de leurs pilotes, via WMI. Lecture seule.
/// </summary>
/// <remarks>
/// Deux classes sont croisées par DeviceID :
///  - Win32_PnPEntity liste TOUS les périphériques, y compris ceux sans pilote, avec leur état
///    et la liste complète de leurs identifiants matériels ;
///  - Win32_PnPSignedDriver donne la version, la date, le fournisseur et la signature.
/// </remarks>
public sealed class DriverScanner(SafetyManager safety)
{
    private sealed record SignedDriver(
        string? Name, string? Class, string? Provider, string? Version, string? Date,
        string? Inf, bool? IsSigned, string? Signer, string? HardwareId);

    public List<DriverInfo> Scan()
    {
        safety.Log("Analyse des périphériques (WMI)...");
        using var services = Wmi.Connect(@"root\cimv2");

        var drivers = ReadSignedDrivers(services);
        var result = new List<DriverInfo>();

        foreach (var entity in Wmi.Query(services, "SELECT * FROM Win32_PnPEntity"))
        {
            string? id = entity.TryGetString("DeviceID");
            if (id is null) continue; // Inexploitable sans identifiant

            drivers.TryGetValue(id, out SignedDriver? driver);
            int? problem = ToInt(entity.TryGet("ConfigManagerErrorCode"));
            string[] hardwareIds = entity.TryGet("HardwareID") as string[] ?? [];
            if (hardwareIds.Length == 0 && driver?.HardwareId is { } single) hardwareIds = [single];

            result.Add(new DriverInfo
            {
                DeviceId = id,
                Name = entity.TryGetString("Name") ?? driver?.Name ?? "(périphérique inconnu)",
                DeviceClass = entity.TryGetString("PNPClass") ?? driver?.Class,
                Provider = driver?.Provider,
                Version = driver?.Version,
                Date = ParseWmiDate(driver?.Date),
                InfName = driver?.Inf,
                IsSigned = driver?.IsSigned,
                Signer = driver?.Signer,
                ProblemCode = problem,
                Status = DescribeProblem(problem),
                HardwareIds = hardwareIds,
                CompatibleIds = entity.TryGet("CompatibleID") as string[] ?? [],
            });
        }

        safety.Log($"{result.Count} périphériques trouvés, dont {result.Count(d => d.ProblemCode is > 0)} avec un problème.");
        // Les périphériques en erreur d'abord, puis par classe et par nom.
        return [.. result.OrderByDescending(d => d.ProblemCode is > 0).ThenBy(d => d.DeviceClass).ThenBy(d => d.Name)];
    }

    private Dictionary<string, SignedDriver> ReadSignedDrivers(ComObject services)
    {
        var drivers = new Dictionary<string, SignedDriver>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var item in Wmi.Query(services, "SELECT * FROM Win32_PnPSignedDriver"))
            {
                if (item.TryGetString("DeviceID") is not { } id) continue;
                drivers[id] = new SignedDriver(
                    item.TryGetString("DeviceName"), item.TryGetString("DeviceClass"),
                    item.TryGetString("DriverProviderName"), item.TryGetString("DriverVersion"),
                    item.TryGetString("DriverDate"), item.TryGetString("InfName"),
                    item.TryGet("IsSigned") as bool?, item.TryGetString("Signer"),
                    item.TryGetString("HardWareID"));
            }
        }
        catch (COMException ex)
        {
            // On garde la liste des périphériques, mais on le dit : rien n'est masqué.
            safety.Log($"Détails des pilotes incomplets (Win32_PnPSignedDriver) : {ex.Message}", LogLevel.Warning);
        }
        return drivers;
    }

    private static int? ToInt(object? value) => value switch
    {
        int i => i,
        long l => (int)l,
        _ => null,
    };

    /// <summary>Convertit une date WMI « 20240131000000.000000+000 ». Null si absente ou invalide.</summary>
    internal static DateOnly? ParseWmiDate(string? value) =>
        value is { Length: >= 8 }
        && DateOnly.TryParseExact(value.AsSpan(0, 8), "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            ? date
            : null;

    /// <summary>Traduit les codes d'erreur les plus courants du Gestionnaire de périphériques.</summary>
    internal static string DescribeProblem(int? code) => code switch
    {
        null => "Inconnu",
        0 => "OK",
        1 => "Mal configuré (code 1)",
        10 => "Ne démarre pas (code 10)",
        14 => "Redémarrage requis (code 14)",
        18 => "Pilote à réinstaller (code 18)",
        22 => "Désactivé (code 22)",
        24 => "Absent ou défaillant (code 24)",
        28 => "Pilote manquant (code 28)",
        31 => "Pilote non chargé (code 31)",
        39 => "Pilote corrompu (code 39)",
        43 => "Arrêté sur erreur (code 43)",
        45 => "Non connecté (code 45)",
        52 => "Signature refusée (code 52)",
        _ => $"Problème (code {code})",
    };
}
