using System.Windows;

namespace AJour.App;

public partial class App : Application
{
    private SafetyManager? _safety;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        var safety = _safety = new SafetyManager();

        // Dernier filet : une erreur imprévue est affichée et journalisée, jamais silencieuse.
        DispatcherUnhandledException += (_, args) =>
        {
            safety.LogToFile(args.Exception.ToString(), LogLevel.Error);
            MessageBox.Show($"Erreur inattendue : {args.Exception.Message}\n\nJournal : {safety.LogPath}",
                "AJour", MessageBoxButton.OK, MessageBoxImage.Error);
            args.Handled = true;
        };

        new MainWindow(safety, () => new UpdateService(safety), new SoftwareService(safety),
            new IgnoreList(IgnoreList.DefaultPath, safety)).Show();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _safety?.Dispose();
        base.OnExit(e);
    }
}
