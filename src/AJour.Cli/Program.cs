using System.Runtime.InteropServices;
using System.Text;

namespace AJour;

internal static partial class Program
{
    private const int Ok = 0, Error = 1, BadArguments = 2, NotElevated = 3, PartialFailure = 4,
                      RestorePointFailed = 5, Cancelled = 6, RebootRequired = 3010;

    /// <summary>Vrai pendant une installation : Ctrl+C ne doit pas l'interrompre à mi-chemin.</summary>
    private static volatile bool s_critical;

    [STAThread] // Modèle de thread attendu par les composants COM de script
    private static int Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        Console.CancelKeyPress += (_, e) =>
        {
            if (!s_critical) return;
            e.Cancel = true;
            Console.WriteLine("Installation en cours : interruption refusée pour ne pas laisser une installation à moitié faite.");
        };

        int code = Run(args);
        PauseIfOwnWindow();
        return code;
    }

    private static int Run(string[] args)
    {
        Options options;
        try { options = Options.Parse(args); }
        catch (ArgumentException ex)
        {
            Console.Error.WriteLine($"Erreur : {ex.Message}. Utilisez --help pour l'aide.");
            return BadArguments;
        }
        if (options.Command == "help")
        {
            Console.WriteLine(Options.Help);
            return Ok;
        }

        using var safety = new SafetyManager();
        safety.Logged += WriteLog;
        if (safety.LogError is { } reason) WriteLog(LogLevel.Warning, $"Journal indisponible : {reason}");
        safety.LogToFile($"Commande : {string.Join(' ', args)}");

        int code;
        try
        {
            code = options.Command switch
            {
                "scan" => Scan(options, safety),
                "check" => Check(options, safety),
                "install" => Install(options, safety),
                "apps" => Apps(options, safety),
                "apps-install" => InstallApps(options, safety),
                _ => InstallPackage(options, safety),
            };
        }
        catch (Exception ex)
        {
            // Dernier filet : jamais d'arrêt silencieux, le détail complet va dans le journal.
            safety.Log(ex.Message, LogLevel.Error);
            safety.LogToFile(ex.ToString(), LogLevel.Error);
            code = ex is ArgumentException ? BadArguments : Error;
        }
        safety.LogToFile($"Code de sortie : {code}");
        if (safety.LogPath is { } path) Console.WriteLine($"Journal : {path}");
        return code;
    }

    // ---- Commandes -----------------------------------------------------------------------

    private static int Scan(Options options, SafetyManager safety)
    {
        using var service = new UpdateService(safety);
        var drivers = service.Scan();
        PrintDrivers(drivers);
        Export(options, safety, drivers, null);
        return Ok;
    }

    private static int Check(Options options, SafetyManager safety)
    {
        using var service = new UpdateService(safety);
        var drivers = service.Scan();
        var updates = service.Check();
        PrintUpdates(updates);
        Export(options, safety, drivers, updates);
        return Ok;
    }

    private static int Install(Options options, SafetyManager safety)
    {
        if (options.Apply && !RequireElevation(safety)) return NotElevated;

        using var service = new UpdateService(safety);
        var selected = options.Select(service.Check());
        PrintUpdates(selected);
        if (selected.Count == 0) return Ok;

        if (!options.Apply)
        {
            Console.WriteLine();
            Console.WriteLine($"SIMULATION : {selected.Count} mise(s) à jour seraient téléchargées et installées. Rien n'a été modifié.");
            Console.WriteLine("Pour installer : install --id <ID> --apply   (ou --all --apply)");
            return Ok;
        }

        int count = selected.Count(u => UpdateService.SkipReason(u, options.AcceptEula) is null);
        if (count > 0 && !Confirm(options, $"Installer {count} pilote(s) ?")) return Cancelled;

        s_critical = true;
        try
        {
            var outcome = service.Install(
                [.. selected.Select(u => u.UpdateId)], options.AcceptEula, !options.NoRestorePoint, null);
            return ExitCode(outcome);
        }
        finally { s_critical = false; }
    }

    private static int Apps(Options options, SafetyManager safety)
    {
        var updates = new SoftwareService(safety).CheckAsync().GetAwaiter().GetResult();
        PrintApps(updates);
        Export(options, safety, [], null, updates);
        return Ok;
    }

    private static int InstallApps(Options options, SafetyManager safety)
    {
        if (options.Apply && !RequireElevation(safety)) return NotElevated;

        var service = new SoftwareService(safety);
        var selected = options.Select(service.CheckAsync().GetAwaiter().GetResult());
        PrintApps(selected);
        if (selected.Count == 0) return Ok;
        if (!options.Apply)
        {
            Console.WriteLine();
            Console.WriteLine($"SIMULATION : {selected.Count} logiciel(s) seraient mis à jour. Rien n'a été modifié.");
            Console.WriteLine("Pour installer : apps-install --id <ID> --apply   (ou --all --apply)");
            return Ok;
        }
        if (!Confirm(options, $"Mettre à jour {selected.Count} logiciel(s) ?")) return Cancelled;

        s_critical = true;
        try
        {
            return ExitCode(service.InstallAsync(
                [.. selected.Select(u => u.Id)], options.AcceptEula, !options.NoRestorePoint, null).GetAwaiter().GetResult());
        }
        finally { s_critical = false; }
    }

    private static int ExitCode(InstallOutcome outcome) => outcome.Kind switch
    {
        OutcomeKind.Blocked => Error,
        OutcomeKind.RestorePointFailed => RestorePointFailed,
        _ => Summarize(outcome.Results),
    };

    private static int InstallPackage(Options options, SafetyManager safety)
    {
        // Même en simulation : le dossier de travail protégé exige les droits administrateur.
        if (!RequireElevation(safety)) return NotElevated;

        var installer = new DriverInstaller(safety);
        string staging = SafetyManager.CreateStagingFolder();
        try
        {
            var infs = installer.PreparePackage(Path.GetFullPath(options.PackagePath!), options.Sha256!, staging);
            Console.WriteLine($"Pilotes du paquet : {string.Join(", ", infs.Select(Path.GetFileName))}");
            if (!options.Apply)
            {
                Console.WriteLine("SIMULATION : paquet vérifié, rien n'a été installé. Ajoutez --apply pour installer.");
                return Ok;
            }
            if (!Confirm(options, $"Installer {infs.Count} pilote(s) ?")) return Cancelled;

            s_critical = true;
            if (UpdateService.TryRestorePoint(safety, !options.NoRestorePoint) is not null) return RestorePointFailed;
            return Summarize([.. infs.Select(installer.InstallInf)]);
        }
        finally
        {
            s_critical = false;
            safety.DeleteStagingFolder(staging);
        }
    }

    // ---- Garde-fous ----------------------------------------------------------------------

    private static bool RequireElevation(SafetyManager safety)
    {
        if (SafetyManager.IsElevated) return true;
        safety.Log("Droits administrateur requis pour cette commande.", LogLevel.Error);
        return false;
    }

    private static bool Confirm(Options options, string question)
    {
        if (options.Yes) return true;
        Console.Write($"{question} Tapez OUI pour continuer : ");
        if (string.Equals(Console.ReadLine()?.Trim(), "OUI", StringComparison.OrdinalIgnoreCase)) return true;
        Console.WriteLine("Annulé, rien n'a été installé.");
        return false;
    }

    // ---- Affichage -----------------------------------------------------------------------

    private static void PrintDrivers(IReadOnlyList<DriverInfo> drivers)
    {
        Console.WriteLine();
        ConsoleTable.Write(
            ["Périphérique", "Classe", "Fournisseur", "Version", "Date", "Signé", "État", "Hardware ID"],
            drivers.Select(d => new[]
            {
                d.Name, d.DeviceClass, d.Provider, d.Version, d.Date.Text(),
                d.IsSigned switch { true => "oui", false => "NON", null => "?" },
                d.Status, d.HardwareIds.FirstOrDefault(),
            }));
        Console.WriteLine();
    }

    private static void PrintUpdates(IReadOnlyList<UpdateInfo> updates)
    {
        Console.WriteLine();
        if (updates.Count == 0)
        {
            Console.WriteLine("Aucune mise à jour de pilote à installer.");
            return;
        }
        ConsoleTable.Write(
            ["ID", "Mise à jour", "Périphérique", "Installé", "Proposé", "Comparaison", "Taille max"],
            updates.Select(u => new[]
            {
                u.UpdateId[..Math.Min(8, u.UpdateId.Length)], u.Title, u.InstalledDevice,
                $"{u.InstalledVersion ?? "?"} ({u.InstalledDate.Text() ?? "?"})",
                $"{u.VersionFromTitle ?? "?"} ({u.Date.Text() ?? "?"})",
                u.Comparison.Text(),
                u.MaxSizeBytes is { } size ? $"{size / 1048576.0:0.0} Mo" : null,
            }));
    }

    private static void PrintApps(IReadOnlyList<SoftwareUpdate> updates)
    {
        Console.WriteLine();
        if (updates.Count == 0)
        {
            Console.WriteLine("Aucune mise à jour de logiciel proposée par winget.");
            return;
        }
        ConsoleTable.Write(
            ["ID", "Logiciel", "Éditeur", "Installé", "Proposé"],
            updates.Select(u => new[] { u.Id, u.Name, u.Publisher, u.InstalledVersion ?? "inconnue", u.AvailableVersion }));
    }

    private static int Summarize(IReadOnlyList<InstallResult> results)
    {
        Console.WriteLine();
        ConsoleTable.Write(["Élément", "Résultat", "Détail"], results.Select(r => new[]
        {
            r.Name,
            r.Status switch
            {
                InstallStatus.Success => "OK",
                InstallStatus.RebootRequired => "OK, à redémarrer",
                InstallStatus.NothingToDo => "Rien à faire",
                _ => "NON INSTALLÉ",
            },
            r.Message,
        }));
        bool reboot = results.Any(r => r.Status == InstallStatus.RebootRequired);
        if (reboot) Console.WriteLine("Redémarrez Windows pour terminer l'installation (aucun redémarrage automatique).");
        if (results.Any(r => r.Status == InstallStatus.Failed)) return PartialFailure;
        return reboot ? RebootRequired : Ok;
    }

    private static void Export(Options options, SafetyManager safety, IReadOnlyList<DriverInfo> drivers, IReadOnlyList<UpdateInfo>? updates,
        IReadOnlyList<SoftwareUpdate>? software = null)
    {
        if (options.ExportPath is null) return;
        string path = Path.GetFullPath(options.ExportPath);
        ExportReport.Save(path, drivers, updates, software);
        safety.Log($"Export JSON : {path}");
    }

    private static void WriteLog(LogLevel level, string message)
    {
        if (level == LogLevel.Info) { Console.WriteLine(message); return; }
        Console.ForegroundColor = level == LogLevel.Error ? ConsoleColor.Red : ConsoleColor.Yellow;
        Console.Error.WriteLine($"{(level == LogLevel.Error ? "ERREUR" : "ATTENTION")} : {message}");
        Console.ResetColor();
    }

    /// <summary>
    /// Lancé par double-clic ou depuis un terminal non élevé, le programme s'ouvre dans sa propre
    /// fenêtre, qui se fermerait aussitôt : on attend alors une touche.
    /// </summary>
    private static void PauseIfOwnWindow()
    {
        if (Console.IsInputRedirected || Console.IsOutputRedirected) return;
        if (GetConsoleProcessList(new uint[2], 2) != 1) return;
        Console.WriteLine();
        Console.Write("Appuyez sur une touche pour fermer...");
        Console.ReadKey(intercept: true);
    }

    [LibraryImport("kernel32.dll")]
    private static partial uint GetConsoleProcessList([Out] uint[] processIds, uint count);
}
