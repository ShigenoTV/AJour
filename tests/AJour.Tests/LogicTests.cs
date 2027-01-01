using Xunit;

namespace AJour.Tests;

/// <summary>Tests de la logique pure : ils ne touchent ni à WMI, ni à Windows Update.</summary>
public class LogicTests
{
    private static DriverInfo Device(string name, string? version, DateOnly? date, params string[] ids) =>
        new() { DeviceId = name, Name = name, Status = "OK", Version = version, Date = date, HardwareIds = ids };

    private static UpdateInfo Update(string id, UpdateComparison comparison = UpdateComparison.Newer) =>
        new() { UpdateId = id, Title = id, Comparison = comparison };

    [Theory]
    [InlineData("20240131000000.000000+000", "2024-01-31")]
    [InlineData("20240131000000.******+***", "2024-01-31")]
    [InlineData("20241399", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void DateWmi(string? input, string? expected) =>
        Assert.Equal(expected, DriverScanner.ParseWmiDate(input)?.ToString("yyyy-MM-dd"));

    [Theory]
    [InlineData("Intel - Net - 23.60.1.2", "23.60.1.2")]
    [InlineData("Realtek Driver Update (6.0.9514.1)", "6.0.9514.1")]
    [InlineData("HP Inc. - Firmware", null)]
    public void VersionDansLeTitre(string title, string? expected) =>
        Assert.Equal(expected, UpdateChecker.ParseVersion(title));

    [Theory]
    [InlineData(2024, UpdateComparison.Newer)]
    [InlineData(2023, UpdateComparison.SameDate)]
    [InlineData(2022, UpdateComparison.Older)]
    public void ComparaisonParDate(int year, UpdateComparison expected)
    {
        var installed = new[] { Device("carte", "1.0", new(2023, 1, 1), @"PCI\VEN_8086&DEV_1") };
        var (device, result) = UpdateChecker.Compare(@"pci\ven_8086&dev_1", new DateOnly(year, 1, 1), installed);
        Assert.Equal("carte", device!.Name);
        Assert.Equal(expected, result);
    }

    [Fact]
    public void PeripheriqueSansPilotePrioritaire()
    {
        var installed = new[] { Device("a", "1.0", new(2025, 1, 1), "X"), Device("b", null, null, "X") };
        var (device, result) = UpdateChecker.Compare("X", new DateOnly(2024, 1, 1), installed);
        Assert.Equal(("b", UpdateComparison.MissingDriver), (device!.Name, result));
    }

    [Fact]
    public void ComparaisonImpossible()
    {
        var installed = new[] { Device("a", "1.0", null, "X") };
        Assert.Equal(UpdateComparison.Unknown, UpdateChecker.Compare("X", new DateOnly(2024, 1, 1), installed).Result);
        Assert.Equal(UpdateComparison.Unknown, UpdateChecker.Compare("Y", null, installed).Result);
        Assert.Equal(UpdateComparison.Unknown, UpdateChecker.Compare(null, null, installed).Result);
    }

    [Theory]
    [InlineData(0, InstallStatus.Success)]
    [InlineData(259, InstallStatus.NothingToDo)]
    [InlineData(3010, InstallStatus.RebootRequired)]
    [InlineData(1641, InstallStatus.RebootRequired)]
    [InlineData(5, InstallStatus.Failed)]
    public void CodesPnpUtil(int code, InstallStatus expected) =>
        Assert.Equal(expected, DriverInstaller.InterpretPnpUtil(code).Status);

    [Theory]
    [InlineData("[Version]\r\nCatalogFile = a.cat\r\n", true)]
    [InlineData("[Version]\r\nCatalogFile.NTamd64=a.cat", true)]
    [InlineData("[Version]\r\n;CatalogFile=a.cat", false)]
    [InlineData("[Version]\r\nCatalogFile=\r\nClass=Net", false)]
    public void CatalogueDansInf(string inf, bool expected) =>
        Assert.Equal(expected, DriverInstaller.DeclaresCatalog(inf));

    [Theory]
    [InlineData("--exporter x")]
    [InlineData("scan --export")]
    [InlineData("scan --apply")]
    [InlineData("install --apply")]
    [InlineData("install --all --id a --apply")]
    [InlineData("install-package a.zip")]
    [InlineData("install-package a.zip --sha256 abc")]
    [InlineData("supprimer")]
    [InlineData("apps --all")]
    [InlineData("apps-install --apply")]
    public void ArgumentsRefuses(string line) =>
        Assert.Throws<ArgumentException>(() => Options.Parse(line.Split(' ')));

    [Fact]
    public void SimulationParDefaut()
    {
        Assert.Equal("scan", Options.Parse([]).Command);
        Assert.Equal("drivers.json", Options.Parse(["--export", "drivers.json"]).ExportPath);
        Assert.False(Options.Parse(["install", "--all"]).Apply);
    }

    [Fact]
    public void SelectionDesMisesAJour()
    {
        UpdateInfo[] list = [Update("aa11"), Update("aa22"), Update("bb33", UpdateComparison.Older)];
        Assert.Equal(["aa11", "aa22"], Options.Parse(["install", "--all"]).Select(list).Select(u => u.UpdateId));
        Assert.Equal(["bb33"], Options.Parse(["install", "--id", "BB"]).Select(list).Select(u => u.UpdateId));
        Assert.Throws<ArgumentException>(() => Options.Parse(["install", "--id", "aa"]).Select(list));
        Assert.Throws<ArgumentException>(() => Options.Parse(["install", "--id", "zz"]).Select(list));
    }

    [Fact]
    public void TableauTronqueALaLargeur()
    {
        var lines = ConsoleTable.Format(["Nom", "Valeur"], [[new string('x', 100), null]], 40).ToList();
        Assert.All(lines, l => Assert.True(l.Length <= 40));
        Assert.EndsWith("-", lines[2]);
    }

    [Fact]
    public void ExportJsonLisible()
    {
        var report = new ExportReport(DateTimeOffset.UnixEpoch, "Windows", [Device("Périphérique", "1.0", new(2024, 1, 2), @"PCI\VEN_1&DEV_2")], [Update("a")]);
        string json = System.Text.Json.JsonSerializer.Serialize(report, ReportJsonContext.Readable.ExportReport);
        Assert.Contains("\"name\": \"Périphérique\"", json);
        Assert.Contains("VEN_1&DEV_2", json);
        Assert.Contains("\"date\": \"2024-01-02\"", json);
        Assert.Contains("\"comparison\": \"Newer\"", json);
    }

    [Fact]
    public void MisesAJourIgnorees()
    {
        var plain = Update("a") with { EulaAccepted = true };
        Assert.Null(UpdateService.SkipReason(plain, acceptEula: false));
        Assert.NotNull(UpdateService.SkipReason(plain with { EulaAccepted = false }, acceptEula: false));
        Assert.Null(UpdateService.SkipReason(plain with { EulaAccepted = false }, acceptEula: true));
        Assert.NotNull(UpdateService.SkipReason(plain with { CanRequestUserInput = true }, acceptEula: true));
    }

    [Theory]
    [InlineData("Display", "Cartes graphiques")]
    [InlineData("net", "Réseau")]
    [InlineData("ClasseInconnue", DeviceCategories.Unknown)]
    [InlineData(null, DeviceCategories.Unknown)]
    public void Categories(string? deviceClass, string expected)
    {
        Assert.Equal(expected, DeviceCategories.Of(deviceClass));
        Assert.True(DeviceCategories.Rank(expected) >= 0);
    }

    [Fact]
    public void SelectionDesLogiciels()
    {
        SoftwareUpdate[] list =
        [
            new() { Id = "Mozilla.Firefox", Name = "Firefox", InstalledVersion = "1.0", AvailableVersion = "2.0" },
            new() { Id = "Inconnu.Version", Name = "X", AvailableVersion = "2.0" },
        ];
        Assert.Equal(["Mozilla.Firefox"], Options.Parse(["apps-install", "--all"]).Select(list).Select(u => u.Id));
        Assert.Equal(["Inconnu.Version"], Options.Parse(["apps-install", "--id", "inconnu.version"]).Select(list).Select(u => u.Id));
        Assert.Throws<ArgumentException>(() => Options.Parse(["apps-install", "--id", "Mozilla"]).Select(list));
    }

    [Theory]
    [InlineData("32.0.16.2147", "621.47")]
    [InlineData("31.0.15.1694", "516.94")]
    [InlineData("32.0.15.684", "506.84")]
    [InlineData("1.2", null)]
    [InlineData(null, null)]
    public void VersionNvidia(string? windows, string? expected) => Assert.Equal(expected, NvidiaSource.ToNvidiaVersion(windows));

    private const string NvidiaAnswer = """
        {"Success":"1","IDS":[{"downloadInfo":{"Version":"621.47","ReleaseDateTime":"Tue Dec 01, 2026","DownloadURLFileSize":"1.04 GB",
        "DownloadURL":"https://us.download.nvidia.com/Windows/621.47/pilote.exe","series":[
        {"seriesname":"GeForce%20RTX%2040%20Series","products":[{"productName":"NVIDIA%20GeForce%20RTX%204090"}]},
        {"seriesname":"GeForce%20RTX%2020%20Series","products":[{"productName":"GeForce%20RTX%202080%20Ti"},{"productName":"GeForce%20RTX%202080"}]}]}}]}
        """;

    private static DriverInfo Card(string name, string version) =>
        Device(name, version, null, @"PCI\VEN_10DE&DEV_1E07") with { DeviceClass = "Display" };

    [Theory]
    [InlineData("NVIDIA GeForce RTX 2080 Ti", "32.0.16.1047", true)]
    [InlineData("NVIDIA GeForce RTX 4090", "32.0.16.1047", true)]
    [InlineData("NVIDIA GeForce RTX 2080 Ti", "32.0.16.2147", false)] // Déjà à jour
    [InlineData("NVIDIA GeForce RTX 2080 Ti", "32.0.16.2210", false)] // Plus récent que l'officiel
    [InlineData("NVIDIA GeForce GTX 1080 Ti", "32.0.15.8000", false)] // Carte non couverte
    public void PiloteNvidia(string name, string version, bool offered)
    {
        var card = Card(name, version);
        Assert.True(NvidiaSource.IsNvidiaCard(card));
        var update = NvidiaSource.Compare(card, NvidiaSource.Parse(NvidiaAnswer));
        Assert.Equal(offered, update is not null);
        if (update is null) return;
        Assert.Equal((UpdateComparison.Newer, new DateOnly(2026, 12, 1), card.DeviceId), (update.Comparison, update.Date, update.InstalledDeviceId));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("<html>")]
    [InlineData("""{"IDS":[]}""")]
    public void ReponseNvidiaInattendue(string json) => Assert.Throws<InvalidOperationException>(() => NvidiaSource.Parse(json));

    [Theory]
    [InlineData("https://us.download.nvidia.com/a.exe", true)]
    [InlineData("http://us.download.nvidia.com/a.exe", false)]
    [InlineData("https://download.nvidia.com.exemple.org/a.exe", false)]
    public void AdresseNvidia(string url, bool expected) => Assert.Equal(expected, NvidiaSource.IsNvidiaDownload(new Uri(url)));

    [Theory]
    [InlineData("MSI B450 TOMAHAWK (MS-7C02)", "AMD Ryzen 7 2700X", "/chipsets/am4/b450.html")]
    [InlineData("Marque inconnue", "AMD Ryzen 7 2700X", "/download/drivers.html")]
    [InlineData("ASUS Z390", "Intel(R) Core(TM) i7", null)]
    public void PageChipset(string board, string processor, string? expected)
    {
        string? page = new PcInfo(board, processor, null).ChipsetPage;
        if (expected is null) Assert.Null(page);
        else Assert.EndsWith(expected, page);
    }

    [Fact]
    public void LogicielsIgnores()
    {
        string folder = Directory.CreateTempSubdirectory("ajour-test").FullName, path = Path.Combine(folder, "ignores.json");
        try
        {
            SoftwareUpdate Offer(string id, string version) => new() { Id = id, Name = id, AvailableVersion = version };
            var list = new IgnoreList(path);
            list.Add("Mozilla.Firefox", "2.0");
            list.Add("MongoDB.Server", IgnoreList.AllVersions);

            var reread = new IgnoreList(path);
            Assert.True(reread.Contains(Offer("mozilla.firefox", "2.0")));
            Assert.False(reread.Contains(Offer("Mozilla.Firefox", "2.1"))); // La version suivante est de nouveau proposée
            Assert.True(reread.Contains(Offer("MongoDB.Server", "9.9")));
            reread.Remove("MongoDB.Server");
            Assert.False(new IgnoreList(path).Contains(Offer("MongoDB.Server", "9.9")));

            File.WriteAllText(path, "abîmé");
            Assert.False(new IgnoreList(path).Contains(Offer("Mozilla.Firefox", "2.0")));
        }
        finally { Directory.Delete(folder, true); }
    }

    [Theory]
    [InlineData("1.3.3.0", "1.3.3.0", true)] // Cas réel : SteelSeries, seule la date changeait
    [InlineData("1.3.4.0", "1.3.3.0", false)]
    [InlineData(null, "1.3.3.0", false)]
    [InlineData(null, null, false)]
    public void VersionDejaInstallee(string? offered, string? installed, bool expected) =>
        Assert.Equal(expected, UpdateChecker.IsSameVersion(Update("a") with { VersionFromTitle = offered, InstalledVersion = installed }));

    // ---- État de santé ----

    [Theory]
    [InlineData(0L, 5L, 0L, HealthState.Ok)]
    [InlineData(0L, 95L, 0L, HealthState.Warning)]
    [InlineData(0L, null, 3L, HealthState.Warning)]
    [InlineData(1L, null, null, HealthState.Problem)]
    [InlineData(2L, null, null, HealthState.Problem)]
    [InlineData(5L, null, null, HealthState.Unknown)]
    [InlineData(null, null, null, HealthState.Unknown)] // Jamais « tout va bien » sans information
    public void SanteDisque(long? health, long? wear, long? errors, HealthState expected) =>
        Assert.Equal(expected, HealthChecker.JudgeDisk("X", health, true, wear, errors).State);

    [Theory]
    [InlineData(3, 500, HealthState.Problem)]
    [InlineData(20, 500, HealthState.Warning)]
    [InlineData(200, 4000, HealthState.Ok)]
    [InlineData(100, 500, HealthState.Ok)]
    public void SanteEspace(long freeGb, long totalGb, HealthState expected) =>
        Assert.Equal(expected, HealthChecker.JudgeSpace("C:", freeGb << 30, totalGb << 30).State);

    [Fact]
    public void SanteMemoire()
    {
        Assert.Equal(new("Mémoire", HealthState.Ok, "50 % utilisés sur 15,3 Go"), HealthChecker.JudgeMemory(8_000_000, 16_000_000));
        Assert.Equal(HealthState.Warning, HealthChecker.JudgeMemory(1_000_000, 16_000_000).State);
        Assert.Throws<InvalidOperationException>(() => HealthChecker.JudgeMemory(0, 0));
    }

    private static string WindowsEvent(string provider, int id, string time, string data = "") =>
        $"<Event xmlns='http://schemas.microsoft.com/win/2004/08/events/event'><System><Provider Name='{provider}'/><EventID Qualifiers='0'>{id}</EventID>"
        + $"<TimeCreated SystemTime='{time}'/></System><EventData><Data Name='param1'>{data}</Data></EventData></Event>";

    [Theory]
    [InlineData(0, 0, HealthState.Ok)]
    [InlineData(0, 1, HealthState.Info)]
    [InlineData(0, 3, HealthState.Warning)]
    [InlineData(1, 1, HealthState.Warning)]
    [InlineData(3, 3, HealthState.Problem)]
    public void SantePlantages(int blue, int restarts, HealthState expected)
    {
        string xml = string.Concat(Enumerable.Range(1, blue).Select(i => WindowsEvent("Microsoft-Windows-WER-SystemErrorReporting", 1001, $"2026-12-0{i}T10:00:00.1234567Z", "0x0000007e (0x1, 0x2)")))
            + string.Concat(Enumerable.Range(1, restarts).Select(i => WindowsEvent("Microsoft-Windows-Kernel-Power", 41, $"2026-12-0{i}T09:59:00.0000000Z")));
        var check = HealthChecker.JudgeCrashes(HealthChecker.ParseEvents(xml));
        Assert.Equal(expected, check.State);
        if (blue > 0) Assert.Contains("dernier code 0x0000007e en", check.Detail);
        if (blue == restarts) Assert.DoesNotContain("brutal", check.Detail);
    }

    [Fact]
    public void SanteSecuriteEtWindows()
    {
        Assert.Equal(HealthState.Ok, HealthChecker.JudgeAntivirus([("Windows Defender", 397568)]).State); // 0x61100
        Assert.Equal(HealthState.Warning, HealthChecker.JudgeAntivirus([("Windows Defender", 397584)]).State); // 0x61110
        Assert.Equal(HealthState.Problem, HealthChecker.JudgeAntivirus([("Windows Defender", 393472)]).State); // 0x60100
        Assert.Equal(HealthState.Problem, HealthChecker.JudgeAntivirus([]).State);
        var now = new DateTime(2027, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        Assert.Equal(HealthState.Ok, HealthChecker.JudgeWindowsUpdate(now.AddDays(-10), now).State);
        Assert.Equal(HealthState.Warning, HealthChecker.JudgeWindowsUpdate(now.AddDays(-60), now).State);
        Assert.Equal(HealthState.Info, HealthChecker.JudgeWindowsUpdate(new DateTime(1899, 12, 30), now).State);
    }

    // ---- Mise à jour d'AJour ----

    private static string GitHubAnswer(string url, string digest) =>
        $$"""{"tag_name":"v0.6.0","assets":[{"name":"AJour.Cli.exe"},{"name":"AJour.exe","browser_download_url":"{{url}}","digest":"{{digest}}"}]}""";

    [Fact]
    public void NouvelleVersion()
    {
        const string url = "https://github.com/ShigenoTV/AJour/releases/download/v0.6.0/AJour.exe";
        string digest = "sha256:" + new string('a', 64);
        var release = SelfUpdater.Parse(GitHubAnswer(url, digest));
        Assert.Equal((new Version(0, 6, 0), new string('a', 64)), (release.Version, release.Sha256));
        Assert.Throws<InvalidOperationException>(() => SelfUpdater.Parse(GitHubAnswer("https://exemple.org/AJour.exe", digest)));
        Assert.Throws<InvalidOperationException>(() => SelfUpdater.Parse(GitHubAnswer(url, "")));
        Assert.Throws<InvalidOperationException>(() => SelfUpdater.Parse("{}"));
    }

    [Fact]
    public void RemplacementDuProgramme()
    {
        string folder = Directory.CreateTempSubdirectory("ajour-test").FullName;
        try
        {
            string source = Path.Combine(folder, "nouveau.exe"), target = Path.Combine(folder, "AJour.exe");
            File.WriteAllText(source, "nouveau");
            File.WriteAllText(target, "ancien");
            SelfUpdater.Replace(source, target);
            Assert.Equal("nouveau", File.ReadAllText(target));
            Assert.Equal(2, Directory.GetFiles(folder).Length);
        }
        finally { Directory.Delete(folder, true); }
    }

    [Theory]
    [InlineData("Temp", "AJour-0123456789abcdef0123456789abcdef", true)]
    [InlineData("Temp", "Autre", false)]
    [InlineData("System32", "AJour-0123456789abcdef0123456789abcdef", false)]
    public void DossierEffacable(string parent, string name, bool expected)
    {
        string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        Assert.Equal(expected, SelfUpdater.IsStagingFolder(Path.Combine(windows, parent, name)));
    }

    [Fact]
    public void ErreursWinget()
    {
        Assert.Contains("fermez-le", SoftwareErrors.Describe("InstallError", unchecked((int)0x8A150101), 0));
        Assert.Equal("échec de winget (InstallError), code de l'installateur 1603", SoftwareErrors.Describe("InstallError", 0, 1603));
    }
}
