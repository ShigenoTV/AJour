using Microsoft.Win32;

namespace AJour;

/// <summary>Carte mère, processeur et, sur un PC AMD, pilotes de chipset installés.</summary>
/// <param name="ChipsetVersion">Version de « AMD Chipset Software », ou null si absent.</param>
public sealed record PcInfo(string? Board, string? Processor, string? ChipsetVersion)
{
    private const string AmdDrivers = "https://www.amd.com/en/support/download/drivers.html";
    private static readonly string[] Am4Chipsets = ["B350", "X370", "B450", "X470", "B550", "X570"];

    public bool IsAmd => Processor?.Contains("AMD", StringComparison.OrdinalIgnoreCase) == true;

    /// <summary>
    /// Page officielle des pilotes de chipset, ou null hors AMD. AMD n'offre aucun service pour
    /// connaître la dernière version : AJour affiche la version installée et ouvre cette page.
    /// </summary>
    public string? ChipsetPage
    {
        get
        {
            if (!IsAmd) return null;
            // Le nom d'une carte mère contient son chipset, par exemple « B450 TOMAHAWK » ou « B450M ».
            string? chipset = Am4Chipsets.FirstOrDefault(c => Board?.Contains(c, StringComparison.OrdinalIgnoreCase) == true);
            return chipset is null ? AmdDrivers
                : $"https://www.amd.com/en/support/downloads/drivers.html/chipsets/am4/{chipset.ToLowerInvariant()}.html";
        }
    }

    public override string ToString() => string.Join(", ", new[]
    {
        Board is null ? null : $"Carte mère : {Board}",
        Processor,
        IsAmd ? $"pilotes de chipset AMD : {ChipsetVersion ?? "non trouvés"}" : null,
    }.OfType<string>());

    internal static PcInfo Read(ComObject services)
    {
        string? board = null, processor = null;
        foreach (var item in Wmi.Query(services, "SELECT Manufacturer, Product FROM Win32_BaseBoard"))
            board ??= $"{item.TryGetString("Manufacturer")} {item.TryGetString("Product")}".Trim();
        foreach (var item in Wmi.Query(services, "SELECT Name FROM Win32_Processor"))
            processor ??= item.TryGetString("Name")?.Trim();
        return new PcInfo(string.IsNullOrEmpty(board) ? null : board, processor, ReadChipsetVersion());
    }

    private static string? ReadChipsetVersion()
    {
        foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
        {
            using var hive = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
            using var programs = hive.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall");
            foreach (string name in programs?.GetSubKeyNames() ?? [])
            {
                using var program = programs!.OpenSubKey(name);
                if (program?.GetValue("DisplayName") is string title
                    && title.StartsWith("AMD Chipset Software", StringComparison.OrdinalIgnoreCase)
                    && program.GetValue("DisplayVersion") is string version) return version;
            }
        }
        return null;
    }
}
