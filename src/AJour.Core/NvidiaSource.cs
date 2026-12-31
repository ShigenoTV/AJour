using System.Diagnostics;
using System.Globalization;
using System.Text.Json;

namespace AJour;

/// <summary>
/// Recherche des pilotes GeForce directement chez NVIDIA, avec le service qu'utilise la page de
/// téléchargement de nvidia.com. Ce service répond en JSON, mais NVIDIA ne le documente pas : s'il
/// change, AJour le signale et le reste de l'analyse continue.
/// </summary>
/// <remarks>
/// La question posée est toujours la même (dernier pilote GeForce de bureau pour Windows 11) : rien
/// sur ce PC n'est envoyé. La réponse contient la liste des cartes prises en charge, où l'on
/// cherche ensuite la carte installée.
/// </remarks>
internal sealed class NvidiaSource(SafetyManager safety)
{
    public const string Name = "NVIDIA";
    private const string Signer = "NVIDIA Corporation";

    // osID 135 = Windows 11 ; psfid et pfid = série GeForce RTX 20, dont le pilote est commun aux séries suivantes.
    private const string LookupUrl =
        "https://gfwsl.geforce.com/services_toolkit/services/com/nvidia/services/AjaxDriverService.php" +
        "?func=DriverManualLookup&psfid=107&pfid=877&osID=135&languageCode=1033&beta=0&isWHQL=1&dltype=-1&dch=1&upCRD=0&sort1=0&numberOfResults=1";

    internal sealed record Release(string Version, DateOnly? Date, long? Size, Uri Download, IReadOnlyList<string> Products);

    private Release? _release;

    /// <summary>Le pilote proposé pour la carte NVIDIA de ce PC, ou null s'il n'y a rien à proposer.</summary>
    public UpdateInfo? Check(IReadOnlyList<DriverInfo> drivers)
    {
        var card = drivers.FirstOrDefault(IsNvidiaCard);
        if (card is null) return null;

        safety.Log($"Recherche du pilote de la carte {card.Name} chez NVIDIA...");
        using var http = CreateClient(TimeSpan.FromSeconds(30));
        _release = Parse(http.GetStringAsync(LookupUrl).GetAwaiter().GetResult());
        var update = Compare(card, _release);
        safety.Log(update is not null ? $"NVIDIA propose la version {_release.Version}."
            : !Supports(_release, card.Name) ? $"NVIDIA : {card.Name} n'est pas couverte par le pilote de bureau {_release.Version}, rien n'est proposé."
            : $"NVIDIA : le pilote installé est à jour (dernière version : {_release.Version}).");
        return update;
    }

    internal static bool IsNvidiaCard(DriverInfo device) =>
        string.Equals(device.DeviceClass, "Display", StringComparison.OrdinalIgnoreCase)
        && device.HardwareIds.Any(id => id.Contains("VEN_10DE", StringComparison.OrdinalIgnoreCase));

    internal static UpdateInfo? Compare(DriverInfo card, Release release)
    {
        if (!Supports(release, card.Name)) return null;
        string? installed = ToNvidiaVersion(card.Version);
        if (installed is not null && Version.Parse(installed) >= Version.Parse(release.Version)) return null;
        return new UpdateInfo
        {
            UpdateId = $"nvidia-{release.Version}",
            Source = Name,
            Title = $"NVIDIA GeForce Game Ready {release.Version}",
            Provider = "NVIDIA",
            DriverClass = card.DeviceClass,
            HardwareId = card.HardwareIds.FirstOrDefault(),
            Date = release.Date,
            VersionFromTitle = release.Version,
            MaxSizeBytes = release.Size,
            EulaAccepted = true, // La licence est présentée par l'installateur de NVIDIA.
            OpensInstaller = true,
            InstalledDevice = card.Name,
            InstalledDeviceId = card.DeviceId,
            InstalledVersion = installed ?? card.Version,
            InstalledDate = card.Date,
            Comparison = installed is null ? UpdateComparison.Unknown : UpdateComparison.Newer,
        };
    }

    /// <summary>Windows note « 32.0.16.2147 » la version que NVIDIA appelle « 621.47 ».</summary>
    internal static string? ToNvidiaVersion(string? windowsVersion)
    {
        if (!Version.TryParse(windowsVersion, out var v) || v.Revision < 0) return null;
        string digits = $"{v.Build}{v.Revision:0000}";
        return digits.Length < 5 ? null : $"{digits[^5..^2]}.{digits[^2..]}";
    }

    internal static Release Parse(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var info = document.RootElement.GetProperty("IDS")[0].GetProperty("downloadInfo");
            string Text(string name) => Uri.UnescapeDataString(info.GetProperty(name).GetString() ?? "");

            string version = Text("Version");
            var download = new Uri(Text("DownloadURL"));
            if (!System.Version.TryParse(version, out _)) throw new FormatException("version illisible");
            if (!IsNvidiaDownload(download)) throw new FormatException($"adresse de téléchargement inattendue ({download.Host})");
            return new Release(
                version,
                DateOnly.TryParseExact(Text("ReleaseDateTime"), "ddd MMM dd, yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? date : null,
                ParseSize(Text("DownloadURLFileSize")),
                download,
                [.. info.GetProperty("series").EnumerateArray()
                    .SelectMany(s => s.GetProperty("products").EnumerateArray())
                    .Select(p => Uri.UnescapeDataString(p.GetProperty("productName").GetString() ?? ""))]);
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or FormatException
                                      or InvalidOperationException or IndexOutOfRangeException)
        {
            throw new InvalidOperationException($"réponse de NVIDIA inattendue ({ex.Message})", ex);
        }
    }

    internal static bool IsNvidiaDownload(Uri url) =>
        url.Scheme == Uri.UriSchemeHttps && url.Host.EndsWith(".download.nvidia.com", StringComparison.OrdinalIgnoreCase);

    internal static long? ParseSize(string text) =>
        text.Split(' ') is [var number, var unit]
        && double.TryParse(number, NumberStyles.Float, CultureInfo.InvariantCulture, out double value)
            ? unit switch { "GB" => (long)(value * 1073741824), "MB" => (long)(value * 1048576), _ => null }
            : null;

    private static bool Supports(Release release, string card) =>
        release.Products.Any(p => ShortName(p).Equals(ShortName(card), StringComparison.OrdinalIgnoreCase));

    // NVIDIA écrit tantôt « NVIDIA GeForce RTX 4090 », tantôt « GeForce RTX 2080 Ti ».
    private static string ShortName(string name) =>
        name.StartsWith("NVIDIA ", StringComparison.OrdinalIgnoreCase) ? name[7..].Trim() : name.Trim();

    /// <summary>Télécharge le pilote trouvé par <see cref="Check"/> et vérifie qu'il est bien signé par NVIDIA.</summary>
    /// <param name="percent">Appelé à chaque nouveau pour cent téléchargé.</param>
    /// <returns>Le chemin de l'installateur, prêt à être lancé.</returns>
    public string Download(string folder, Action<int>? percent)
    {
        var release = _release ?? throw new InvalidOperationException("lancez d'abord une recherche");
        string path = Path.Combine(folder, $"nvidia-{release.Version}.exe");
        safety.Log($"Téléchargement : {release.Download}");

        using (var http = CreateClient(Timeout.InfiniteTimeSpan))
        using (var response = http.GetAsync(release.Download, HttpCompletionOption.ResponseHeadersRead).GetAwaiter().GetResult())
        {
            response.EnsureSuccessStatusCode();
            long? expected = response.Content.Headers.ContentLength;
            using var source = response.Content.ReadAsStream();
            using var target = File.Create(path);
            byte[] buffer = new byte[1 << 20];
            long done = 0;
            int last = -1;
            while (true)
            {
                // Une connexion figée ne doit pas bloquer AJour pour toujours.
                using var stalled = new CancellationTokenSource(TimeSpan.FromMinutes(1));
                int read;
                try { read = source.ReadAsync(buffer, stalled.Token).AsTask().GetAwaiter().GetResult(); }
                catch (OperationCanceledException) { throw new IOException("NVIDIA ne répond plus"); }
                if (read == 0) break;
                target.Write(buffer, 0, read);
                done += read;
                if (expected > 0 && (int)(done * 100 / expected) is var now && now != last) percent?.Invoke(last = now);
            }
            if (expected is not null && done != expected) throw new IOException("téléchargement incomplet");
        }

        safety.Log($"SHA-256 {DriverInstaller.ComputeSha256(path)}  {Path.GetFileName(path)}");
        Authenticode.Require(path, Signer);
        safety.Log($"Signature numérique valide : {Signer}.");
        return path;
    }

    /// <summary>
    /// Ouvre l'installateur de NVIDIA et attend sa fermeture. Le résultat est jugé sur la version
    /// réellement installée ensuite, et non sur le code de sortie, que NVIDIA ne documente pas.
    /// </summary>
    public InstallResult Install(UpdateInfo update, string installer)
    {
        safety.Log($"Ouverture de l'installateur : {update.Title}");
        using (var process = Process.Start(new ProcessStartInfo(installer) { UseShellExecute = false })
            ?? throw new InvalidOperationException("l'installateur n'a pas démarré"))
        {
            process.WaitForExit();
            safety.Log($"Installateur NVIDIA fermé (code {process.ExitCode}).");
        }
        string? now = ToNvidiaVersion(new DriverScanner(safety).Scan()
            .FirstOrDefault(d => d.DeviceId.Equals(update.InstalledDeviceId, StringComparison.OrdinalIgnoreCase))?.Version);
        bool ok = now is not null && Version.Parse(now) >= Version.Parse(update.VersionFromTitle!);
        string message = ok ? $"version {now} installée"
            : $"l'installateur s'est fermé, mais la version active est toujours {now ?? "inconnue"}. S'il a demandé un redémarrage, redémarrez puis relancez l'analyse";
        safety.Log($"{update.Title} : {message}", ok ? LogLevel.Info : LogLevel.Warning);
        return new InstallResult(update.Title, ok ? InstallStatus.Success : InstallStatus.Failed, message, update.UpdateId);
    }

    private static HttpClient CreateClient(TimeSpan timeout)
    {
        var http = new HttpClient { Timeout = timeout };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AJour");
        return http;
    }
}
