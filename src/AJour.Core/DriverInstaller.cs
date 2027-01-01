using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace AJour;

public enum InstallStatus { Success, RebootRequired, NothingToDo, Failed }

/// <param name="Id">Identifiant de la mise à jour, pour la retrouver dans la liste.</param>
public sealed record InstallResult(string Name, InstallStatus Status, string Message, string? Id = null);

/// <summary>
/// Module 4 : téléchargement, contrôle d'intégrité et installation.
///
/// Deux voies :
///  - Windows Update : téléchargement et installation par l'agent Windows Update ;
///  - paquet local (.zip ou .cab) : SHA-256 attendu obligatoire, puis installation par pnputil.
///
/// La signature numérique est toujours contrôlée par Windows ; aucune option ne la contourne.
/// </summary>
public sealed partial class DriverInstaller(SafetyManager safety)
{
    private const int WuNotDownloaded = unchecked((int)0x80246008);

    // ---- Voie 1 : Windows Update ---------------------------------------------------------

    /// <summary>Télécharge une mise à jour, puis journalise le SHA-256 de ses fichiers.</summary>
    /// <returns>null si tout va bien, sinon le résultat d'échec.</returns>
    internal InstallResult? Download(UpdateChecker checker, AvailableUpdate update)
    {
        string title = update.Info.Title;
        try
        {
            safety.Log($"Téléchargement : {title}");
            // L'accord de l'utilisateur a été vérifié en amont (UpdateService.SkipReason).
            if (!update.Info.EulaAccepted) update.Native.Call("AcceptEula");
            using var updates = Single(update);
            using var downloader = checker.Session.CallObject("CreateUpdateDownloader");
            downloader.Set("Updates", updates);
            using var result = downloader.CallObject("Download");
            int code = result.Call("ResultCode") as int? ?? 0;
            if (code != 2)
            {
                using var detail = result.CallObject("GetUpdateResult", 0);
                return Fail(title, $"téléchargement : {ResultText(code)}, {UpdateChecker.DescribeError(HResultOf(detail))}");
            }
            return RecordHashes(update) ? null : Fail(title, "un fichier téléchargé est corrompu");
        }
        catch (Exception ex) when (IsExpected(ex))
        {
            return Fail(title, $"téléchargement : {ex.Message}");
        }
    }

    internal InstallResult Install(UpdateChecker checker, AvailableUpdate update)
    {
        string title = update.Info.Title;
        try
        {
            safety.Log($"Installation : {title}");
            using var updates = Single(update);
            using var installer = checker.Session.CallObject("CreateUpdateInstaller");
            installer.Set("Updates", updates);
            using var result = installer.CallObject("Install");
            using var detail = result.CallObject("GetUpdateResult", 0);

            int code = detail.Call("ResultCode") as int? ?? 0;
            if (code is not (2 or 3))
                return Fail(title, $"installation : {ResultText(code)}, {UpdateChecker.DescribeError(HResultOf(detail))}");

            string message = code == 3 ? "installé avec des avertissements" : "installé";
            bool reboot = detail.Call("RebootRequired") as bool? ?? false;
            safety.Log($"{title} : {message}{(reboot ? ", redémarrage requis" : "")}");
            return new InstallResult(title, reboot ? InstallStatus.RebootRequired : InstallStatus.Success, message);
        }
        catch (Exception ex) when (IsExpected(ex))
        {
            return Fail(title, $"installation : {ex.Message}");
        }
    }

    /// <summary>Indique pourquoi une installation est impossible maintenant, ou null si la voie est libre.</summary>
    internal static string? GetBlocker(UpdateChecker checker)
    {
        using var installer = checker.Session.CallObject("CreateUpdateInstaller");
        if (installer.Call("IsBusy") is true) return "une autre installation Windows Update est en cours";
        if (installer.Call("RebootRequiredBeforeInstallation") is true) return "Windows doit d'abord redémarrer pour terminer une installation précédente";
        return null;
    }

    private static ComObject Single(AvailableUpdate update)
    {
        var updates = ComObject.Create("Microsoft.Update.UpdateColl");
        updates.Call("Add", update.Native);
        return updates;
    }

    /// <summary>
    /// Copie les fichiers depuis le cache Windows Update et journalise leur SHA-256.
    /// L'API ne publie pas de SHA-256 de référence : la comparaison est faite par l'agent Windows
    /// Update lui-même, qui signale tout écart. Les empreintes journalisées servent de trace.
    /// </summary>
    /// <returns>false si l'agent signale une empreinte incorrecte.</returns>
    private bool RecordHashes(AvailableUpdate update)
    {
        string folder = SafetyManager.CreateStagingFolder();
        try
        {
            CopyFromCache(update.Native, folder);
            int count = 0;
            foreach (string file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
            {
                safety.LogToFile($"SHA-256 {ComputeSha256(file)}  {Path.GetFileName(file)}");
                count++;
            }
            if (count > 0) safety.Log($"Intégrité validée par Windows Update, SHA-256 de {count} fichier(s) journalisé(s).");
            else safety.Log("Aucun fichier à journaliser ; Windows Update contrôlera le paquet à l'installation.", LogLevel.Warning);
            return true;
        }
        catch (COMException ex) when (unchecked((uint)ex.HResult) == 0x80246002) // WU_E_DM_INCORRECTFILEHASH
        {
            return false;
        }
        catch (COMException ex)
        {
            safety.Log($"SHA-256 non journalisés ({UpdateChecker.DescribeError(ex.HResult)}) ; Windows Update contrôlera le paquet à l'installation.", LogLevel.Warning);
            return true;
        }
        finally { safety.DeleteStagingFolder(folder); }
    }

    private static void CopyFromCache(ComObject update, string folder)
    {
        // Une mise à jour groupée se copie élément par élément.
        using var bundled = update.TryGet("BundledUpdates") as ComObject;
        if (bundled?.TryGet("Count") is int and > 0)
        {
            foreach (var child in bundled.Items())
            {
                try { child.Call("CopyFromCache", folder, false); }
                catch (COMException ex) when (ex.HResult == WuNotDownloaded) { /* Élément non requis sur ce PC */ }
            }
            return;
        }
        update.Call("CopyFromCache", folder, false);
    }

    // ---- Voie 2 : paquet local (.zip / .cab) ---------------------------------------------

    /// <summary>
    /// Vérifie le SHA-256 du paquet puis l'extrait dans <paramref name="staging"/>.
    /// Renvoie les fichiers INF trouvés. Lève une exception au moindre doute.
    /// </summary>
    public IReadOnlyList<string> PreparePackage(string package, string expectedSha256, string staging)
    {
        string extension = Path.GetExtension(package).ToLowerInvariant();
        if (extension is not (".zip" or ".cab"))
            throw new InvalidOperationException("seuls les paquets .zip et .cab sont acceptés");

        // On contrôle et on extrait NOTRE copie, que personne d'autre ne peut modifier.
        string copy = Path.Combine(staging, "paquet" + extension);
        File.Copy(package, copy);
        string actual = ComputeSha256(copy);
        if (!actual.Equals(expectedSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"SHA-256 incorrect. Attendu : {expectedSha256.ToLowerInvariant()}. Obtenu : {actual}");
        safety.Log($"SHA-256 conforme : {actual}");

        string content = Directory.CreateDirectory(Path.Combine(staging, "contenu")).FullName;
        if (extension == ".zip")
        {
            ZipFile.ExtractToDirectory(copy, content); // Refuse les chemins sortant du dossier
        }
        else
        {
            var (code, output) = Run("expand.exe", copy, "-F:*", content);
            if (code != 0) throw new InvalidOperationException($"extraction du .cab impossible (code {code}) : {output}");
        }

        string[] infs = Directory.GetFiles(content, "*.inf", SearchOption.AllDirectories);
        if (infs.Length == 0) throw new InvalidOperationException("le paquet ne contient aucun fichier .inf");
        foreach (string inf in infs)
        {
            // Contrôle rapide pour un message clair ; Windows vérifie ensuite la signature elle-même.
            if (!DeclaresCatalog(File.ReadAllText(inf)))
                throw new InvalidOperationException($"{Path.GetFileName(inf)} ne déclare aucun catalogue de signature (.cat)");
        }
        return infs;
    }

    /// <summary>Installe les INF d'un paquet déjà vérifié. pnputil refuse les pilotes non signés.</summary>
    public InstallResult InstallInf(string inf)
    {
        string name = Path.GetFileName(inf);
        try
        {
            safety.Log($"Installation avec pnputil : {name}");
            var (code, output) = Run("pnputil.exe", "/add-driver", inf, "/install");
            safety.LogToFile($"pnputil, code {code} :{Environment.NewLine}{output}");
            var (status, message) = InterpretPnpUtil(code);
            if (status == InstallStatus.Failed) return Fail(name, $"{message}. {output}");
            safety.Log($"{name} : {message}");
            return new InstallResult(name, status, message);
        }
        catch (Exception ex) when (IsExpected(ex))
        {
            return Fail(name, ex.Message);
        }
    }

    /// <summary>Codes documentés par Microsoft (page « PnPUtil return values »).</summary>
    internal static (InstallStatus Status, string Message) InterpretPnpUtil(int code) => code switch
    {
        0 => (InstallStatus.Success, "installé"),
        259 => (InstallStatus.NothingToDo, "aucun périphérique concerné, ou pilote déjà aussi récent"),
        3010 => (InstallStatus.RebootRequired, "installé, redémarrage requis"),
        1641 => (InstallStatus.RebootRequired, "installé, redémarrage en cours"),
        _ => (InstallStatus.Failed, $"pnputil a échoué (code {code})"),
    };

    internal static bool DeclaresCatalog(string inf) => CatalogRegex().IsMatch(inf);

    [GeneratedRegex(@"^\s*CatalogFile(\.\w+)*[ \t]*=[ \t]*[^\s;]", RegexOptions.Multiline | RegexOptions.IgnoreCase)]
    private static partial Regex CatalogRegex();

    // ---- Outils --------------------------------------------------------------------------

    internal static string ComputeSha256(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    /// <summary>Lance un outil Windows depuis System32 (chemin complet : aucun détournement par le PATH).</summary>
    internal static (int Code, string Output) Run(string tool, params string[] args)
    {
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, tool))
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (string arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start) ?? throw new InvalidOperationException($"{tool} n'a pas démarré");
        // Lecture simultanée des deux flux, sinon l'outil peut se bloquer sur un tampon plein.
        var error = process.StandardError.ReadToEndAsync();
        string output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, (output + error.Result).Trim());
    }

    private InstallResult Fail(string name, string message)
    {
        safety.Log($"{name} : {message}", LogLevel.Error);
        return new InstallResult(name, InstallStatus.Failed, message);
    }

    private static int HResultOf(ComObject result) => result.Call("HResult") as int? ?? 0;

    private static bool IsExpected(Exception ex) => ex is COMException or InvalidOperationException
        or IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception;

    private static string ResultText(int code) => code switch
    {
        0 => "non démarré",
        1 => "en cours",
        3 => "terminé avec des erreurs",
        4 => "échec",
        5 => "interrompu",
        _ => $"code {code}",
    };
}
