using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;

namespace Overhaul.Services;

/// <summary>La última versión publicada en un repositorio de GitHub.</summary>
/// <param name="Repository">«ventoy/Ventoy», «LegendarySurfer/Overhaul».</param>
/// <param name="Tag">Su etiqueta («v1.1.19»).</param>
/// <param name="Json">Lo que dice la API de la versión; null si la API estaba limitada y se ha mirado la página.</param>
/// <param name="Page">La página de la versión, cuando se ha mirado la página.</param>
public sealed record GitHubRelease(string Repository, string Tag, JsonElement? Json, Uri? Page)
{
    /// <summary>La dirección de descarga de un archivo publicado con la versión.</summary>
    public string DownloadUrl(string asset) => $"https://github.com/{Repository}/releases/download/{Uri.EscapeDataString(Tag)}/{asset}";
}

/// <summary>
/// La última versión de un repositorio de GitHub, para Ventoy y para las actualizaciones de Overhaul. Se pregunta a la API;
/// si GitHub la limita (60 consultas por hora sin cuenta, por conexión: en una red compartida se agotan pronto), se mira
/// la redirección de github.com/&lt;repositorio&gt;/releases/latest, que solo da la etiqueta.
/// </summary>
public static class GitHubReleases
{
    /// <param name="apiUrl">Otra dirección para la API, para pruebas (null: la de GitHub).</param>
    /// <returns>La última versión, o null si todavía no hay ninguna publicada.</returns>
    public static async Task<GitHubRelease?> LatestAsync(string repository, CancellationToken token, string? apiUrl = null)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        using var request = ApiRequest(apiUrl ?? $"https://api.github.com/repos/{repository}/releases/latest");
        using var response = await Web.Client.SendAsync(request, timeout.Token);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)
        {
            Log.Debug($"GitHub limita las consultas a su API ({(int)response.StatusCode}): se mira la página de la última versión de {repository}.");
            return await LatestFromPageAsync(repository, token);
        }
        response.EnsureSuccessStatusCode();
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(timeout.Token));
        var release = json.RootElement.Clone();
        var tag = release.TryGetProperty("tag_name", out var name) ? name.GetString() : null;
        if (string.IsNullOrWhiteSpace(tag)) throw new IOException($"GitHub no da la etiqueta de la última versión de {repository}.");
        return new GitHubRelease(repository, tag, release, null);
    }

    /// <summary>
    /// La etiqueta de la última versión sin gastar consultas de la API (por la redirección de releases/latest), o null si
    /// todavía no hay ninguna publicada.
    /// </summary>
    public static async Task<string?> LatestTagAsync(string repository, CancellationToken token) =>
        (await LatestFromPageAsync(repository, token))?.Tag;

    /// <summary>Lo que dice la API de una versión concreta (sus archivos, con la huella de cada uno).</summary>
    public static async Task<JsonElement> ReleaseAsync(string repository, string tag, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        using var request = ApiRequest($"https://api.github.com/repos/{repository}/releases/tags/{Uri.EscapeDataString(tag)}");
        using var response = await Web.Client.SendAsync(request, timeout.Token);
        if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)
        {
            throw new IOException("GitHub limita las consultas desde esta conexión (60 por hora): vuelve a probar dentro de un rato");
        }
        response.EnsureSuccessStatusCode();
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(timeout.Token));
        return json.RootElement.Clone();
    }

    private static HttpRequestMessage ApiRequest(string url)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
        return request;
    }

    /// <summary>Sin la API: releases/latest redirige a la página de la última versión, cuya dirección acaba en su etiqueta.</summary>
    private static async Task<GitHubRelease?> LatestFromPageAsync(string repository, CancellationToken token)
    {
        var location = await Web.GetRedirectAsync($"https://github.com/{repository}/releases/latest", token);
        if (location?.AbsolutePath is not { } path || !path.Contains("/releases/tag/", StringComparison.Ordinal)) return null; // Lleva a la lista: no hay ninguna.
        return new GitHubRelease(repository, Uri.UnescapeDataString(path[(path.LastIndexOf('/') + 1)..]), null, location);
    }
}
