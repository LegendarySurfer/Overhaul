using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;

namespace Overhaul.Services;

/// <summary>Consultas y descargas web compartidas. Se identifica como Overhaul (GitHub lo exige).</summary>
public static class Web
{
    public static HttpClient Client { get; } = Create(followRedirects: true);

    private static readonly HttpClient NoRedirects = Create(followRedirects: false);

    private static HttpClient Create(bool followRedirects)
    {
        // Los límites de tiempo van por cancelación: una descarga grande puede durar minutos.
        var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = followRedirects }) { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Overhaul", AppInfo.Version));
        return client;
    }

    public static async Task<string> GetStringAsync(string url, CancellationToken token, int timeoutSeconds = 30)
    {
        using var timeout = WithTimeout(token, timeoutSeconds);
        return await Client.GetStringAsync(url, timeout.Token);
    }

    /// <summary>
    /// Una página web pidiéndola como un navegador: las de algunos fabricantes (NVIDIA, AMD) no responden o devuelven otra
    /// página a los programas que no se identifican así.
    /// </summary>
    public static async Task<string> GetPageAsync(string url, CancellationToken token, int timeoutSeconds = 30)
    {
        using var timeout = WithTimeout(token, timeoutSeconds);
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.UserAgent.ParseAdd(BrowserAgent);
        request.Headers.Accept.ParseAdd("text/html,application/xhtml+xml");
        using var response = await Client.SendAsync(request, timeout.Token);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync(timeout.Token);
    }

    private const string BrowserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/140.0 Safari/537.36";

    /// <summary>A dónde redirige una dirección (por ejemplo, releases/latest de GitHub apunta a la última versión).</summary>
    public static async Task<Uri?> GetRedirectAsync(string url, CancellationToken token)
    {
        using var timeout = WithTimeout(token, 20);
        using var response = await NoRedirects.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        return response.Headers.Location is { } location ? new Uri(new Uri(url), location) : null;
    }

    /// <summary>
    /// Descarga a un archivo e informa del progreso (bytes descargados y total, si se conoce) unas cinco veces por segundo.
    /// Devuelve el SHA-256 del archivo en minúsculas. Algunas webs (AMD) solo dejan descargar si se indica desde qué
    /// página se viene (referer).
    /// </summary>
    public static async Task<string> DownloadAsync(string url, string path, Action<long, long?>? progress, CancellationToken token,
        string? referer = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (referer is not null)
        {
            request.Headers.Referrer = new Uri(referer);
            request.Headers.UserAgent.ParseAdd(BrowserAgent);
        }
        using var response = await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        response.EnsureSuccessStatusCode();
        var total = response.Content.Headers.ContentLength;

        await using var input = await response.Content.ReadAsStreamAsync(token);
        await using var output = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true);
        using var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        var buffer = new byte[1 << 16];
        long done = 0;
        var lastReport = Stopwatch.StartNew();
        int read;
        while ((read = await input.ReadAsync(buffer, token)) > 0)
        {
            await output.WriteAsync(buffer.AsMemory(0, read), token);
            sha256.AppendData(buffer, 0, read);
            done += read;
            if (progress is not null && lastReport.ElapsedMilliseconds >= 200)
            {
                lastReport.Restart();
                progress(done, total);
            }
        }
        progress?.Invoke(done, total);
        return Convert.ToHexStringLower(sha256.GetHashAndReset());
    }

    private static CancellationTokenSource WithTimeout(CancellationToken token, int seconds)
    {
        var source = CancellationTokenSource.CreateLinkedTokenSource(token);
        source.CancelAfter(TimeSpan.FromSeconds(seconds));
        return source;
    }
}
