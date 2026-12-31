using System.Text.Json;
using System.Text.Json.Serialization;

namespace AJour;

/// <summary>
/// Logiciels que l'utilisateur ne veut pas mettre à jour. Le fichier associe un identifiant winget
/// à la version ignorée, ou à « * » pour toutes les versions.
/// </summary>
public sealed class IgnoreList
{
    public const string AllVersions = "*";
    private readonly string _path;
    private readonly Dictionary<string, string> _entries = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Emplacement commun à l'interface et à la ligne de commande.</summary>
    public static string DefaultPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "AJour", "logiciels-ignores.json");

    public IgnoreList(string path, SafetyManager? safety = null)
    {
        _path = path;
        if (!File.Exists(path)) return;
        try
        {
            using var stream = File.OpenRead(path);
            foreach (var (id, version) in JsonSerializer.Deserialize(stream, IgnoreJsonContext.Default.DictionaryStringString) ?? [])
                _entries[id] = version;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            safety?.Log($"Liste des logiciels ignorés illisible ({path}) : {ex.Message}", LogLevel.Warning);
        }
    }

    public bool Contains(SoftwareUpdate update) =>
        _entries.TryGetValue(update.Id, out string? version) && (version == AllVersions || version == update.AvailableVersion);

    public bool IgnoresAllVersions(string id) => _entries.GetValueOrDefault(id) == AllVersions;

    /// <param name="version">La version à ignorer, ou <see cref="AllVersions"/>.</param>
    public void Add(string id, string version) => Change(entries => entries[id] = version);

    public void Remove(string id) => Change(entries => entries.Remove(id));

    /// <summary>La liste en mémoire ne change que si l'écriture a réussi.</summary>
    private void Change(Action<Dictionary<string, string>> change)
    {
        var updated = new Dictionary<string, string>(_entries, StringComparer.OrdinalIgnoreCase);
        change(updated);
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        string temporary = _path + ".tmp"; // Un arrêt en pleine écriture n'abîme pas la liste.
        File.WriteAllText(temporary, JsonSerializer.Serialize(updated, IgnoreJsonContext.Default.DictionaryStringString));
        File.Move(temporary, _path, overwrite: true);
        _entries.Clear();
        foreach (var (id, version) in updated) _entries[id] = version;
    }
}

[JsonSourceGenerationOptions(WriteIndented = true)]
[JsonSerializable(typeof(Dictionary<string, string>))]
internal sealed partial class IgnoreJsonContext : JsonSerializerContext;
