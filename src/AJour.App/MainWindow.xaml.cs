using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Threading;
using Microsoft.Win32;

namespace AJour.App;

/// <summary>Ce dont la fenêtre a besoin. Chaque élément peut être remplacé par un faux pour les essais.</summary>
/// <param name="CreateDrivers">Appelé sur le thread STA, où le service restera utilisé.</param>
/// <param name="CheckHealth">Appelé sur un thread STA.</param>
public sealed record AppServices(
    Func<IUpdateService> CreateDrivers,
    ISoftwareService Software,
    IgnoreList Ignored,
    Func<IReadOnlyList<HealthCheck>> CheckHealth,
    ITemperatureReader Temperatures,
    ISelfUpdater Updater);

public partial class MainWindow : Window
{
    private readonly SafetyManager _safety;
    private readonly StaWorker _worker = new();
    private readonly Task<IUpdateService> _service;

    private IReadOnlyList<DriverInfo> _drivers = [];
    private IReadOnlyList<UpdateInfo>? _updates; // null tant qu'aucune recherche n'a abouti
    private List<DeviceRow> _rows = [];
    private readonly ISoftwareService _softwareService;
    private IReadOnlyList<SoftwareUpdate>? _software;
    private List<SoftwareRow> _softwareRows = [];
    private string _driverSummary = "", _softwareSummary = "";
    private readonly IgnoreList _ignored;
    private readonly Func<IReadOnlyList<HealthCheck>> _checkHealth;
    private readonly StaWorker _healthWorker = new(); // Windows Update peut occuper l'autre plusieurs minutes
    private IReadOnlyList<HealthCheck>? _health;
    private readonly ITemperatureReader _temperatures;
    private readonly DispatcherTimer _temperatureTimer;
    private readonly ISelfUpdater _updater;
    private Action? _bannerAction;
    private bool _busy, _installing;

    public MainWindow(SafetyManager safety, AppServices services)
    {
        InitializeComponent();
        _safety = safety;
        _safety.Logged += OnLogged;
        _service = _worker.Run(services.CreateDrivers);
        _softwareService = services.Software;
        _ignored = services.Ignored;
        _checkHealth = services.CheckHealth;
        _temperatures = services.Temperatures;
        _updater = services.Updater;
        _temperatureTimer = new DispatcherTimer(TimeSpan.FromSeconds(2), DispatcherPriority.Background, (_, _) => ReadTemperatures(), Dispatcher) { IsEnabled = false };
        StateChanged += (_, _) => RefreshTemperatureTimer();
        ShowRelease(null);
        Loaded += async (_, _) => await CheckRelease(quiet: true);

        SetPrimary(ScanButton);
        if (safety.LogError is { } reason) AppendLog($"Journal indisponible : {reason}");
    }

    // ---- Analyse -------------------------------------------------------------------------

    private async void Scan_Click(object sender, RoutedEventArgs e)
    {
        ShowBanner(null);
        SetBusy("Recherche des mises à jour. Cela peut prendre quelques minutes...");
        if (Tabs.SelectedItem == LogTab) Tabs.SelectedItem = DriversTab;

        // Les deux recherches sont indépendantes : l'échec de l'une n'empêche pas l'autre.
        string?[] errors = await Task.WhenAll(ScanDrivers(), ScanSoftware(), ScanHealth());
        string[] problems = [.. errors.OfType<string>()];
        if (problems.Length > 0) ShowBanner(string.Join("\n", problems));
        SetIdle(problems.Length == 0 ? "Analyse terminée." : "Analyse incomplète.");
    }

    /// <returns>Le message d'erreur, ou null si tout va bien.</returns>
    private async Task<string?> ScanDrivers()
    {
        try
        {
            var service = await _service;
            _drivers = await _worker.Run(service.Scan);
            ShowPc(service.Pc);
            // La liste s'affiche tout de suite, et reste là même si la recherche en ligne échoue ensuite.
            ShowDevices(null, CheckState.Pending);
            ShowDevices(await _worker.Run(service.Check), CheckState.Done);
            // Déjà journalisé par le service.
            return service.Warnings.Count > 0 ? string.Join("\n", service.Warnings) : null;
        }
        catch (Exception ex)
        {
            if (_drivers.Count > 0) ShowDevices(null, CheckState.Failed);
            return Report("Pilotes", ex);
        }
    }

    /// <returns>Le message d'erreur, ou null si tout va bien.</returns>
    private async Task<string?> ScanSoftware()
    {
        SoftwarePanel.Visibility = Visibility.Collapsed;
        SoftwareEmptyText.Visibility = Visibility.Visible;
        SoftwareEmptyText.Text = "Recherche des mises à jour de logiciels...";
        try
        {
            ShowSoftware(await _softwareService.CheckAsync());
            return null;
        }
        catch (Exception ex)
        {
            ShowSoftware(null);
            return Report("Logiciels", ex);
        }
    }

    /// <returns>Toujours null : chaque point non vérifié est affiché dans l'onglet.</returns>
    private async Task<string?> ScanHealth()
    {
        HealthPanel.Visibility = Visibility.Collapsed;
        HealthEmptyText.Visibility = Visibility.Visible;
        HealthEmptyText.Text = "Vérification en cours...";
        try
        {
            _health = await _healthWorker.Run(_checkHealth);
            HealthList.ItemsSource = _health.Select(c => new HealthRow(c)).ToList();
            string summary = HealthChecker.Summarize(_health);
            HealthSummary.Text = char.ToUpper(summary[0]) + summary[1..];
            int alerts = _health.Count(c => c.State is HealthState.Problem or HealthState.Warning);
            HealthTab.Header = alerts > 0 ? $"État de santé ({alerts})" : "État de santé";
            HealthPanel.Visibility = Visibility.Visible;
            HealthEmptyText.Visibility = Visibility.Collapsed;
            return null;
        }
        catch (Exception ex)
        {
            HealthEmptyText.Text = "La vérification n'a pas abouti.";
            return Report("État de santé", ex);
        }
    }

    private void HealthLink_Click(object sender, RoutedEventArgs e)
    {
        string link = ((HealthRow)((Button)sender).DataContext).Check.Link!;
        if (link == HealthChecker.ProtectionTool) Open(link);
        else Open(ExplorerPath, link);
    }

    private string Report(string what, Exception ex)
    {
        string message = $"{what} : {ex.Message}";
        _safety.Log(message, LogLevel.Error);
        _safety.LogToFile(ex.ToString(), LogLevel.Error);
        return message;
    }

    /// <param name="updates">Null si la recherche a échoué.</param>
    private void ShowSoftware(IReadOnlyList<SoftwareUpdate>? updates)
    {
        _software = updates;
        _softwareRows = [.. (updates ?? []).Select(u => new SoftwareRow(u, _ignored))];
        foreach (var row in _softwareRows) row.PropertyChanged += (_, _) => RefreshActions();
        SoftwareList.ItemsSource = new ListCollectionView(_softwareRows)
        {
            Filter = row => ShowIgnored.IsChecked == true || !((SoftwareRow)row).IsIgnored,
        };
        SoftwarePanel.Visibility = _softwareRows.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        SoftwareEmptyText.Visibility = _softwareRows.Count > 0 ? Visibility.Collapsed : Visibility.Visible;
        SoftwareEmptyText.Text = updates is null
            ? "La recherche n'a pas abouti."
            : "winget ne propose aucune mise à jour de logiciel.";
        RefreshSoftwareCounts();
    }

    private void RefreshSoftwareCounts()
    {
        int ignored = _softwareRows.Count(r => r.IsIgnored), count = _softwareRows.Count - ignored;
        ShowIgnored.Content = $"Afficher les ignorés ({ignored})";
        ShowIgnored.Visibility = ignored > 0 ? Visibility.Visible : Visibility.Hidden;
        SoftwareTab.Header = count > 0 ? $"Logiciels ({count})" : "Logiciels";
        _softwareSummary = _software is null ? "logiciels non vérifiés" : $"{Count(count, "logiciel")} à mettre à jour";
        RefreshSummary();
        RefreshActions();
    }

    // ---- Logiciels ignorés ---------------------------------------------------------------

    private void ShowIgnored_Click(object sender, RoutedEventArgs e) => (SoftwareList.ItemsSource as ListCollectionView)?.Refresh();

    /// <summary>« Ne plus ignorer » agit tout de suite ; « Ignorer... » ouvre le choix de l'étendue.</summary>
    private void Ignore_Click(object sender, RoutedEventArgs e)
    {
        var button = (Button)sender;
        var row = (SoftwareRow)button.DataContext;
        if (row.IsIgnored)
        {
            ChangeIgnored(row, () => _ignored.Remove(row.Update.Id));
            return;
        }
        var version = new MenuItem { Header = new TextBlock { Text = row.IgnoreVersionLabel } };
        version.Click += (_, _) => ChangeIgnored(row, () => _ignored.Add(row.Update.Id, row.Update.AvailableVersion));
        var all = new MenuItem { Header = "Ignorer toutes les versions" };
        all.Click += (_, _) => ChangeIgnored(row, () => _ignored.Add(row.Update.Id, IgnoreList.AllVersions));
        new ContextMenu { PlacementTarget = button, Items = { version, all }, IsOpen = true };
    }

    private void ChangeIgnored(SoftwareRow row, Action change)
    {
        try { change(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ShowBanner(Report("Choix non enregistré", ex));
            return;
        }
        _safety.Log($"{row.Update.Name} : {(row.IsIgnored ? "ignoré" : "n'est plus ignoré")}");
        row.RefreshIgnored();
        ((ListCollectionView)SoftwareList.ItemsSource).Refresh();
        RefreshSoftwareCounts();
    }

    // ---- Températures --------------------------------------------------------------------

    private const string SensorDriverId = "namazso.PawnIO";
    private readonly ObservableCollection<TemperatureRow> _temperatureRows = [];
    private Task? _temperatureTask;

    /// <summary>Les sondes ne sont lues que si l'onglet est visible.</summary>
    private void RefreshTemperatureTimer()
    {
        bool visible = Tabs.SelectedItem == TemperatureTab && WindowState != WindowState.Minimized;
        if (visible == _temperatureTimer.IsEnabled) return;
        _temperatureTimer.IsEnabled = visible;
        if (visible) ReadTemperatures();
    }

    private async void ReadTemperatures()
    {
        // Une lecture lente ne doit pas en chevaucher une autre, ni l'installation de PawnIO.
        if (_temperatureTask is not null || _installing) return;
        try
        {
            var task = Task.Run(() => (Readings: _temperatures.Read(), Complete: _temperatures.CanReadProcessor));
            _temperatureTask = task;
            var (readings, complete) = await task;
            SensorPanel.Visibility = complete ? Visibility.Collapsed : Visibility.Visible;
            ShowTemperatures(readings);
        }
        catch (Exception ex)
        {
            _temperatureTimer.Stop();
            TemperatureEmptyText.Text = Report("Températures", ex);
            TemperatureEmptyText.Visibility = Visibility.Visible;
            _temperatureRows.Clear();
        }
        finally { _temperatureTask = null; }
    }

    private void ShowTemperatures(IReadOnlyList<TemperatureReading> readings)
    {
        if (TemperatureList.ItemsSource is null)
        {
            var view = new ListCollectionView(_temperatureRows);
            view.GroupDescriptions.Add(new PropertyGroupDescription(nameof(TemperatureRow.Device)));
            TemperatureList.ItemsSource = view;
        }
        var current = readings.ToDictionary(r => r.Id);
        foreach (var row in _temperatureRows.Where(r => !current.ContainsKey(r.Id)).ToList()) _temperatureRows.Remove(row);
        foreach (var row in _temperatureRows) if (current.Remove(row.Id, out var reading)) row.Update(reading);
        foreach (var reading in readings.Where(r => current.ContainsKey(r.Id))) _temperatureRows.Add(new TemperatureRow(reading));
        TemperatureEmptyText.Text = "Aucune sonde de température trouvée.";
        TemperatureEmptyText.Visibility = _temperatureRows.Count > 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>PawnIO est un pilote noyau : il n'est installé qu'après un accord explicite.</summary>
    private async void Sensor_Click(object sender, RoutedEventArgs e)
    {
        var request = new ConfirmRequest("Installer le pilote PawnIO ?",
            "PawnIO est un pilote libre et signé, utilisé aussi par LibreHardwareMonitor et FanControl. Comme tout pilote, il a un accès profond à Windows. "
            + "Certains anti-triches peuvent le refuser : FACEIT bloquait les versions antérieures à la 2.1. Vous pourrez le désinstaller dans Paramètres > Applications.",
            ["PawnIO, depuis le catalogue winget"]);
        if (new ConfirmWindow(request) { Owner = this }.ShowDialog() != true) return;

        ShowBanner(null);
        _installing = true;
        SetBusy("Installation de PawnIO...");
        string status = "PawnIO n'a pas été installé.";
        try
        {
            if (_temperatureTask is { } running) await running;
            var result = await _softwareService.InstallNewAsync(SensorDriverId,
                detail => Dispatcher.BeginInvoke(() => { if (_installing) StatusText.Text = $"PawnIO : {detail}"; }));
            if (result.Status == InstallStatus.Failed) ShowBanner($"PawnIO non installé : {result.Message}");
            else
            {
                await Task.Run(_temperatures.Restart);
                status = "PawnIO est installé.";
                if (result.Status == InstallStatus.RebootRequired) ShowBanner("Redémarrez Windows pour activer PawnIO.");
            }
        }
        catch (Exception ex) { ShowBanner(Report("PawnIO non installé", ex)); }
        _installing = false;
        SetIdle(status);
        ReadTemperatures();
    }

    // ---- Mise à jour d'AJour -------------------------------------------------------------

    private AppRelease? _release;

    private void ShowRelease(AppRelease? release)
    {
        _release = release;
        AppUpdateButton.Content = release is null ? $"AJour {_updater.Current}" : $"Passer à AJour {release.Version}";
        AppUpdateButton.ToolTip = release is null ? "Chercher une nouvelle version d'AJour" : "Télécharge la nouvelle version, puis redémarre AJour";
    }

    /// <param name="quiet">Vrai au lancement : sans connexion, l'échec va seulement dans le journal.</param>
    private async Task CheckRelease(bool quiet)
    {
        try
        {
            ShowRelease(await Task.Run(_updater.Check));
            if (!quiet) StatusText.Text = _release is null ? $"AJour {_updater.Current} est la dernière version." : $"AJour {_release.Version} est disponible.";
        }
        catch (Exception ex)
        {
            string message = $"Recherche d'une nouvelle version impossible : {ex.Message}";
            _safety.Log(message, LogLevel.Warning);
            if (!quiet) ShowBanner(message);
        }
    }

    private async void AppUpdate_Click(object sender, RoutedEventArgs e)
    {
        ShowBanner(null);
        if (_release is not { } release)
        {
            AppUpdateButton.IsEnabled = false;
            await CheckRelease(quiet: false);
            RefreshActions();
            return;
        }
        _installing = true;
        SetBusy($"Téléchargement d'AJour {release.Version}...");
        try
        {
            await Task.Run(() => _updater.Start(release, percent => Dispatcher.BeginInvoke(() =>
            {
                if (_installing) StatusText.Text = $"Téléchargement d'AJour {release.Version} : {percent} %";
            })));
            _installing = false;
            SetIdle("Redémarrage d'AJour...");
            Close();
        }
        catch (Exception ex)
        {
            _installing = false;
            SetIdle("AJour n'a pas été mis à jour.");
            ShowBanner(Report("Mise à jour d'AJour impossible", ex));
        }
    }

    // ---- Carte mère et chipset -----------------------------------------------------------

    private PcInfo? _pc;

    private void ShowPc(PcInfo? pc)
    {
        _pc = pc;
        PcText.Text = pc?.ToString();
        PcPanel.Visibility = string.IsNullOrEmpty(PcText.Text) ? Visibility.Collapsed : Visibility.Visible;
        ChipsetButton.Visibility = pc?.ChipsetPage is null ? Visibility.Collapsed : Visibility.Visible;
    }

    // Par l'Explorateur : le navigateur ne s'ouvre pas avec les droits administrateur d'AJour.
    private void Chipset_Click(object sender, RoutedEventArgs e) => Open(ExplorerPath, _pc!.ChipsetPage!);

    private static string ExplorerPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");

    private void RefreshSummary() =>
        Summary.Text = string.Join(", ", new[] { _driverSummary, _softwareSummary }.Where(t => t.Length > 0));

    private void ShowDevices(IReadOnlyList<UpdateInfo>? updates, CheckState state)
    {
        _updates = updates;
        _rows = DeviceRow.Build(_drivers, updates ?? [], state);
        foreach (var row in _rows) row.PropertyChanged += (_, _) => RefreshActions();

        var view = new ListCollectionView(_rows) { Filter = PassesFilter };
        view.GroupDescriptions.Add(new PropertyGroupDescription(nameof(DeviceRow.Category)));
        DeviceList.ItemsSource = view;
        DevicePanel.Visibility = _rows.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyText.Visibility = _rows.Count > 0 ? Visibility.Collapsed : Visibility.Visible;
        EmptyText.Text = "Aucun périphérique trouvé.";

        int problems = _drivers.Count(d => d.ProblemCode is > 0);
        DriversTab.Header = updates is { Count: > 0 } ? $"Périphériques ({updates.Count})" : "Périphériques";
        _driverSummary = $"{Count(_drivers.Count, "périphérique")}, {Count(problems, "problème")}" + state switch
        {
            CheckState.Pending => "",
            CheckState.Failed => ", pilotes non vérifiés",
            _ => $", {Count(updates?.Count ?? 0, "pilote")} à mettre à jour",
        };
        RefreshSummary();
        RefreshActions();
    }

    private static string Count(int n, string word) => $"{(n == 0 ? "aucun" : n)} {word}{(n > 1 ? "s" : "")}";

    // ---- Installation --------------------------------------------------------------------

    private bool OnSoftwareTab => Tabs.SelectedItem == SoftwareTab;

    private async void Install_Click(object sender, RoutedEventArgs e)
    {
        if (OnSoftwareTab) await InstallSoftware();
        else await InstallDrivers();
    }

    private async Task InstallDrivers()
    {
        var selected = SelectedDrivers().Select(r => r.Update!).ToList();
        if (selected.Count == 0 || new ConfirmWindow(ConfirmRequest.ForDrivers(selected)) { Owner = this }.ShowDialog() != true) return;

        string[] ids = [.. selected.Select(u => u.UpdateId)];
        // La fenêtre de confirmation n'est validée qu'une fois les licences acceptées.
        // Pour un pilote, le point de restauration n'est pas optionnel dans l'interface graphique.
        var outcome = await RunInstall(async () =>
        {
            var service = await _service;
            var result = await _worker.Run(() => service.Install(ids, acceptEula: true, restorePoint: true, PostProgress));
            if (result.Kind == OutcomeKind.Completed) await RefreshInventory();
            return result;
        });
        if (outcome is not { Kind: OutcomeKind.Completed }) return;

        // Les mises à jour installées disparaissent ; les échecs restent proposés, mais décochés
        // pour éviter une nouvelle tentative par inadvertance.
        var failed = outcome.Results.Where(r => r.Status == InstallStatus.Failed).Select(r => r.Name).ToHashSet();
        ShowDevices([.. (_updates ?? []).Where(u => !selected.Contains(u) || failed.Contains(u.Title))], CheckState.Done);
        foreach (var row in _rows) row.IsSelected = false;
        ShowResults(outcome, "pilote", "installé");
    }

    private async Task InstallSoftware()
    {
        var selected = _softwareRows.Where(r => r.IsSelected).Select(r => r.Update).ToList();
        if (selected.Count == 0) return;
        var confirm = new ConfirmWindow(ConfirmRequest.ForSoftware(selected)) { Owner = this };
        if (confirm.ShowDialog() != true) return;

        bool restorePoint = confirm.RestorePoint;
        var outcome = await RunInstall(() => _softwareService.InstallAsync(
            [.. selected.Select(u => u.Id)], acceptAgreements: true, restorePoint, PostProgress));
        if (outcome is not { Kind: OutcomeKind.Completed }) return;

        var failed = outcome.Results.Where(r => r.Status == InstallStatus.Failed).Select(r => r.Id).ToHashSet();
        ShowSoftware([.. (_software ?? []).Where(u => !selected.Contains(u) || failed.Contains(u.Id))]);
        foreach (var row in _softwareRows) row.IsSelected = false;
        ShowResults(outcome, "logiciel", "mis à jour");
    }

    /// <summary>Verrouille l'interface pendant l'installation et explique tout arrêt anticipé.</summary>
    private async Task<InstallOutcome?> RunInstall(Func<Task<InstallOutcome>> install)
    {
        ShowBanner(null);
        _installing = true;
        SetBusy("Préparation...");
        try
        {
            var outcome = await install();
            if (outcome.Kind == OutcomeKind.Blocked) ShowBanner($"Installation impossible : {outcome.Message}.");
            if (outcome.Kind == OutcomeKind.RestorePointFailed)
                ShowBanner($"Point de restauration impossible : {outcome.Message}. Rien n'a été installé.",
                    "Protection du système", () => Open(Path.Combine(Environment.SystemDirectory, "SystemPropertiesProtection.exe")));
            _installing = false;
            SetIdle("Rien n'a été installé.");
            return outcome;
        }
        catch (Exception ex)
        {
            ShowBanner(Report("Installation interrompue", ex));
            _installing = false;
            SetIdle("Installation interrompue.");
            return null;
        }
    }

    private void ShowResults(InstallOutcome outcome, string noun, string done)
    {
        var failed = outcome.Results.Where(r => r.Status == InstallStatus.Failed).ToList();
        int succeeded = outcome.Results.Count - failed.Count;
        string Plural(int n) => n > 1 && done.EndsWith('é') ? done + "s" : done;

        var notes = new List<string>();
        if (failed.Count > 0)
            notes.Add($"{Count(failed.Count, noun)} non {Plural(failed.Count)} :\n"
                + string.Join("\n", failed.Select(f => $"• {f.Name} : {f.Message}")));
        if (outcome.RebootRequired) notes.Add("Redémarrez Windows pour terminer l'installation.");
        ShowBanner(notes.Count > 0 ? string.Join("\n", notes) : null);
        StatusText.Text = $"{Count(succeeded, noun)} {Plural(succeeded)}.";
    }

    /// <summary>Appelé depuis le thread d'installation.</summary>
    private void PostProgress(InstallProgress progress) => Dispatcher.BeginInvoke(() => ShowProgress(progress));

    /// <summary>Relit les versions installées. Un échec ici n'annule pas une installation réussie.</summary>
    private async Task RefreshInventory()
    {
        try
        {
            var service = await _service;
            _drivers = await _worker.Run(service.Scan);
        }
        catch (Exception ex)
        {
            _safety.Log($"Inventaire non actualisé : {ex.Message}", LogLevel.Warning);
        }
    }

    private void ShowProgress(InstallProgress progress)
    {
        if (!_installing) return;
        StatusText.Text = $"{progress.Message} ({progress.Step + 1}/{progress.Total})";
        Progress.IsIndeterminate = false;
        Progress.Maximum = progress.Total;
        Progress.Value = progress.Step;
    }

    /// <summary>Fermer pendant une installation pourrait laisser un pilote à moitié installé.</summary>
    protected override void OnClosing(CancelEventArgs e)
    {
        if (_installing)
        {
            e.Cancel = true;
            MessageBox.Show(this, "Une installation est en cours. Attendez la fin avant de fermer.",
                Title, MessageBoxButton.OK, MessageBoxImage.Information);
        }
        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        _safety.Logged -= OnLogged;
        // Une analyse en cours est abandonnée : elle est en lecture seule.
        if (!_busy && _service.IsCompletedSuccessfully)
            _worker.Run(() => { _service.Result.Dispose(); return true; }).Wait(TimeSpan.FromSeconds(3));
        _worker.Dispose();
        _healthWorker.Dispose();
        _temperatureTimer.Stop();
        // On ne ferme les sondes que si aucune lecture n'est en cours ; sinon Windows s'en charge.
        if (_temperatureTask is null) _temperatures.Dispose();
        base.OnClosed(e);
    }

    // ---- Divers --------------------------------------------------------------------------

    private IEnumerable<DeviceRow> SelectedDrivers() => _rows.Where(r => r.IsSelected && r.CanInstall);

    private void SetBusy(string status)
    {
        _busy = true;
        StatusText.Text = status;
        Progress.IsIndeterminate = true;
        Progress.Visibility = Visibility.Visible;
        RefreshActions();
    }

    private void SetIdle(string status)
    {
        _busy = false;
        StatusText.Text = status;
        Progress.IsIndeterminate = false;
        Progress.Visibility = Visibility.Hidden;
        RefreshActions();
    }

    private void RefreshActions()
    {
        int count = OnSoftwareTab ? _softwareRows.Count(r => r.IsSelected) : SelectedDrivers().Count();
        string label = OnSoftwareTab ? "Mettre à jour les logiciels" : "Installer les pilotes";
        ScanButton.IsEnabled = AppUpdateButton.IsEnabled = SensorButton.IsEnabled = !_busy;
        ExportButton.IsEnabled = !_busy && _drivers.Count > 0;
        InstallButton.IsEnabled = !_busy && count > 0;
        InstallButton.Content = count == 0 ? label : $"{label} ({count})";
        InstallButton.Visibility = OnSoftwareTab || Tabs.SelectedItem == DriversTab ? Visibility.Visible : Visibility.Hidden;
        // Verrouille les cases à cocher, sans griser ni bloquer les listes.
        DeviceList.Tag = SoftwareList.Tag = AllSoftware.IsEnabled = !_busy;
        int selected = _softwareRows.Count(r => r.IsSelected);
        AllSoftware.IsChecked = selected == 0 ? false : selected == _softwareRows.Count(r => !r.IsIgnored) ? true : null;
        SetPrimary(count > 0 ? InstallButton : ScanButton);
    }

    private void Tabs_Changed(object sender, SelectionChangedEventArgs e)
    {
        // L'événement remonte aussi des listes contenues dans les onglets.
        if (!IsLoaded || e.OriginalSource != Tabs) return;
        RefreshActions();
        RefreshTemperatureTimer();
    }

    private void AllSoftware_Click(object sender, RoutedEventArgs e)
    {
        var rows = _softwareRows.Where(r => !r.IsIgnored).ToList();
        bool select = rows.Any(r => !r.IsSelected);
        foreach (var row in rows) row.IsSelected = select;
        RefreshActions();
    }

    /// <summary>Un seul bouton accentué à la fois : l'étape suivante logique.</summary>
    private void SetPrimary(Button primary)
    {
        foreach (var button in new[] { ScanButton, InstallButton })
        {
            if (button == primary) button.SetResourceReference(StyleProperty, "AccentButtonStyle");
            else button.ClearValue(StyleProperty);
        }
    }

    private void ShowBanner(string? text, string? action = null, Action? onClick = null)
    {
        Banner.Visibility = text is null ? Visibility.Collapsed : Visibility.Visible;
        BannerText.Text = text;
        _bannerAction = onClick;
        BannerButton.Content = action ?? "Voir le journal";
    }

    private void Banner_Click(object sender, RoutedEventArgs e)
    {
        if (_bannerAction is { } action) action();
        else Tabs.SelectedItem = LogTab;
    }

    private bool IsFiltering => ViewBox.SelectedIndex > 0 || FilterBox.Text.Trim().Length > 0;

    private bool PassesFilter(object item)
    {
        var row = (DeviceRow)item;
        string text = FilterBox.Text.Trim();
        return (ViewBox.SelectedIndex switch { 1 => row.HasUpdate, 2 => row.HasProblem, _ => true })
            && (text.Length == 0 || row.Matches(text));
    }

    private void Filter_Changed(object sender, RoutedEventArgs e) =>
        (DeviceList?.ItemsSource as ListCollectionView)?.Refresh(); // null pendant InitializeComponent

    /// <summary>Déplie les groupes utiles. Avec un filtre actif, tout est déplié pour montrer les résultats.</summary>
    private void Group_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is Expander { DataContext: CollectionViewGroup group } expander)
            expander.IsExpanded = IsFiltering || !DeviceCategories.IsCollapsed((string)group.Name);
    }

    private void Export_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog { FileName = "drivers.json", Filter = "JSON (*.json)|*.json" };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            ExportReport.Save(dialog.FileName, _drivers, _updates, _software, _pc, _health);
            _safety.Log($"Export JSON : {dialog.FileName}");
            StatusText.Text = "Export terminé.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ShowBanner($"Export impossible : {ex.Message}");
        }
    }

    private void OpenLogs_Click(object sender, RoutedEventArgs e)
    {
        if (Path.GetDirectoryName(_safety.LogPath) is { } folder)
            Open(ExplorerPath, folder);
    }

    private void Open(string program, params string[] args)
    {
        try { Process.Start(program, args)?.Dispose(); }
        catch (Win32Exception ex) { ShowBanner($"Ouverture impossible : {ex.Message}"); }
    }

    private void OnLogged(LogLevel level, string message) => Dispatcher.BeginInvoke(() =>
        AppendLog(level switch { LogLevel.Error => "ERREUR : ", LogLevel.Warning => "Attention : ", _ => "" } + message));

    private void AppendLog(string line)
    {
        LogBox.AppendText($"{DateTime.Now:HH:mm:ss}  {line}{Environment.NewLine}");
        LogBox.ScrollToEnd();
    }
}
