namespace AJour;

/// <summary>Téléchargement d'un gros fichier, avec avancement et détection d'une connexion figée.</summary>
internal static class Downloader
{
    public static HttpClient CreateClient(TimeSpan timeout)
    {
        var http = new HttpClient { Timeout = timeout };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AJour");
        return http;
    }

    /// <param name="percent">Appelé à chaque nouveau pour cent téléchargé.</param>
    public static void Save(Uri url, string path, Action<int>? percent)
    {
        using var http = CreateClient(Timeout.InfiniteTimeSpan);
        using var response = http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead).GetAwaiter().GetResult();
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
            catch (OperationCanceledException) { throw new IOException("le serveur ne répond plus"); }
            if (read == 0) break;
            target.Write(buffer, 0, read);
            done += read;
            if (expected > 0 && (int)(done * 100 / expected) is var now && now != last) percent?.Invoke(last = now);
        }
        if (expected is not null && done != expected) throw new IOException("téléchargement incomplet");
    }
}
