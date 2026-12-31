using System.Runtime.InteropServices;
using System.Security.AccessControl;
using Microsoft.Win32;

namespace AJour;

public enum LogLevel { Info, Warning, Error }

/// <summary>
/// Module 3 : garde-fous. Élévation, point de restauration, dossier de travail protégé, journal.
/// </summary>
public sealed class SafetyManager : IDisposable
{
    private const string RestoreKey = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\SystemRestore";
    private const string FrequencyValue = "SystemRestorePointCreationFrequency";

    private readonly StreamWriter? _writer;

    /// <summary>Appelé pour chaque ligne journalisée (console aujourd'hui, fenêtre WPF demain).</summary>
    public event Action<LogLevel, string>? Logged;

    public string? LogPath { get; }

    /// <summary>Raison pour laquelle le journal n'a pas pu être créé, sinon null.</summary>
    public string? LogError { get; }

    public SafetyManager()
    {
        try
        {
            string folder = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "AJour");
            // Administrateurs et SYSTEM : contrôle total. Utilisateurs : lecture seule.
            if (IsElevated) CreateProtectedFolder(folder, usersCanRead: true);
            else folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AJour");

            folder = Path.Combine(folder, "logs");
            Directory.CreateDirectory(folder);
            string path = Path.Combine(folder, $"{DateTime.Now:yyyyMMdd-HHmmss}-{Environment.ProcessId}.log");
            _writer = new StreamWriter(path) { AutoFlush = true };
            LogPath = path;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LogError = ex.Message;
        }
    }

    public static bool IsElevated => Environment.IsPrivilegedProcess;

    public void Log(string message, LogLevel level = LogLevel.Info)
    {
        LogToFile(message, level);
        Logged?.Invoke(level, message);
    }

    /// <summary>Détails utiles au diagnostic, mais trop verbeux pour l'écran.</summary>
    public void LogToFile(string message, LogLevel level = LogLevel.Info) =>
        _writer?.WriteLine($"{DateTimeOffset.Now:yyyy-MM-ddTHH:mm:sszzz} [{level}] {message}");

    /// <summary>
    /// Crée un point de restauration et vérifie qu'il existe réellement.
    /// Lève une exception en cas d'échec : l'appelant ne doit alors rien installer.
    /// </summary>
    public void CreateRestorePoint(string description)
    {
        Log("Création du point de restauration système...");
        using var services = Wmi.Connect(@"root\default");
        long before = LastRestorePoint(services);

        // Windows ignore silencieusement la demande si un point date de moins de 24 h, tout en
        // répondant « succès ». La valeur de registre documentée par Microsoft lève cette limite ;
        // on remet l'état d'origine juste après.
        using var key = Registry.LocalMachine.CreateSubKey(RestoreKey);
        object? previous = key.GetValue(FrequencyValue);
        int code;
        try
        {
            key.SetValue(FrequencyValue, 0, RegistryValueKind.DWord);
            using var restore = services.CallObject("Get", "SystemRestore");
            // 10 = DEVICE_DRIVER_INSTALL, 100 = BEGIN_SYSTEM_CHANGE
            code = Convert.ToInt32(restore.Call("CreateRestorePoint", description, 10, 100) ?? -1);
        }
        finally
        {
            if (previous is null) key.DeleteValue(FrequencyValue, throwOnMissingValue: false);
            else key.SetValue(FrequencyValue, previous, key.GetValueKind(FrequencyValue));
        }

        if (code == 1058)
            throw new InvalidOperationException("la Protection du système est désactivée (activez-la avec SystemPropertiesProtection.exe)");
        if (code != 0)
            throw new InvalidOperationException($"Windows a refusé le point de restauration (code {code})");

        long after = LastRestorePoint(services);
        if (after <= before)
            throw new InvalidOperationException("Windows a répondu « succès », mais aucun nouveau point de restauration n'existe");
        Log($"Point de restauration n° {after} créé : {description}");
    }

    private static long LastRestorePoint(ComObject services)
    {
        long last = 0;
        foreach (var point in Wmi.Query(services, "SELECT * FROM SystemRestore"))
            last = Math.Max(last, Convert.ToInt64(point.TryGet("SequenceNumber") ?? 0));
        return last;
    }

    /// <summary>
    /// Crée un dossier de travail que seuls les administrateurs peuvent modifier : un programme
    /// non élevé ne peut donc pas remplacer un fichier entre sa vérification et son installation.
    /// </summary>
    public static string CreateStagingFolder()
    {
        string path = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Temp", $"AJour-{Guid.NewGuid():N}");
        CreateProtectedFolder(path, usersCanRead: false);
        return path;
    }

    public void DeleteStagingFolder(string path)
    {
        try { Directory.Delete(path, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log($"Dossier temporaire non supprimé ({path}) : {ex.Message}", LogLevel.Warning);
        }
    }

    private static void CreateProtectedFolder(string path, bool usersCanRead)
    {
        var info = new DirectoryInfo(path);
        if (info.Exists)
        {
            // Une jonction préparée par un tiers redirigerait nos écritures ailleurs.
            if (info.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new IOException($"{path} est un lien, et non un vrai dossier");
            return;
        }
        // BA = Administrateurs, SY = SYSTEM, BU = Utilisateurs ; P = aucun droit hérité du parent.
        var security = new DirectorySecurity();
        security.SetSecurityDescriptorSddlForm(
            "O:BAD:P(A;OICI;FA;;;BA)(A;OICI;FA;;;SY)" + (usersCanRead ? "(A;OICI;FRFX;;;BU)" : ""));
        info.Create(security);
    }

    public void Dispose() => _writer?.Dispose();
}
