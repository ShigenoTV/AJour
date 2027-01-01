using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace AJour;

/// <summary>Une version d'AJour plus récente que celle qui tourne.</summary>
public sealed record AppRelease(Version Version, Uri Download, string Sha256);

/// <summary>Mise à jour de l'application elle-même. Permet aussi de brancher un service factice.</summary>
public interface ISelfUpdater
{
    Version Current { get; }
    /// <summary>La dernière version publiée si elle est plus récente, sinon null.</summary>
    AppRelease? Check();
    /// <summary>Télécharge, vérifie et lance la nouvelle version. L'application doit ensuite se fermer.</summary>
    void Start(AppRelease release, Action<int>? percent);
}

/// <summary>
/// Met AJour.exe à jour depuis les releases GitHub du projet.
/// </summary>
/// <remarks>
/// Un .exe en cours d'exécution ne peut pas être écrasé. La nouvelle version est donc lancée depuis
/// un dossier temporaire protégé ; elle attend la fermeture de l'ancienne, prend sa place, puis
/// redémarre depuis l'emplacement habituel. Tant que la copie n'est pas complète, l'ancien fichier
/// reste intact.
/// </remarks>
public sealed partial class SelfUpdater(SafetyManager safety) : ISelfUpdater
{
    private const string Repository = "ShigenoTV/AJour";
    private const string FileName = "AJour.exe";
    private const string ReplaceArgument = "--remplacer", CleanArgument = "--nettoyer";

    public Version Current { get; } = Normalize(typeof(SelfUpdater).Assembly.GetName().Version!);

    public AppRelease? Check()
    {
        using var http = Downloader.CreateClient(TimeSpan.FromSeconds(20));
        var latest = Parse(http.GetStringAsync($"https://api.github.com/repos/{Repository}/releases/latest").GetAwaiter().GetResult());
        safety.Log($"AJour {Current} ; dernière version publiée : {latest.Version}.");
        return latest.Version > Current ? latest : null;
    }

    internal static AppRelease Parse(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            var version = Normalize(Version.Parse(root.GetProperty("tag_name").GetString()!.TrimStart('v')));
            var asset = root.GetProperty("assets").EnumerateArray().First(a => a.GetProperty("name").GetString() == FileName);
            var url = new Uri(asset.GetProperty("browser_download_url").GetString()!);
            string digest = asset.GetProperty("digest").GetString() ?? "";
            if (!url.AbsoluteUri.StartsWith($"https://github.com/{Repository}/releases/download/", StringComparison.OrdinalIgnoreCase))
                throw new FormatException("adresse de téléchargement inattendue");
            if (!DigestRegex().IsMatch(digest)) throw new FormatException("empreinte SHA-256 absente");
            return new AppRelease(version, url, digest["sha256:".Length..]);
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or FormatException or ArgumentException
                                      or InvalidOperationException or NullReferenceException or OverflowException)
        {
            throw new InvalidOperationException($"réponse de GitHub inattendue ({ex.Message})", ex);
        }
    }

    [GeneratedRegex("^sha256:[0-9a-fA-F]{64}$")]
    private static partial Regex DigestRegex();

    private static Version Normalize(Version v) => new(v.Major, v.Minor, Math.Max(v.Build, 0));

    public void Start(AppRelease release, Action<int>? percent)
    {
        string target = Environment.ProcessPath!;
        string staging = SafetyManager.CreateStagingFolder();
        try
        {
            string path = Path.Combine(staging, FileName);
            safety.Log($"Téléchargement : {release.Download}");
            Downloader.Save(release.Download, path, percent);
            string actual = DriverInstaller.ComputeSha256(path);
            if (!actual.Equals(release.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"SHA-256 incorrect. Attendu : {release.Sha256}. Obtenu : {actual}");
            safety.Log($"SHA-256 conforme : {actual}");
            Launch(path, ReplaceArgument, target, Environment.ProcessId.ToString());
        }
        catch
        {
            safety.DeleteStagingFolder(staging);
            throw;
        }
    }

    /// <summary>
    /// À appeler au tout début du programme. Renvoie true si cette instance n'existait que pour
    /// remplacer l'ancienne version, et doit donc se fermer.
    /// </summary>
    /// <exception cref="IOException">L'ancienne version n'a pas pu être remplacée ; elle est intacte.</exception>
    public static bool HandleArguments(string[] args)
    {
        if (args is [ReplaceArgument, var target, var id])
        {
            string self = Environment.ProcessPath!;
            WaitForExit(int.Parse(id));
            Replace(self, target);
            UpdateInstalledVersion(target);
            Launch(target, CleanArgument, Path.GetDirectoryName(self)!, Environment.ProcessId.ToString());
            return true;
        }
        if (args is [CleanArgument, var folder, var previous] && IsStagingFolder(folder))
        {
            // Le fichier temporaire n'est effaçable qu'une fois l'instance précédente fermée.
            _ = Task.Run(() =>
            {
                WaitForExit(int.Parse(previous));
                Retry(() => { if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true); });
            });
        }
        return false;
    }

    /// <summary>Si AJour a été installé par AJour-Setup.exe, corrige la version affichée dans les Paramètres Windows.</summary>
    private static void UpdateInstalledVersion(string target)
    {
        try
        {
            // Même AppId que dans installeur/ajour.iss.
            using var hive = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var key = hive.OpenSubKey(
                @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\{7A1F0B62-5C0E-4B7E-9D1B-2F6C5A9E41D3}_is1", writable: true);
            if (key?.GetValue("InstallLocation") is not string folder
                || !string.Equals(Path.TrimEndingDirectorySeparator(folder), Path.GetDirectoryName(target), StringComparison.OrdinalIgnoreCase)) return;
            key.SetValue("DisplayVersion", Normalize(typeof(SelfUpdater).Assembly.GetName().Version!).ToString());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            // Affichage seulement : la mise à jour, elle, a réussi.
        }
    }

    /// <summary>Copie à côté puis renomme : la cible est soit l'ancienne version, soit la nouvelle, jamais un mélange.</summary>
    internal static void Replace(string source, string target)
    {
        string temporary = target + ".new";
        try
        {
            Retry(() => File.Copy(source, temporary, overwrite: true));
            Retry(() => File.Move(temporary, target, overwrite: true));
        }
        catch
        {
            File.Delete(temporary);
            throw;
        }
    }

    /// <summary>Un argument ne doit jamais permettre d'effacer autre chose que nos dossiers temporaires.</summary>
    internal static bool IsStagingFolder(string folder) =>
        string.Equals(Path.GetDirectoryName(folder), Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Temp"), StringComparison.OrdinalIgnoreCase)
        && StagingRegex().IsMatch(Path.GetFileName(folder));

    [GeneratedRegex("^AJour-[0-9a-f]{32}$")]
    private static partial Regex StagingRegex();

    private static void WaitForExit(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            process.WaitForExit(TimeSpan.FromSeconds(30));
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { /* Déjà fermé */ }
    }

    /// <summary>L'antivirus garde parfois un fichier ouvert quelques secondes.</summary>
    private static void Retry(Action action)
    {
        for (int attempt = 1; ; attempt++)
        {
            try { action(); return; }
            catch (Exception ex) when (attempt < 20 && (ex is IOException or UnauthorizedAccessException)) { Thread.Sleep(500); }
        }
    }

    private static void Launch(string program, params string[] args)
    {
        var start = new ProcessStartInfo(program) { UseShellExecute = false };
        foreach (string arg in args) start.ArgumentList.Add(arg);
        Process.Start(start)?.Dispose();
    }
}
