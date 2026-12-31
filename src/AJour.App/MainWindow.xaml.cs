using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Data;
using Microsoft.Win32;

namespace AJour.App;

public partial class MainWindow : Window
{
    private readonly SafetyManager _safety;
    private readonly StaWorker _worker = new();
    private readonly Task<IUpdateService> _service;

    private IReadOnlyList<DriverInfo> _drivers = [];
    private List<UpdateRow>? _rows; // null tant qu'aucune recherche n'a abouti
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
        try
        {
            var service = await _service;
            _drivers = await _worker.Run(service.Scan);
            DriverGrid.ItemsSource = _drivers;
            ApplyFilter();

            // L'inventaire reste affiché même si la recherche en ligne échoue ensuite.
            ShowUpdates(null);
            StatusText.Text = "Recherche auprès de Windows Update. Cela peut prendre quelques minutes...";
            var updates = await _worker.Run(service.Check);
            ShowUpdates(updates);
            SetIdle("Analyse terminée.");
        }
        catch (Exception ex)
        {
            _safety.Log(ex.Message, LogLevel.Error);
            _safety.LogToFile(ex.ToString(), LogLevel.Error);
            EmptyText.Text = "La recherche n'a pas abouti. Corrigez le problème indiqué, puis relancez l'analyse.";
            ShowBanner(ex.Message);
            SetIdle("Analyse interrompue.");
        }
    }

    private void ShowUpdates(IReadOnlyList<UpdateInfo>? updates)
    {
        _rows = updates?
            .Select(u => new UpdateRow(u))
            .OrderByDescending(r => r.IsSelected).ThenBy(r => r.Device)
            .ToList();
        foreach (var row in _rows ?? []) row.PropertyChanged += (_, _) => RefreshActions();
        UpdateList.ItemsSource = _rows;

        bool any = _rows is { Count: > 0 };
        UpdateList.Visibility = any ? Visibility.Visible : Visibility.Collapsed;
        EmptyText.Visibility = any ? Visibility.Collapsed : Visibility.Visible;
        EmptyText.Text = _rows is null
            ? "Recherche en cours..."
            : "Windows Update ne propose aucune mise à jour de pilote pour ce PC.";

        int problems = _drivers.Count(d => d.ProblemCode is > 0);
        Summary.Text = $"{Count(_drivers.Count, "périphérique")}, {Count(problems, "problème")}"
            + (_rows is null ? "" : $", {_rows.Count} mise{(_rows.Count > 1 ? "s" : "")} à jour disponible{(_rows.Count > 1 ? "s" : "")}");
    }

    private static string Count(int n, string word) => $"{(n == 0 ? "aucun" : n)} {word}{(n > 1 ? "s" : "")}";

    // ---- Installation --------------------------------------------------------------------

    private async void Install_Click(object sender, RoutedEventArgs e)
    {
        var selected = Selected().Select(r => r.Info).ToList();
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
        else ShowOutcome(outcome);
    }

    private void ShowOutcome(InstallOutcome outcome)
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

        // Les pilotes installés quittent la liste ; les échecs restent visibles.
        var failed = outcome.Results.Where(r => r.Status == InstallStatus.Failed).ToList();
        int installed = outcome.Results.Count - failed.Count;
        if (_rows is not null)
        {
            var failedTitles = failed.Select(f => f.Name).ToHashSet();
            var remaining = _rows.Where(r => !r.IsSelected || failedTitles.Contains(r.Info.Title)).Select(r => r.Info).ToList();
            ShowUpdates(remaining);
            if (remaining.Count == 0) EmptyText.Text = "Tout est à jour. Relancez une analyse pour vérifier.";
            // Pas de nouvelle tentative par inadvertance.
            foreach (var row in _rows) row.IsSelected = false;
        }

        var notes = new List<string>();
        if (failed.Count > 0)
            notes.Add($"{Count(failed.Count, "pilote")} non installé{(failed.Count > 1 ? "s" : "")} :\n"
                + string.Join("\n", failed.Select(f => $"• {f.Name} : {f.Message}")));
        if (outcome.RebootRequired) notes.Add("Redémarrez Windows pour terminer l'installation.");
        ShowBanner(notes.Count > 0 ? string.Join("\n", notes) : null);
        SetIdle(installed == 0 ? "Aucun pilote installé." : $"{Count(installed, "pilote")} installé{(installed > 1 ? "s" : "")}.");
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

    private IEnumerable<UpdateRow> Selected() => _rows?.Where(r => r.IsSelected && r.CanInstall) ?? [];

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
        UpdateList.IsEnabled = !_busy;
        SetPrimary(count > 0 ? InstallButton : ScanButton);
    }

    /// <summary>Un seul bouton accentué à la fois : l'étape suivante logique.</summary>
    private void SetPrimary(System.Windows.Controls.Button primary)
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

    private void Filter_Changed(object sender, RoutedEventArgs e) => ApplyFilter();

    private void ApplyFilter()
    {
        string text = FilterBox.Text.Trim();
        bool problemsOnly = ProblemsOnly.IsChecked == true;
        CollectionViewSource.GetDefaultView(_drivers).Filter = item =>
            item is DriverInfo d
            && (!problemsOnly || d.ProblemCode is > 0)
            && (text.Length == 0 || new[] { d.Name, d.DeviceClass, d.Provider, d.Version, d.HardwareIds.FirstOrDefault() }
                .Any(v => v?.Contains(text, StringComparison.CurrentCultureIgnoreCase) == true));
    }

    private void Export_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog { FileName = "drivers.json", Filter = "JSON (*.json)|*.json" };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            ExportReport.Save(dialog.FileName, _drivers, _rows?.Select(r => r.Info).ToList());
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
