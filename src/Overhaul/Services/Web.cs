using System.Diagnostics;
using System.IO;
using System.Net;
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
    /// Como GetRedirectAsync, pero devuelve también la respuesta del servidor (para explicar por qué no redirige) y puede
    /// pedirlo como un navegador: Amazon rechaza a veces peticiones sueltas de programas.
    /// </summary>
    public static async Task<(Uri? Location, HttpStatusCode Status)> GetRedirectWithStatusAsync(string url, bool asBrowser, CancellationToken token)
    {
        using var timeout = WithTimeout(token, 20);
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (asBrowser)
        {
            request.Headers.UserAgent.ParseAdd(BrowserAgent);
            request.Headers.Accept.ParseAdd("text/html,application/xhtml+xml");
        }
        using var response = await NoRedirects.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        return (response.Headers.Location is { } location ? new Uri(new Uri(url), location) : null, response.StatusCode);
    }

    /// <summary>Lo que ocupa un archivo en la web, sin descargarlo (null si el servidor no lo dice).</summary>
    public static async Task<long?> GetSizeAsync(string url, CancellationToken token)
    {
        using var timeout = WithTimeout(token, 20);
        using var request = new HttpRequestMessage(HttpMethod.Head, url);
        using var response = await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        return response.IsSuccessStatusCode ? response.Content.Headers.ContentLength : null;
    }

    /// <summary>Si una descarga pasa este tiempo sin recibir nada, se da por cortada (si no, esperaría para siempre).</summary>
    private static readonly TimeSpan StallTimeout = TimeSpan.FromSeconds(60);

    /// <summary>
    /// Descarga a un archivo e informa del progreso (bytes descargados y total, si se conoce) unas cinco veces por segundo.
    /// Devuelve el SHA-256 del archivo en minúsculas. Algunas webs (AMD) solo dejan descargar si se indica desde qué
    /// página se viene (referer). Si pasa un minuto sin recibir datos, falla con TimeoutException.
    /// </summary>
    public static Task<string> DownloadAsync(string url, string path, Action<long, long?>? progress, CancellationToken token,
        string? referer = null) =>
        DownloadCoreAsync(url, path, progress, null, token, referer, resume: false);

    /// <summary>
    /// Como DownloadAsync, pero si path ya tiene una parte descargada continúa donde se quedó (si el servidor no lo admite,
    /// empieza de cero). Antes calcula la huella de lo que ya hay e informa con verifying (bytes leídos y total).
    /// </summary>
    public static Task<string> DownloadResumableAsync(string url, string path, Action<long, long?>? progress,
        Action<long, long>? verifying, CancellationToken token, string? referer = null) =>
        DownloadCoreAsync(url, path, progress, verifying, token, referer, resume: true);

    private static async Task<string> DownloadCoreAsync(string url, string path, Action<long, long?>? progress,
        Action<long, long>? verifying, CancellationToken token, string? referer, bool resume)
    {
        using var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[1 << 16];
        var existing = resume && File.Exists(path) ? await HashFileAsync(path, sha256, buffer, verifying, token) : 0;

        using var stall = CancellationTokenSource.CreateLinkedTokenSource(token);
        stall.CancelAfter(StallTimeout);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            if (referer is not null)
            {
                request.Headers.Referrer = new Uri(referer);
                request.Headers.UserAgent.ParseAdd(BrowserAgent);
            }
            if (existing > 0) request.Headers.Range = new RangeHeaderValue(existing, null);
            using var response = await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, stall.Token);

            if (existing > 0 && response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
            {
                // Nada a partir de ahí: o ya estaba entero o lo descargado no es de este archivo.
                if (response.Content.Headers.ContentRange?.Length == existing)
                {
                    progress?.Invoke(existing, existing);
                    return Convert.ToHexStringLower(sha256.GetHashAndReset());
                }
                File.Delete(path);
                return await DownloadCoreAsync(url, path, progress, null, token, referer, resume: false);
            }
            response.EnsureSuccessStatusCode();

            var append = existing > 0 && response.StatusCode == HttpStatusCode.PartialContent &&
                         response.Content.Headers.ContentRange?.From == existing;
            if (existing > 0 && !append)
            {
                Log.Debug($"El servidor no deja continuar la descarga de {url}: empieza de cero.");
                existing = 0;
                sha256.GetHashAndReset();
            }
            var total = append
                ? response.Content.Headers.ContentRange?.Length ?? existing + response.Content.Headers.ContentLength
                : response.Content.Headers.ContentLength;

            await using var input = await response.Content.ReadAsStreamAsync(stall.Token);
            await using var output = new FileStream(path, append ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.None,
                1 << 16, useAsync: true);

            var done = existing;
            var lastReport = Stopwatch.StartNew();
            int read;
            while ((read = await input.ReadAsync(buffer, stall.Token)) > 0)
            {
                await output.WriteAsync(buffer.AsMemory(0, read), token);
                stall.CancelAfter(StallTimeout); // El plazo cuenta desde lo último recibido y escrito.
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
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException($"la descarga lleva {StallTimeout.TotalSeconds:0} segundos sin recibir datos");
        }
    }

    /// <summary>Añade el contenido de un archivo a la huella e informa del avance. Devuelve cuántos bytes tiene.</summary>
    private static async Task<long> HashFileAsync(string path, IncrementalHash hash, byte[] buffer, Action<long, long>? progress,
        CancellationToken token)
    {
        await using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, useAsync: true);
        var length = input.Length;
        long done = 0;
        var lastReport = Stopwatch.StartNew();
        int read;
        while ((read = await input.ReadAsync(buffer, token)) > 0)
        {
            hash.AppendData(buffer, 0, read);
            done += read;
            if (progress is not null && lastReport.ElapsedMilliseconds >= 200)
            {
                lastReport.Restart();
                progress(done, length);
            }
        }
        return done;
    }

    private static CancellationTokenSource WithTimeout(CancellationToken token, int seconds)
    {
        var source = CancellationTokenSource.CreateLinkedTokenSource(token);
        source.CancelAfter(TimeSpan.FromSeconds(seconds));
        return source;
    }
}
