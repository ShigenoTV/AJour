using System.Windows;

namespace AJour.App;

/// <summary>Contenu de la fenêtre de confirmation, pour les pilotes ou les logiciels.</summary>
public sealed record ConfirmRequest(string Heading, string Notice, IEnumerable<string> Items)
{
    public string? Warning { get; init; }
    /// <summary>Contrats à accepter, ou null s'il n'y en a pas.</summary>
    public string? Agreements { get; init; }
    /// <summary>Vrai si l'utilisateur peut se passer du point de restauration.</summary>
    public bool RestorePointOptional { get; init; }

    public static ConfirmRequest ForDrivers(IReadOnlyList<UpdateInfo> updates)
    {
        var pending = updates.Where(u => !u.EulaAccepted).ToList();
        return new(
            updates.Count == 1 ? "Installer ce pilote ?" : $"Installer ces {updates.Count} pilotes ?",
            "Un point de restauration est créé juste avant l'installation. S'il échoue, rien n'est installé. L'écran peut clignoter et le réseau se couper un instant. Windows ne redémarrera pas tout seul."
                + (updates.Any(u => u.OpensInstaller) ? " La fenêtre d'installation de NVIDIA s'ouvrira ensuite : c'est elle qui présente la licence et les options." : ""),
            updates.Select(u => u.Title))
        {
            Warning = updates.Any(u => u.Comparison == UpdateComparison.Older)
                ? "Votre sélection contient un pilote plus ancien que celui déjà installé." : null,
            Agreements = pending.Count == 0 ? null : string.Join("\n\n", pending.Select(u =>
                $"{u.Title}\n{u.EulaText ?? "(Windows Update n'a pas fourni le texte de cette licence.)"}")),
        };
    }

    public static ConfirmRequest ForSoftware(IReadOnlyList<SoftwareUpdate> updates)
    {
        var pending = updates.Where(u => u.Agreements is not null).ToList();
        return new(
            updates.Count == 1 ? "Mettre à jour ce logiciel ?" : $"Mettre à jour ces {updates.Count} logiciels ?",
            "Enregistrez votre travail et fermez ces logiciels avant de continuer : leur installateur peut les fermer.",
            updates.Select(u => $"{u.Name}, {u.InstalledVersion ?? "version inconnue"} vers {u.AvailableVersion}"))
        {
            Agreements = pending.Count == 0 ? null : string.Join("\n\n", pending.Select(u => $"{u.Name}\n{u.Agreements}")),
            RestorePointOptional = true,
        };
    }
}

/// <summary>Dernière étape avant de modifier le système : récapitulatif et licences.</summary>
public partial class ConfirmWindow : Window
{
    public ConfirmWindow(ConfirmRequest request)
    {
        InitializeComponent();
        Heading.Text = request.Heading;
        Notice.Text = request.Notice;
        Items.ItemsSource = request.Items;
        RestoreCheck.Visibility = request.RestorePointOptional ? Visibility.Visible : Visibility.Collapsed;
        if (request.Warning is not null)
        {
            Warning.Text = request.Warning;
            Warning.Visibility = Visibility.Visible;
        }
        if (request.Agreements is not null)
        {
            EulaPanel.Visibility = Visibility.Visible;
            EulaBox.Text = request.Agreements;
            ConfirmButton.IsEnabled = false;
        }
    }

    public bool RestorePoint => RestoreCheck.IsChecked == true;

    private void Eula_Click(object sender, RoutedEventArgs e) => ConfirmButton.IsEnabled = EulaCheck.IsChecked == true;

    private void Confirm_Click(object sender, RoutedEventArgs e) => DialogResult = true;
}
