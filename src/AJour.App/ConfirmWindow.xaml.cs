using System.Windows;

namespace AJour.App;

/// <summary>Dernière étape avant de modifier le système : récapitulatif et licences.</summary>
public partial class ConfirmWindow : Window
{
    public ConfirmWindow(IReadOnlyList<UpdateInfo> updates)
    {
        InitializeComponent();
        Heading.Text = updates.Count == 1 ? "Installer ce pilote ?" : $"Installer ces {updates.Count} pilotes ?";
        Titles.ItemsSource = updates.Select(u => u.Title);
        if (updates.Any(u => u.Comparison == UpdateComparison.Older)) OlderWarning.Visibility = Visibility.Visible;

        var pending = updates.Where(u => !u.EulaAccepted).ToList();
        if (pending.Count == 0) return;
        EulaPanel.Visibility = Visibility.Visible;
        EulaBox.Text = string.Join("\n\n", pending.Select(u =>
            $"{u.Title}\n{u.EulaText ?? "(Windows Update n'a pas fourni le texte de cette licence.)"}"));
        ConfirmButton.IsEnabled = false;
    }

    private void Eula_Click(object sender, RoutedEventArgs e) => ConfirmButton.IsEnabled = EulaCheck.IsChecked == true;

    private void Confirm_Click(object sender, RoutedEventArgs e) => DialogResult = true;
}
