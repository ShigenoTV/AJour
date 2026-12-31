using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AJour;

/// <summary>Un périphérique et le pilote qui lui est associé (s'il existe).</summary>
public sealed record DriverInfo
{
    public required string DeviceId { get; init; }
    public required string Name { get; init; }
    public string? DeviceClass { get; init; }
    public string? Provider { get; init; }
    public string? Version { get; init; }
    public DateOnly? Date { get; init; }
    public string? InfName { get; init; }
    /// <summary>true / false, ou null si Windows ne donne pas l'information.</summary>
    public bool? IsSigned { get; init; }
    public string? Signer { get; init; }
    /// <summary>Code du Gestionnaire de périphériques : 0 = tout va bien, 28 = pilote absent...</summary>
    public int? ProblemCode { get; init; }
    public required string Status { get; init; }
    public string[] HardwareIds { get; init; } = [];
    public string[] CompatibleIds { get; init; } = [];

    [JsonIgnore]
    public bool HasDriver => Version is not null || InfName is not null;
}

/// <summary>Position de la mise à jour proposée par rapport au pilote installé.</summary>
public enum UpdateComparison
{
    /// <summary>Périphérique ou dates introuvables : comparaison impossible.</summary>
    Unknown,
    /// <summary>Le périphérique n'a encore aucun pilote.</summary>
    MissingDriver,
    Newer,
    SameDate,
    Older,
}

/// <summary>Une mise à jour de pilote proposée par Windows Update.</summary>
public sealed record UpdateInfo
{
    public required string UpdateId { get; init; }
    public required string Title { get; init; }
    public string? DriverClass { get; init; }
    public string? Provider { get; init; }
    public string? HardwareId { get; init; }
    public DateOnly? Date { get; init; }
    /// <summary>Extraite du titre : l'API Windows Update n'expose pas la version du pilote.</summary>
    public string? VersionFromTitle { get; init; }
    public long? MaxSizeBytes { get; init; }
    public bool EulaAccepted { get; init; }
    [JsonIgnore]
    public string? EulaText { get; init; }
    public bool CanRequestUserInput { get; init; }
    public string? InstalledDevice { get; init; }
    public string? InstalledDeviceId { get; init; }
    public string? InstalledVersion { get; init; }
    public DateOnly? InstalledDate { get; init; }
    public UpdateComparison Comparison { get; init; }
}

public static class Labels
{
    public static string Text(this UpdateComparison comparison) => comparison switch
    {
        UpdateComparison.Newer => "plus récent",
        UpdateComparison.Older => "PLUS ANCIEN",
        UpdateComparison.SameDate => "même date",
        UpdateComparison.MissingDriver => "pilote manquant",
        _ => "inconnue",
    };

    public static string? Text(this DateOnly? date) => date?.ToString("yyyy-MM-dd");
}

/// <summary>Contenu du fichier produit par --export.</summary>
public sealed record ExportReport(
    DateTimeOffset GeneratedAt,
    string OsVersion,
    IReadOnlyList<DriverInfo> Drivers,
    IReadOnlyList<UpdateInfo>? AvailableUpdates)
{
    public static void Save(string path, IReadOnlyList<DriverInfo> drivers, IReadOnlyList<UpdateInfo>? updates)
    {
        var report = new ExportReport(DateTimeOffset.Now, Environment.OSVersion.VersionString, drivers, updates);
        using var stream = File.Create(path);
        JsonSerializer.Serialize(stream, report, ReportJsonContext.Readable.ExportReport);
    }
}

/// <summary>Sérialisation générée à la compilation : aucune réflexion, donc compatible trimming.</summary>
[JsonSourceGenerationOptions(UseStringEnumConverter = true)]
[JsonSerializable(typeof(ExportReport))]
internal sealed partial class ReportJsonContext : JsonSerializerContext
{
    /// <summary>JSON indenté où « é » et « &amp; » restent lisibles (fichier local, jamais inséré dans du HTML).</summary>
    public static ReportJsonContext Readable { get; } = new(new JsonSerializerOptions
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    });
}
