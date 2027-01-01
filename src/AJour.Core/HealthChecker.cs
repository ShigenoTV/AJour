using System.Globalization;
using System.Runtime.InteropServices;
using System.Xml.Linq;
using Microsoft.Win32;

namespace AJour;

public enum HealthState
{
    Ok,
    /// <summary>À savoir, sans gravité.</summary>
    Info,
    Warning,
    Problem,
    /// <summary>Windows n'a pas donné l'information : surtout ne pas afficher « tout va bien ».</summary>
    Unknown,
}

/// <summary>Un point vérifié, avec un conseil s'il y a quelque chose à faire.</summary>
/// <param name="Link">Écran de Windows à ouvrir pour agir, par exemple « ms-settings:windowsupdate ».</param>
public sealed record HealthCheck(string Name, HealthState State, string Detail, string? Advice = null, string? Link = null);

/// <summary>
/// Bilan de santé du PC, en lecture seule. Chaque contrôle est indépendant : un échec donne
/// « non vérifié » pour ce point seulement.
/// </summary>
public sealed class HealthChecker(SafetyManager safety)
{
    private const int CrashDays = 30;
    // La ligne de commande est compilée sans les cultures : on ne peut pas demander « fr-FR ».
    private static readonly NumberFormatInfo French = new() { NumberDecimalSeparator = "," };
    private const string WindowsVersionKey = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion";

    /// <summary>À appeler depuis un thread STA.</summary>
    public IReadOnlyList<HealthCheck> Run()
    {
        safety.Log("Vérification de l'état de santé du PC...");
        var checks = new List<HealthCheck>();
        void Add(string name, Func<IEnumerable<HealthCheck>> read)
        {
            try { checks.AddRange(read()); }
            catch (Exception ex)
            {
                safety.LogToFile($"Santé, {name} : {ex}", LogLevel.Warning);
                checks.Add(new HealthCheck(name, HealthState.Unknown, $"Non vérifié : {ex.Message}"));
            }
        }

        Add("Disques", Disks);
        Add("Espace libre", FreeSpace);
        Add("Mémoire", () => [Memory()]);
        Add("Plantages", () => [Crashes()]);
        Add("Erreurs matérielles", () => [HardwareErrors()]);
        Add("Périphériques", () => [Devices()]);
        Add("Antivirus", () => [Antivirus()]);
        Add("Pare-feu", () => [Firewall()]);
        Add("Puce de sécurité (TPM)", () => [Tpm()]);
        Add("Démarrage sécurisé", () => [SecureBoot()]);
        Add("Windows Update", () => [WindowsUpdate()]);
        Add("Redémarrage", () => [Restart()]);
        Add("Protection du système", () => [SystemProtection()]);

        safety.Log($"État de santé : {Summarize(checks)}");
        foreach (var check in checks.Where(c => c.State != HealthState.Ok)) safety.LogToFile($"{check.Name} [{check.State}] {check.Detail}");
        // Le plus grave d'abord ; l'ordre d'origine est gardé à gravité égale.
        return [.. checks.OrderBy(c => c.State switch
        {
            HealthState.Problem => 0, HealthState.Warning => 1, HealthState.Unknown => 2, HealthState.Info => 3, _ => 4,
        })];
    }

    public static string Summarize(IReadOnlyCollection<HealthCheck> checks)
    {
        int Of(HealthState state) => checks.Count(c => c.State == state);
        var parts = new List<string>();
        void Part(int n, string one, string many) { if (n > 0) parts.Add(n == 1 ? one : $"{n} {many}"); }
        Part(Of(HealthState.Problem), "1 problème", "problèmes");
        Part(Of(HealthState.Warning), "1 point à surveiller", "points à surveiller");
        Part(Of(HealthState.Unknown), "1 point non vérifié", "points non vérifiés");
        return parts.Count == 0 ? "aucun problème trouvé" : string.Join(", ", parts);
    }

    // ---- Matériel ------------------------------------------------------------------------

    private static IEnumerable<HealthCheck> Disks()
    {
        using var storage = Wmi.Connect(@"root\Microsoft\Windows\Storage");
        var checks = new List<HealthCheck>();
        foreach (var disk in Wmi.Query(storage, "SELECT * FROM MSFT_PhysicalDisk"))
        {
            long? wear = null, errors = null;
            try
            {
                using var counters = disk.CallObject("Associators_", "MSFT_PhysicalDiskToStorageReliabilityCounter");
                foreach (var counter in counters.Items())
                {
                    wear = ToLong(counter.TryGet("Wear"));
                    errors = ToLong(counter.TryGet("ReadErrorsUncorrected"));
                }
            }
            catch (Exception ex) when (ex is COMException or InvalidOperationException) { /* Tous les disques ne les donnent pas */ }
            checks.Add(JudgeDisk(disk.TryGetString("FriendlyName") ?? "Disque",
                ToLong(disk.TryGet("HealthStatus")), ToLong(disk.TryGet("MediaType")) == 4, wear, errors));
        }
        return checks.Count > 0 ? checks : throw new InvalidOperationException("aucun disque trouvé");
    }

    /// <param name="health">MSFT_PhysicalDisk.HealthStatus : 0 sain, 1 avertissement, 2 défaillant.</param>
    /// <param name="wear">Usure estimée par le disque, en pour cent. Propre aux SSD.</param>
    internal static HealthCheck JudgeDisk(string name, long? health, bool ssd, long? wear, long? errors)
    {
        const string backup = "Sauvegardez vos fichiers importants dès maintenant, puis prévoyez de remplacer ce disque.";
        string title = $"Disque {name}";
        string details = (ssd && wear is not null ? $", usure {wear} %" : "") + (errors > 0 ? $", {errors} erreur(s) de lecture non corrigée(s)" : "");
        return health switch
        {
            2 => new(title, HealthState.Problem, $"Défaillant selon Windows{details}", backup),
            1 => new(title, HealthState.Problem, $"Panne annoncée par le disque{details}", backup),
            0 when errors > 0 => new(title, HealthState.Warning, $"Sain selon Windows{details}", "Vérifiez que vos sauvegardes sont à jour et surveillez ce chiffre."),
            0 when ssd && wear >= 90 => new(title, HealthState.Warning, $"Sain selon Windows{details}", "Ce SSD approche de la fin de vie prévue. Gardez vos sauvegardes à jour."),
            0 => new(title, HealthState.Ok, $"Sain selon Windows{details}"),
            _ => new(title, HealthState.Unknown, $"Ce disque ne donne pas son état{details}"),
        };
    }

    private static IEnumerable<HealthCheck> FreeSpace() =>
        DriveInfo.GetDrives().Where(d => d.DriveType == DriveType.Fixed && d.IsReady)
            .Select(d => JudgeSpace(d.Name.TrimEnd('\\'), d.AvailableFreeSpace, d.TotalSize));

    internal static HealthCheck JudgeSpace(string drive, long free, long total)
    {
        const double go = 1 << 30;
        double percent = total == 0 ? 0 : 100.0 * free / total;
        string detail = string.Create(French, $"{free / go:0} Go libres sur {total / go:0} ({percent:0} %)");
        // Dix pour cent d'un disque de 4 To laissent encore de la marge : on regarde aussi la taille.
        var state = free < 5 * go ? HealthState.Problem : percent < 10 && free < 50 * go ? HealthState.Warning : HealthState.Ok;
        return new($"Espace libre sur {drive}", state, detail,
            state == HealthState.Ok ? null : "Libérez de la place : Windows et ses mises à jour en ont besoin.",
            state == HealthState.Ok ? null : "ms-settings:storagesense");
    }

    private static HealthCheck Memory()
    {
        using var services = Wmi.Connect(@"root\cimv2");
        foreach (var system in Wmi.Query(services, "SELECT TotalVisibleMemorySize, FreePhysicalMemory FROM Win32_OperatingSystem"))
            return JudgeMemory(ToLong(system.TryGet("FreePhysicalMemory")) ?? 0, ToLong(system.TryGet("TotalVisibleMemorySize")) ?? 0);
        throw new InvalidOperationException("information absente");
    }

    internal static HealthCheck JudgeMemory(long freeKb, long totalKb)
    {
        if (totalKb <= 0) throw new InvalidOperationException("information absente");
        double used = 100.0 * (totalKb - freeKb) / totalKb;
        string detail = string.Create(French, $"{used:0} % utilisés sur {totalKb / 1048576.0:0.#} Go");
        return used > 90
            ? new("Mémoire", HealthState.Warning, detail, "La mémoire est presque pleine : fermez les programmes inutiles. Si c'est fréquent, il en faudrait davantage.")
            : new("Mémoire", HealthState.Ok, detail);
    }

    private static HealthCheck Devices()
    {
        using var services = Wmi.Connect(@"root\cimv2");
        var names = new List<string>();
        foreach (var device in Wmi.Query(services, "SELECT Name, ConfigManagerErrorCode FROM Win32_PnPEntity WHERE ConfigManagerErrorCode <> 0"))
        {
            // 22 : désactivé volontairement ; 45 : débranché.
            if (ToLong(device.TryGet("ConfigManagerErrorCode")) is { } code and not (22 or 45))
                names.Add($"{device.TryGetString("Name") ?? "périphérique inconnu"} (code {code})");
        }
        return names.Count == 0
            ? new("Périphériques", HealthState.Ok, "Aucun périphérique en erreur")
            : new("Périphériques", HealthState.Warning, $"En erreur : {string.Join(", ", names)}", "Voyez l'onglet Périphériques pour les pilotes.");
    }

    // ---- Journal de Windows --------------------------------------------------------------

    private static HealthCheck Crashes() => JudgeCrashes(ReadEvents(
        "(Provider[@Name='Microsoft-Windows-WER-SystemErrorReporting'] and EventID=1001) or (Provider[@Name='Microsoft-Windows-Kernel-Power'] and EventID=41)"));

    internal static HealthCheck JudgeCrashes(IReadOnlyList<SystemEvent> events)
    {
        // Un écran bleu laisse aussi un événement 41 au redémarrage suivant : on ne le compte qu'une fois.
        var blue = events.Where(e => e.Id == 1001).ToList();
        int cuts = Math.Max(0, events.Count(e => e.Id == 41) - blue.Count);
        if (blue.Count + cuts == 0) return new("Plantages", HealthState.Ok, $"Aucun en {CrashDays} jours");

        var parts = new List<string>();
        if (blue.Count > 0) parts.Add($"{blue.Count} écran(s) bleu(s)" + (blue[0].Data is { } data ? $", dernier code {data.Split(' ')[0]}" : ""));
        if (cuts > 0) parts.Add($"{cuts} arrêt(s) brutal(aux)");
        string detail = $"{string.Join(", ", parts)} en {CrashDays} jours, le dernier le {events.Max(e => e.Time).ToLocalTime():dd/MM/yyyy à HH:mm}";
        return (blue.Count, cuts) switch
        {
            ( >= 3, _) => new("Plantages", HealthState.Problem, detail, "Des écrans bleus répétés viennent souvent d'un pilote, de la mémoire ou d'une surchauffe."),
            ( >= 1, _) or (_, >= 3) => new("Plantages", HealthState.Warning, detail, "Notez ce que vous faisiez à ce moment-là et surveillez si cela se répète."),
            _ => new("Plantages", HealthState.Info, detail, "Une coupure de courant ou un appui long sur le bouton d'alimentation suffit à l'expliquer."),
        };
    }

    private static HealthCheck HardwareErrors() => JudgeHardwareErrors(ReadEvents(
        "(Provider[@Name='disk'] and (EventID=7 or EventID=51)) or (Provider[@Name='Microsoft-Windows-Ntfs' or @Name='Ntfs'] and EventID=55) or (Provider[@Name='Microsoft-Windows-WHEA-Logger'] and (Level=1 or Level=2))"));

    internal static HealthCheck JudgeHardwareErrors(IReadOnlyList<SystemEvent> events)
    {
        if (events.Count == 0) return new("Erreurs matérielles", HealthState.Ok, $"Aucune dans le journal de Windows en {CrashDays} jours");
        int hardware = events.Count(e => e.Provider.Contains("WHEA", StringComparison.OrdinalIgnoreCase));
        int disk = events.Count - hardware;
        var parts = new List<string>();
        if (disk > 0) parts.Add($"{disk} erreur(s) de disque");
        if (hardware > 0) parts.Add($"{hardware} erreur(s) du processeur, de la mémoire ou de la carte mère");
        return new("Erreurs matérielles", HealthState.Warning, $"{string.Join(", ", parts)} en {CrashDays} jours",
            disk > 0 ? "Vérifiez vos sauvegardes, puis les câbles et l'état des disques." : "Si le processeur ou la mémoire sont overclockés, revenez aux réglages d'origine.");
    }

    internal sealed record SystemEvent(string Provider, int Id, DateTime Time, string? Data);

    /// <summary>Lit le journal « Système » avec wevtutil, l'outil de Windows. Le XML ne dépend pas de la langue.</summary>
    private static List<SystemEvent> ReadEvents(string filter)
    {
        string query = $"*[System[({filter}) and TimeCreated[timediff(@SystemTime) <= {CrashDays * 86400000L}]]]";
        var (code, output) = DriverInstaller.Run("wevtutil.exe", "qe", "System", $"/q:{query}", "/f:xml", "/rd:true", "/c:200");
        if (code != 0) throw new InvalidOperationException($"journal de Windows illisible (code {code})");
        return ParseEvents(output);
    }

    /// <summary>Du plus récent au plus ancien.</summary>
    internal static List<SystemEvent> ParseEvents(string xml)
    {
        XNamespace ns = "http://schemas.microsoft.com/win/2004/08/events/event";
        return [.. XElement.Parse($"<r>{xml}</r>").Elements(ns + "Event").Select(e =>
        {
            var system = e.Element(ns + "System")!;
            return new SystemEvent(
                (string?)system.Element(ns + "Provider")?.Attribute("Name") ?? "",
                (int)system.Element(ns + "EventID")!,
                DateTime.Parse((string)system.Element(ns + "TimeCreated")!.Attribute("SystemTime")!, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal),
                (string?)e.Element(ns + "EventData")?.Element(ns + "Data"));
        }).OrderByDescending(e => e.Time)];
    }

    // ---- Sécurité ------------------------------------------------------------------------

    private static HealthCheck Antivirus()
    {
        using var services = Wmi.Connect(@"root\SecurityCenter2");
        var products = new List<(string, long)>();
        foreach (var item in Wmi.Query(services, "SELECT displayName, productState FROM AntiVirusProduct"))
            products.Add((item.TryGetString("displayName") ?? "antivirus", ToLong(item.TryGet("productState")) ?? 0));
        return JudgeAntivirus(products);
    }

    /// <param name="products">Nom et productState : bit 0x1000 = actif, bit 0x10 = définitions périmées.</param>
    internal static HealthCheck JudgeAntivirus(IReadOnlyList<(string Name, long State)> products)
    {
        const string link = "windowsdefender:";
        var active = products.Where(p => (p.State & 0x1000) != 0).ToList();
        if (active.Count == 0)
            return new("Antivirus", HealthState.Problem, "Aucun antivirus actif", "Activez la protection en temps réel.", link);
        string names = string.Join(", ", active.Select(p => p.Name).Distinct());
        return active.All(p => (p.State & 0x10) != 0)
            ? new("Antivirus", HealthState.Warning, $"{names} est actif, mais ses définitions sont périmées", "Lancez une mise à jour de l'antivirus.", link)
            : new("Antivirus", HealthState.Ok, $"{names} est actif et à jour");
    }

    private static HealthCheck Firewall()
    {
        using var policy = ComObject.Create("HNetCfg.FwPolicy2");
        int current = policy.Call("CurrentProfileTypes") as int? ?? 0;
        // 1 = domaine, 2 = privé, 4 = public. Plusieurs peuvent être actifs à la fois.
        bool on = new[] { 1, 2, 4 }.Where(p => (current & p) != 0).All(p => policy.Call("FirewallEnabled", p) is true);
        return on
            ? new("Pare-feu", HealthState.Ok, "Le pare-feu de Windows est actif")
            : new("Pare-feu", HealthState.Warning, "Le pare-feu de Windows est désactivé", "Réactivez-le, sauf si un autre pare-feu protège ce PC.", "windowsdefender://network");
    }

    private static HealthCheck Tpm()
    {
        const string name = "Puce de sécurité (TPM)";
        using var services = Wmi.Connect(@"root\cimv2\Security\MicrosoftTpm");
        foreach (var tpm in Wmi.Query(services, "SELECT * FROM Win32_Tpm"))
        {
            string version = tpm.TryGetString("SpecVersion")?.Split(',')[0] ?? "?";
            return tpm.TryGet("IsEnabled_InitialValue") is true && tpm.TryGet("IsActivated_InitialValue") is true
                ? new(name, HealthState.Ok, $"TPM {version} actif")
                : new(name, HealthState.Warning, $"TPM {version} présent, mais inactif", "Activez-le dans le BIOS de la carte mère (fTPM chez AMD, PTT chez Intel).");
        }
        return new(name, HealthState.Warning, "Aucune puce TPM visible", "Windows 11 en demande une. Sur un PC récent, elle s'active dans le BIOS (fTPM chez AMD, PTT chez Intel).");
    }

    private static HealthCheck SecureBoot()
    {
        using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\SecureBoot\State");
        return key?.GetValue("UEFISecureBootEnabled") switch
        {
            1 => new("Démarrage sécurisé", HealthState.Ok, "Actif"),
            0 => new("Démarrage sécurisé", HealthState.Info, "Désactivé dans le BIOS", "Certains jeux en ligne et Windows 11 le recommandent."),
            _ => new("Démarrage sécurisé", HealthState.Info, "Non pris en charge par ce démarrage"),
        };
    }

    // ---- Windows -------------------------------------------------------------------------

    private static HealthCheck WindowsUpdate()
    {
        using var updates = ComObject.Create("Microsoft.Update.AutoUpdate");
        using var results = updates.CallObject("Results");
        return JudgeWindowsUpdate(results.TryGet("LastInstallationSuccessDate") as DateTime?, DateTime.UtcNow);
    }

    internal static HealthCheck JudgeWindowsUpdate(DateTime? last, DateTime now)
    {
        const string link = "ms-settings:windowsupdate";
        if (last is not { Year: > 2000 } date)
            return new("Windows Update", HealthState.Info, "Aucune installation connue", "Ouvrez Windows Update pour vérifier.", link);
        string detail = $"Dernière mise à jour installée le {date.ToLocalTime():dd/MM/yyyy}";
        return (now - date).TotalDays > 45
            ? new("Windows Update", HealthState.Warning, detail, "Windows publie des correctifs de sécurité chaque mois : lancez une recherche.", link)
            : new("Windows Update", HealthState.Ok, detail);
    }

    private static HealthCheck Restart()
    {
        bool pending = Exists(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\RebootPending")
            || Exists(@"SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update\RebootRequired");
        int days = (int)TimeSpan.FromMilliseconds(Environment.TickCount64).TotalDays;
        string uptime = days == 0 ? "Démarré depuis moins d'un jour" : $"Démarré depuis {days} jour(s)";
        return pending
            ? new("Redémarrage", HealthState.Warning, $"Windows attend un redémarrage. {uptime}", "Redémarrez pour terminer les mises à jour.")
            : days >= 14
                ? new("Redémarrage", HealthState.Info, uptime, "« Arrêter » ne suffit pas toujours : choisissez « Redémarrer » de temps en temps.")
                : new("Redémarrage", HealthState.Ok, $"Aucun redémarrage en attente. {uptime}");

        static bool Exists(string path)
        {
            using var key = Registry.LocalMachine.OpenSubKey(path);
            return key is not null;
        }
    }

    private static HealthCheck SystemProtection()
    {
        using var key = Registry.LocalMachine.OpenSubKey(WindowsVersionKey + @"\SystemRestore");
        return key?.GetValue("RPSessionInterval") is int and not 0
            ? new("Protection du système", HealthState.Ok, "Active : les points de restauration sont possibles")
            : new("Protection du système", HealthState.Warning, "Désactivée : aucun point de restauration possible",
                "AJour en a besoin pour installer des pilotes. Activez-la sur le disque C:.", ProtectionTool);
    }

    /// <summary>Le seul lien qui soit un programme, et non une adresse « ms-settings: ».</summary>
    public static string ProtectionTool => Path.Combine(Environment.SystemDirectory, "SystemPropertiesProtection.exe");

    // WMI donne les entiers de 64 bits sous forme de texte.
    private static long? ToLong(object? value) =>
        value is not null && long.TryParse(Convert.ToString(value, CultureInfo.InvariantCulture), out long number) ? number : null;
}
