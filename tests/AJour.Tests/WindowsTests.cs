using Xunit;

namespace AJour.Tests;

/// <summary>Tests qui demandent un vrai Windows ou Internet. Exclus par défaut : dotnet test --filter Reel=oui</summary>
[Trait("Reel", "oui")]
public class WindowsTests
{
    [Fact]
    public void SignatureNumerique()
    {
        string dotnet = Environment.ProcessPath!; // testhost.exe ou dotnet.exe, signé par Microsoft
        string copy = Path.GetTempFileName();
        try
        {
            Authenticode.Require(dotnet, "Microsoft Corporation");
            Assert.Contains("au lieu de", Assert.Throws<InvalidOperationException>(() => Authenticode.Require(dotnet, "NVIDIA Corporation")).Message);

            byte[] bytes = File.ReadAllBytes(dotnet);
            bytes[bytes.Length / 2] ^= 0xFF;
            File.WriteAllBytes(copy, bytes);
            Assert.Contains("refusée", Assert.Throws<InvalidOperationException>(() => Authenticode.Require(copy, "Microsoft Corporation")).Message);
        }
        finally { File.Delete(copy); }
    }

    /// <summary>Une vieille version fictive sur une RTX 2080 Ti : NVIDIA doit proposer mieux.</summary>
    [Fact]
    public void RechercheChezNvidia()
    {
        using var safety = new SafetyManager();
        var card = new DriverInfo
        {
            DeviceId = "test", Name = "NVIDIA GeForce RTX 2080 Ti", DeviceClass = "Display", Status = "OK",
            Version = "31.0.15.1694", HardwareIds = [@"PCI\VEN_10DE&DEV_1E07"],
        };
        var source = new NvidiaSource(safety);
        var update = source.Check([card]);
        Assert.NotNull(update);
        Assert.Equal(UpdateComparison.Newer, update.Comparison);

        // Plus de 1 Go : seulement à la demande.
        if (Environment.GetEnvironmentVariable("AJOUR_TELECHARGER") != "1") return;
        string folder = Directory.CreateTempSubdirectory("ajour-nvidia").FullName;
        try { Assert.True(new System.IO.FileInfo(source.Download(folder, null)).Length > 500_000_000); }
        finally { Directory.Delete(folder, true); }
    }
}
