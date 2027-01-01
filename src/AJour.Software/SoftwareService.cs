using Microsoft.Management.Deployment;

namespace AJour;

/// <summary>
/// Recherche et installe les mises à jour de logiciels avec l'API officielle de winget.
/// Seul le catalogue « winget » de Microsoft est interrogé. winget compare lui-même le SHA-256 de
/// chaque installateur à celui du catalogue, et refuse tout écart ; rien ici ne contourne ce contrôle.
/// </summary>
public sealed class SoftwareService(SafetyManager safety) : ISoftwareService
{
    private readonly Dictionary<string, (SoftwareUpdate Info, CatalogPackage Package)> _found = new(StringComparer.OrdinalIgnoreCase);
    private PackageManager? _manager;

    public Task<IReadOnlyList<SoftwareUpdate>> CheckAsync() => Task.Run(async () =>
    {
        safety.Log("Recherche des mises à jour de logiciels (winget)...");
        _found.Clear();
        _manager = WingetFactory.CreateManager();

        // Logiciels installés, rapprochés du catalogue en ligne.
        var options = WingetFactory.CreateCatalogOptions();
        options.CompositeSearchBehavior = CompositeSearchBehavior.LocalCatalogs;
        options.Catalogs.Add(_manager.GetPredefinedPackageCatalog(PredefinedPackageCatalog.OpenWindowsCatalog));
        var connection = await _manager.CreateCompositePackageCatalog(options).ConnectAsync();
        if (connection.Status != ConnectResultStatus.Ok)
            throw new InvalidOperationException($"catalogue winget inaccessible, vérifiez la connexion ({connection.Status})");

        var result = await connection.PackageCatalog.FindPackagesAsync(WingetFactory.CreateFindOptions());
        if (result.Status != FindPackagesResultStatus.Ok)
            throw new InvalidOperationException($"la recherche winget a échoué ({result.Status})");

        int installed = result.Matches.Count;
        for (int i = 0; i < installed; i++)
        {
            var package = result.Matches[i].CatalogPackage;
            try
            {
                if (package.IsUpdateAvailable && Read(package) is { } info) _found[info.Id] = (info, package);
            }
            catch (Exception ex)
            {
                // Une entrée illisible ne doit pas masquer les autres.
                safety.Log($"Logiciel ignoré, car illisible : {ex.Message}", LogLevel.Warning);
            }
        }
        safety.Log($"{installed} logiciels installés, {_found.Count} mise(s) à jour proposée(s).");
        return (IReadOnlyList<SoftwareUpdate>)[.. _found.Values.Select(f => f.Info).OrderBy(i => i.Name, StringComparer.CurrentCultureIgnoreCase)];
    });

    private SoftwareUpdate? Read(CatalogPackage package)
    {
        var target = package.DefaultInstallVersion;
        if (target is null) return null;

        string? publisher = null, agreements = null;
        try
        {
            var metadata = target.GetCatalogPackageMetadata();
            publisher = metadata.Publisher;
            var lines = new List<string>();
            for (int i = 0; i < metadata.Agreements.Count; i++)
            {
                var agreement = metadata.Agreements[i];
                lines.AddRange(new[] { agreement.Label, agreement.Text, agreement.Url }.Where(t => !string.IsNullOrWhiteSpace(t)));
            }
            if (lines.Count > 0) agreements = string.Join("\n", lines);
        }
        catch (Exception ex)
        {
            safety.LogToFile($"Détails indisponibles pour {package.Id} : {ex.Message}", LogLevel.Warning);
        }

        string? current = package.InstalledVersion?.Version;
        return new SoftwareUpdate
        {
            Id = package.Id,
            Name = package.Name,
            Publisher = string.IsNullOrWhiteSpace(publisher) ? null : publisher,
            InstalledVersion = string.IsNullOrWhiteSpace(current) || current.Equals("Unknown", StringComparison.OrdinalIgnoreCase) ? null : current,
            AvailableVersion = target.Version,
            Agreements = agreements,
        };
    }

    public Task<InstallOutcome> InstallAsync(
        IReadOnlyCollection<string> ids, bool acceptAgreements, bool restorePoint, Action<InstallProgress>? progress) => Task.Run(async () =>
    {
        if (_manager is null) throw new InvalidOperationException("lancez d'abord une recherche");
        if (!SafetyManager.IsElevated) return new InstallOutcome(OutcomeKind.Blocked, "droits administrateur requis", []);

        var results = new List<InstallResult>();
        var selected = ids.Where(_found.ContainsKey).Select(id => _found[id])
            // winget redémarre quand il se met à jour lui-même : toujours en dernier.
            .OrderBy(f => f.Info.Id.Equals("Microsoft.AppInstaller", StringComparison.OrdinalIgnoreCase)).ToList();
        int total = selected.Count + 1;
        progress?.Invoke(new InstallProgress(0, total, restorePoint ? "Création du point de restauration" : "Préparation"));
        if (UpdateService.TryRestorePoint(safety, restorePoint) is { } error)
            return new InstallOutcome(OutcomeKind.RestorePointFailed, error, results);

        for (int i = 0; i < selected.Count; i++)
        {
            var (info, package) = selected[i];
            results.Add(await InstallOneAsync(info, package, acceptAgreements,
                detail => progress?.Invoke(new InstallProgress(i + 1, total, $"{info.Name} : {detail}"))));
        }
        return new InstallOutcome(OutcomeKind.Completed, null, results);
    });

    public Task<InstallResult> InstallNewAsync(string id, Action<string>? progress) => Task.Run(async () =>
    {
        _manager ??= WingetFactory.CreateManager();
        var connection = await _manager.GetPredefinedPackageCatalog(PredefinedPackageCatalog.OpenWindowsCatalog).ConnectAsync();
        if (connection.Status != ConnectResultStatus.Ok)
            throw new InvalidOperationException($"catalogue winget inaccessible, vérifiez la connexion ({connection.Status})");

        var filter = WingetFactory.CreateFilter();
        filter.Field = PackageMatchField.Id;
        filter.Option = PackageFieldMatchOption.EqualsCaseInsensitive;
        filter.Value = id;
        var options = WingetFactory.CreateFindOptions();
        options.Selectors.Add(filter);
        var result = await connection.PackageCatalog.FindPackagesAsync(options);
        if (result.Status != FindPackagesResultStatus.Ok || result.Matches.Count != 1)
            throw new InvalidOperationException($"{id} est introuvable dans le catalogue winget");

        var package = result.Matches[0].CatalogPackage;
        var info = Read(package) ?? throw new InvalidOperationException($"{id} n'a pas de version compatible avec ce PC");
        return await InstallOneAsync(info, package, acceptAgreements: false, progress ?? (_ => { }), isNew: true);
    });

    private async Task<InstallResult> InstallOneAsync(
        SoftwareUpdate info, CatalogPackage package, bool acceptAgreements, Action<string> report, bool isNew = false)
    {
        if (info.Agreements is not null && !acceptAgreements)
            return Fail(info, "contrat de licence à accepter");
        try
        {
            safety.Log(isNew ? $"Installation : {info.Name} {info.AvailableVersion}"
                : $"Mise à jour : {info.Name} {info.InstalledVersion ?? "?"} vers {info.AvailableVersion}");
            report("préparation");
            var options = WingetFactory.CreateInstallOptions();
            options.PackageInstallMode = PackageInstallMode.Silent;
            options.AcceptPackageAgreements = acceptAgreements;

            var operation = isNew ? _manager!.InstallPackageAsync(package, options) : _manager!.UpgradePackageAsync(package, options);
            operation.Progress = (_, p) => report(p.State switch
            {
                PackageInstallProgressState.Downloading => $"téléchargement {p.DownloadProgress:P0}",
                PackageInstallProgressState.Installing or PackageInstallProgressState.PostInstall => "installation",
                _ => "préparation",
            });
            var result = await operation;

            if (result.Status != InstallResultStatus.Ok)
                return Fail(info, SoftwareErrors.Describe(result.Status.ToString(), result.ExtendedErrorCode?.HResult ?? 0, result.InstallerErrorCode));
            string done = isNew ? "installé" : "mis à jour";
            safety.Log($"{info.Name} : {done}{(result.RebootRequired ? ", redémarrage requis" : "")}");
            return new InstallResult(info.Name, result.RebootRequired ? InstallStatus.RebootRequired : InstallStatus.Success, done, info.Id);
        }
        catch (Exception ex)
        {
            return Fail(info, ex.Message);
        }
    }

    private InstallResult Fail(SoftwareUpdate info, string message)
    {
        safety.Log($"{info.Name} : {message}", LogLevel.Error);
        return new InstallResult(info.Name, InstallStatus.Failed, message, info.Id);
    }
}
