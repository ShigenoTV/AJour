using System.Runtime.InteropServices;

namespace AJour;

public sealed record InstallProgress(int Step, int Total, string Message);

public enum OutcomeKind
{
    /// <summary>Le traitement est allé au bout ; voir le résultat de chaque pilote.</summary>
    Completed,
    /// <summary>Windows n'était pas prêt (redémarrage en attente, autre installation).</summary>
    Blocked,
    /// <summary>Point de restauration impossible : rien n'a été installé.</summary>
    RestorePointFailed,
}

public sealed record InstallOutcome(OutcomeKind Kind, string? Message, IReadOnlyList<InstallResult> Results)
{
    public bool RebootRequired => Results.Any(r => r.Status == InstallStatus.RebootRequired);
}

/// <summary>Ce dont une interface a besoin. Permet aussi de brancher un service factice.</summary>
public interface IUpdateService : IDisposable
{
    IReadOnlyList<DriverInfo> Scan();
    /// <summary>Carte mère et processeur, lus par <see cref="Scan"/>.</summary>
    PcInfo? Pc { get; }
    IReadOnlyList<UpdateInfo> Check();
    /// <summary>Sources qui n'ont pas répondu lors du dernier <see cref="Check"/>.</summary>
    IReadOnlyList<string> Warnings { get; }
    InstallOutcome Install(IReadOnlyCollection<string> updateIds, bool acceptEula, bool restorePoint, Action<InstallProgress>? progress);
}

/// <summary>
/// Enchaîne les 4 modules. Partagé par la ligne de commande et l'interface graphique, pour que
/// les garde-fous soient identiques. À utiliser depuis un seul thread STA (objets COM).
/// </summary>
public sealed class UpdateService(SafetyManager safety) : IUpdateService
{
    private IReadOnlyList<DriverInfo>? _drivers;
    private IReadOnlyList<AvailableUpdate> _available = [];
    private UpdateChecker? _checker;
    private readonly NvidiaSource _nvidia = new(safety);
    private UpdateInfo? _nvidiaUpdate;
    private readonly List<string> _warnings = [];

    public PcInfo? Pc { get; private set; }
    public IReadOnlyList<string> Warnings => _warnings;

    public IReadOnlyList<DriverInfo> Scan()
    {
        try
        {
            using var services = Wmi.Connect(@"root\cimv2");
            Pc = PcInfo.Read(services);
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException)
        {
            safety.Log($"Carte mère et processeur illisibles : {ex.Message}", LogLevel.Warning);
        }
        return _drivers = new DriverScanner(safety).Scan();
    }

    public IReadOnlyList<UpdateInfo> Check()
    {
        var drivers = _drivers ?? Scan();
        _available = [];
        _warnings.Clear();
        _nvidiaUpdate = CheckNvidia(drivers);
        _checker?.Dispose();
        _checker = new UpdateChecker(safety);
        _available = _checker.Search(drivers);
        // Pour une même carte graphique, le pilote de NVIDIA est plus récent que celui de Windows Update.
        if (_nvidiaUpdate is { } nvidia)
            _available = [.. _available.Where(u => !string.Equals(u.Info.InstalledDeviceId, nvidia.InstalledDeviceId, StringComparison.OrdinalIgnoreCase))];
        return [.. _available.Select(u => u.Info), .. _nvidiaUpdate is null ? Array.Empty<UpdateInfo>() : [_nvidiaUpdate]];
    }

    /// <summary>Une panne chez NVIDIA ne doit pas priver l'utilisateur de Windows Update.</summary>
    private UpdateInfo? CheckNvidia(IReadOnlyList<DriverInfo> drivers)
    {
        try { return _nvidia.Check(drivers); }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or InvalidOperationException)
        {
            string warning = $"Recherche chez NVIDIA impossible : {ex.Message}";
            safety.Log(warning, LogLevel.Warning);
            _warnings.Add(warning);
            return null;
        }
    }

    /// <summary>Raison pour laquelle une mise à jour ne sera pas installée, ou null.</summary>
    public static string? SkipReason(UpdateInfo update, bool acceptEula) =>
        // L'installation est silencieuse : un pilote qui ouvrirait une fenêtre est laissé à Windows Update.
        update.CanRequestUserInput ? "peut demander une saisie, à installer depuis les Paramètres Windows"
        : !update.EulaAccepted && !acceptEula ? "contrat de licence à accepter"
        : null;

    public InstallOutcome Install(
        IReadOnlyCollection<string> updateIds, bool acceptEula, bool restorePoint, Action<InstallProgress>? progress)
    {
        if (_checker is null) throw new InvalidOperationException("lancez d'abord une recherche");
        if (!SafetyManager.IsElevated) return new(OutcomeKind.Blocked, "droits administrateur requis", []);
        if (DriverInstaller.GetBlocker(_checker) is { } blocker)
        {
            safety.Log($"Installation impossible : {blocker}.", LogLevel.Error);
            return new(OutcomeKind.Blocked, blocker, []);
        }

        var installer = new DriverInstaller(safety);
        var results = new List<InstallResult>();
        var candidates = new List<AvailableUpdate>();
        foreach (var update in _available.Where(u => updateIds.Contains(u.Info.UpdateId)))
        {
            if (SkipReason(update.Info, acceptEula) is { } reason)
            {
                safety.Log($"{update.Info.Title} : ignoré, {reason}", LogLevel.Warning);
                results.Add(new InstallResult(update.Info.Title, InstallStatus.Failed, reason));
            }
            else candidates.Add(update);
        }

        var nvidia = _nvidiaUpdate is { } offer && updateIds.Contains(offer.UpdateId) ? offer : null;
        // Étapes : un téléchargement et une installation par pilote, plus le point de restauration.
        int step = 0, total = (candidates.Count + (nvidia is null ? 0 : 1)) * 2 + 1;
        void Report(string message) => progress?.Invoke(new InstallProgress(step++, total, message));

        // 1. Tout télécharger et contrôler, avant de toucher au système.
        var ready = new List<AvailableUpdate>();
        foreach (var update in candidates)
        {
            Report($"Téléchargement : {update.Info.Title}");
            if (installer.Download(_checker, update) is { } failure) results.Add(failure);
            else ready.Add(update);
        }

        string? staging = null, installerPath = null;
        try
        {
            if (nvidia is not null)
            {
                Report($"Téléchargement : {nvidia.Title}");
                try
                {
                    staging = SafetyManager.CreateStagingFolder();
                    installerPath = _nvidia.Download(staging, percent =>
                        progress?.Invoke(new InstallProgress(step - 1, total, $"Téléchargement : {nvidia.Title}, {percent} %")));
                }
                catch (Exception ex) when (IsNvidiaFailure(ex)) { results.Add(FailNvidia(nvidia, ex)); }
            }

            // 2. Point de restauration, puis 3. installation un par un.
            if (ready.Count > 0 || installerPath is not null)
            {
                Report("Création du point de restauration");
                if (TryRestorePoint(safety, restorePoint) is { } error)
                    return new(OutcomeKind.RestorePointFailed, error, results);
                foreach (var update in ready)
                {
                    Report($"Installation : {update.Info.Title}");
                    results.Add(installer.Install(_checker, update));
                }
                // En dernier : l'utilisateur doit répondre à la fenêtre de NVIDIA.
                if (installerPath is not null)
                {
                    Report("Suivez les étapes dans la fenêtre de NVIDIA");
                    try { results.Add(_nvidia.Install(nvidia!, installerPath)); }
                    catch (Exception ex) when (IsNvidiaFailure(ex)) { results.Add(FailNvidia(nvidia!, ex)); }
                }
            }
            return new(OutcomeKind.Completed, null, results);
        }
        finally { if (staging is not null) safety.DeleteStagingFolder(staging); }
    }

    private static bool IsNvidiaFailure(Exception ex) => ex is HttpRequestException or OperationCanceledException
        or InvalidOperationException or IOException or UnauthorizedAccessException or COMException
        or System.ComponentModel.Win32Exception or System.Security.Cryptography.CryptographicException;

    private InstallResult FailNvidia(UpdateInfo update, Exception ex)
    {
        safety.Log($"{update.Title} : {ex.Message}", LogLevel.Error);
        return new InstallResult(update.Title, InstallStatus.Failed, ex.Message, update.UpdateId);
    }

    /// <summary>Renvoie null si l'installation peut continuer, sinon la raison de l'échec.</summary>
    public static string? TryRestorePoint(SafetyManager safety, bool wanted)
    {
        if (!wanted)
        {
            safety.Log("Aucun point de restauration, à votre demande.", LogLevel.Warning);
            return null;
        }
        try
        {
            safety.CreateRestorePoint($"AJour {DateTime.Now:yyyy-MM-dd HH:mm}");
            return null;
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or IOException
                                      or UnauthorizedAccessException or System.Security.SecurityException)
        {
            safety.Log($"Point de restauration impossible : {ex.Message}. Rien n'a été installé.", LogLevel.Error);
            return ex.Message;
        }
    }

    public void Dispose()
    {
        _available = [];
        _checker?.Dispose();
    }
}
