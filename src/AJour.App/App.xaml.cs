using System.Windows;

namespace AJour.App;

public partial class App : Application
{
    private SafetyManager? _safety;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        try
        {
            if (SelfUpdater.HandleArguments(e.Args)) { Shutdown(); return; }
        }
        catch (Exception ex)
        {
            MessageBox.Show($"La nouvelle version n'a pas pu remplacer l'ancienne, qui reste intacte : {ex.Message}\n\nRelancez AJour comme d'habitude.",
                "AJour", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown();
            return;
        }

        var safety = _safety = new SafetyManager();

        // Dernier filet : une erreur imprévue est affichée et journalisée, jamais silencieuse.
        DispatcherUnhandledException += (_, args) =>
        {
            safety.LogToFile(args.Exception.ToString(), LogLevel.Error);
            MessageBox.Show($"Erreur inattendue : {args.Exception.Message}\n\nJournal : {safety.LogPath}",
                "AJour", MessageBoxButton.OK, MessageBoxImage.Error);
            args.Handled = true;
        };

        new MainWindow(safety, new AppServices(
            () => new UpdateService(safety), new SoftwareService(safety), new IgnoreList(IgnoreList.DefaultPath, safety),
            new HealthChecker(safety).Run, new TemperatureReader(), new SelfUpdater(safety))).Show();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _safety?.Dispose();
        base.OnExit(e);
    }
}
