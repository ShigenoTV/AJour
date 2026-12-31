using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using Microsoft.Win32;

namespace AJour.App;

public partial class MainWindow : Window
{
    private readonly SafetyManager _safety;
    private readonly StaWorker _worker = new();
    private readonly Task<IUpdateService> _service;

    private IReadOnlyList<DriverInfo> _drivers = [];
    private IReadOnlyList<UpdateInfo>? _updates; // null tant qu'aucune recherche n'a abouti
    private List<DeviceRow> _rows = [];
    private Action? _bannerAction;
    private bool _busy, _installing;

    /// <param name="createService">Appelé sur le thread STA, où le service restera utilisé.</param>
    public MainWindow(SafetyManager safety, Func<IUpdateService> createService)
    {
        InitializeComponent();
        _safety = safety;
        _safety.Logged += OnLogged;
        _service = _worker.Run(createService);

        SetPrimary(ScanButton);
        if (safety.LogError is { } reason) AppendLog($"Journal indisponible : {reason}");
    }

    // ---- Analyse -------------------------------------------------------------------------

    private async void Scan_Click(object sender, RoutedEventArgs e)
    {
        ShowBanner(null);
        SetBusy("Analyse des périphériques...");
        Tabs.SelectedIndex = 0;
        try
        {
            var service = await _service;
            _drivers = await _worker.Run(service.Scan);
            // La liste s'affiche tout de suite, et reste là même si la recherche en ligne échoue ensuite.
            ShowDevices(null, CheckState.Pending);
            StatusText.Text = "Recherche auprès de Windows Update. Cela peut prendre quelques minutes...";
            var updates = await _worker.Run(service.Check);
            ShowDevices(updates, CheckState.Done);
            SetIdle("Analyse terminée.");
        }
        catch (Exception ex)
        {
            _safety.Log(ex.Message, LogLevel.Error);
            _safety.LogToFile(ex.ToString(), LogLevel.Error);
            if (_drivers.Count > 0) ShowDevices(null, CheckState.Failed);
            ShowBanner(ex.Message);
            SetIdle("Analyse interrompue.");
        }
    }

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
        Summary.Text = $"{Count(_drivers.Count, "périphérique")}, {Count(problems, "problème")}" + state switch
        {
            CheckState.Pending => ", recherche des mises à jour en cours",
            CheckState.Failed => ", mises à jour non vérifiées",
            _ => updates is { Count: > 0 }
                ? $", {updates.Count} mise{(updates.Count > 1 ? "s" : "")} à jour disponible{(updates.Count > 1 ? "s" : "")}"
                : ", aucune mise à jour proposée par Windows Update",
        };
    }

    private static string Count(int n, string word) => $"{(n == 0 ? "aucun" : n)} {word}{(n > 1 ? "s" : "")}";

    // ---- Installation --------------------------------------------------------------------

    private async void Install_Click(object sender, RoutedEventArgs e)
    {
        var selected = Selected().Select(r => r.Update!).ToList();
        if (selected.Count == 0) return;
        if (new ConfirmWindow(selected) { Owner = this }.ShowDialog() != true) return;

        ShowBanner(null);
        _installing = true;
        SetBusy("Préparation...");
        InstallOutcome? outcome = null;
        try
        {
            var service = await _service;
            string[] ids = [.. selected.Select(u => u.UpdateId)];
            // La fenêtre de confirmation n'est validée qu'une fois les licences acceptées.
            // Le point de restauration n'est pas optionnel dans l'interface graphique.
            outcome = await _worker.Run(() => service.Install(ids, acceptEula: true, restorePoint: true,
                p => Dispatcher.BeginInvoke(() => ShowProgress(p))));
        }
        catch (Exception ex)
        {
            _safety.Log(ex.Message, LogLevel.Error);
            _safety.LogToFile(ex.ToString(), LogLevel.Error);
            ShowBanner($"Installation interrompue : {ex.Message}");
        }
        _installing = false;

        if (outcome is null) SetIdle("Installation interrompue.");
        else
        {
            if (outcome.Kind == OutcomeKind.Completed) await RefreshInventory();
            ShowOutcome(outcome, selected);
        }
    }

    private void ShowOutcome(InstallOutcome outcome, List<UpdateInfo> selected)
    {
        switch (outcome.Kind)
        {
            case OutcomeKind.Blocked:
                ShowBanner($"Installation impossible : {outcome.Message}.");
                SetIdle("Rien n'a été installé.");
                return;
            case OutcomeKind.RestorePointFailed:
                ShowBanner($"Point de restauration impossible : {outcome.Message}. Rien n'a été installé.",
                    "Protection du système", () => Open(Path.Combine(Environment.SystemDirectory, "SystemPropertiesProtection.exe")));
                SetIdle("Rien n'a été installé.");
                return;
        }

        // Les mises à jour installées disparaissent ; les échecs restent proposés, mais décochés
        // pour éviter une nouvelle tentative par inadvertance.
        var failed = outcome.Results.Where(r => r.Status == InstallStatus.Failed).ToList();
        int installed = outcome.Results.Count - failed.Count;
        var failedTitles = failed.Select(f => f.Name).ToHashSet();
        ShowDevices([.. (_updates ?? []).Where(u => !selected.Contains(u) || failedTitles.Contains(u.Title))], CheckState.Done);
        foreach (var row in _rows) row.IsSelected = false;

        var notes = new List<string>();
        if (failed.Count > 0)
            notes.Add($"{Count(failed.Count, "pilote")} non installé{(failed.Count > 1 ? "s" : "")} :\n"
                + string.Join("\n", failed.Select(f => $"• {f.Name} : {f.Message}")));
        if (outcome.RebootRequired) notes.Add("Redémarrez Windows pour terminer l'installation.");
        ShowBanner(notes.Count > 0 ? string.Join("\n", notes) : null);
        SetIdle(installed == 0 ? "Aucun pilote installé." : $"{Count(installed, "pilote")} installé{(installed > 1 ? "s" : "")}.");
    }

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
        base.OnClosed(e);
    }

    // ---- Divers --------------------------------------------------------------------------

    private IEnumerable<DeviceRow> Selected() => _rows.Where(r => r.IsSelected && r.CanInstall);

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
        int count = Selected().Count();
        ScanButton.IsEnabled = !_busy;
        ExportButton.IsEnabled = !_busy && _drivers.Count > 0;
        InstallButton.IsEnabled = !_busy && count > 0;
        InstallButton.Content = count == 0 ? "Installer la sélection" : $"Installer la sélection ({count})";
        DeviceList.Tag = !_busy; // Verrouille les cases à cocher, sans griser ni bloquer la liste
        SetPrimary(count > 0 ? InstallButton : ScanButton);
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
        else Tabs.SelectedIndex = Tabs.Items.Count - 1;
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
            ExportReport.Save(dialog.FileName, _drivers, _updates);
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
            Open(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"), folder);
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
