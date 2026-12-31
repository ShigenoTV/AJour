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

    [Fact]
    public void ErreursWinget()
    {
        Assert.Contains("fermez-le", SoftwareErrors.Describe("InstallError", unchecked((int)0x8A150101), 0));
        Assert.Equal("échec de winget (InstallError), code de l'installateur 1603", SoftwareErrors.Describe("InstallError", 0, 1603));
    }
}
