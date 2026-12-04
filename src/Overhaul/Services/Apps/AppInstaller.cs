using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Overhaul.Services.Apps;

public enum InstallOutcome { Installed, AlreadyInstalled, NotDetected, Failed, Skipped }

public sealed record InstallResult(CatalogApp App, InstallOutcome Outcome, string Detail);

/// <summary>
/// Instala las apps elegidas:
/// - ArtCraft, una a una y en silencio: se descarga el MSI de su última versión en GitHub, se comprueba con su
///   SHA256SUMS.txt y se instala con Windows Installer.
/// - Las de GitHub (Hydra Launcher), una a una y en silencio: se descarga el instalador de su última versión, se
///   comprueba con la huella de su latest.yml y se ejecuta sin preguntas.
/// - Ninite, todas a la vez con un único instalador de ninite.com, que muestra su propia ventana.
/// Al final se compara la lista de programas instalados de antes y de después.
/// </summary>
public static partial class AppInstaller
{
    private static readonly CultureInfo Spanish = CultureInfo.GetCultureInfo("es-ES");

    public static async Task<IReadOnlyList<InstallResult>> InstallAsync(IReadOnlyList<CatalogApp> apps, TaskContext context)
    {
        var token = context.Token;
        var folder = InstallersFolder();
        var before = InstalledPrograms.Read();
        var results = new List<InstallResult>();

        // Primero las que se instalan solas, una a una; Ninite, que abre su ventana, al final.
        var direct = apps.Where(a => a.Source != AppSource.Ninite).ToList();
        var ninite = apps.Where(a => a.Source == AppSource.Ninite).ToList();
        var steps = direct.Count + (ninite.Count > 0 ? 1 : 0);
        var step = 0;

        foreach (var app in direct)
        {
            token.ThrowIfCancellationRequested();
            var start = step * 100.0 / steps;
            var share = 100.0 / steps;
            if (InstalledPrograms.IsInstalled(app, before))
            {
                Log.Info($"{app.Name} ya está instalada: se omite.");
                results.Add(new InstallResult(app, InstallOutcome.AlreadyInstalled, "Ya estaba instalada."));
            }
            else
            {
                results.Add(await InstallDirectAsync(app, folder, context, start, share));
            }
            step++;
        }

        if (ninite.Count > 0)
        {
            token.ThrowIfCancellationRequested();
            results.AddRange(await InstallNiniteAsync(ninite, before, folder, context, step * 100.0 / steps));
        }

        var installed = results.Count(r => r.Outcome == InstallOutcome.Installed);
        var failed = results.Where(r => r.Outcome is InstallOutcome.Failed or InstallOutcome.NotDetected).ToList();
        var summary = $"Resultado: {installed} instaladas, {results.Count(r => r.Outcome == InstallOutcome.AlreadyInstalled)} ya lo estaban";
        if (failed.Count > 0)
        {
            Log.Warning($"{summary}, {failed.Count} con problemas: {string.Join(", ", failed.Select(f => f.App.Name))}.");
        }
        else
        {
            Log.Success(summary + ".");
        }
        return results;
    }

    /// <summary>Instala, o instala encima para actualizarla, una app que no es de Ninite, con su instalador oficial.</summary>
    private static Task<InstallResult> InstallDirectAsync(CatalogApp app, string folder, TaskContext context, double start, double share) =>
        app.Source == AppSource.GitHub
            ? InstallGitHubAsync(app, folder, context, start, share)
            : InstallArtCraftAsync(app, folder, context, start, share);

    /// <summary>Progreso de una descarga: ocupa el primer 70 % de la parte de la barra que le toca a la app.</summary>
    private static Action<long, long?> DownloadProgress(CatalogApp app, TaskContext context, double start, double share) =>
        (done, total) => context.Report($"{app.Name}: descargando ({Megabytes(done)}{(total is { } t ? $" de {Megabytes(t)}" : "")})",
            total is { } size && size > 0 ? start + share * 0.7 * done / size : null);

    // ---- ArtCraft ----

    private static async Task<InstallResult> InstallArtCraftAsync(CatalogApp app, string folder, TaskContext context, double start, double share)
    {
        var token = context.Token;
        string? file = null;
        try
        {
            context.Report($"{app.Name}: buscando la última versión…", start);
            var release = await ResolveArtCraftAsync(app.Key, token);
            Log.Info($"{app.Name} {release.Version}: descargando {release.FileName}…");

            file = Path.Combine(folder, release.FileName);
            var hash = await Web.DownloadAsync(release.Url, file, DownloadProgress(app, context, start, share), token);
            if (hash != release.Sha256)
            {
                return Fail(app, "la descarga no coincide con la huella SHA-256 publicada y se ha descartado");
            }

            context.Report($"{app.Name}: instalando…", start + share * 0.75);
            var log = Path.Combine(folder, Path.ChangeExtension(release.FileName, ".log"));
            var exitCode = await RunMsiAsync(file, log);
            switch (exitCode)
            {
                case 0:
                case 3010:
                case 1641:
                    var reboot = exitCode != 0 ? " Pide reiniciar el equipo." : "";
                    Log.Success($"{app.Name} {release.Version} instalada.{reboot}");
                    return new InstallResult(app, InstallOutcome.Installed, $"Versión {release.Version}.{reboot}");
                default:
                    KeepMsiLog(app, log);
                    return Fail(app, $"Windows Installer ha terminado con el código {exitCode} ({MsiError(exitCode)})");
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return Fail(app, ex.Message);
        }
        finally
        {
            if (file is not null) TryDelete(file);
        }
    }

    private sealed record ArtCraftRelease(string Tag, string Version, string FileName, string Url, string Sha256);

    /// <summary>
    /// Última versión de una app de ArtCraft. La etiqueta sale de a dónde redirige releases/latest (sin gastar consultas
    /// de la API de GitHub) y el nombre del MSI y su huella, del SHA256SUMS.txt de esa versión.
    /// </summary>
    private static async Task<ArtCraftRelease> ResolveArtCraftAsync(string repo, CancellationToken token)
    {
        var latest = await Web.GetRedirectAsync($"https://github.com/storytold/{repo}/releases/latest", token)
                     ?? throw new InvalidOperationException("GitHub no indica cuál es la última versión.");
        var tagIndex = latest.AbsolutePath.LastIndexOf("/tag/", StringComparison.Ordinal);
        if (tagIndex < 0) throw new InvalidOperationException("Todavía no hay ninguna versión publicada.");
        var tag = Uri.UnescapeDataString(latest.AbsolutePath[(tagIndex + 5)..]);
        var baseUrl = $"https://github.com/storytold/{repo}/releases/download/{Uri.EscapeDataString(tag)}/";

        var version = VersionNumber().Match(tag) is { Success: true } v ? v.Value : tag;
        var files = new List<(string Sha256, string Name)>();
        try
        {
            var sums = await Web.GetStringAsync(baseUrl + "SHA256SUMS.txt", token);
            files.AddRange(ChecksumLine().Matches(sums).Select(m => (m.Groups[1].Value.ToLowerInvariant(), m.Groups[2].Value.Trim())));
        }
        catch (HttpRequestException ex)
        {
            Log.Debug($"{repo} {tag}: sin SHA256SUMS.txt ({ex.Message}).");
        }

        // Algunas versiones no incluyen el MSI en SHA256SUMS.txt (ArtCraft Studio solo lista lo de Linux):
        // entonces se pide a GitHub la lista de archivos de la versión, que trae la huella de cada uno.
        var msi = PickMsi(files);
        if (msi is null)
        {
            Log.Debug($"{repo} {tag}: el MSI no está en SHA256SUMS.txt; se consulta la lista de archivos en GitHub.");
            msi = PickMsi(await ReadReleaseDigestsAsync(repo, tag, token));
        }
        if (msi is not { } chosen) throw new InvalidOperationException($"La versión {tag} no trae instalador MSI para este equipo.");

        return new ArtCraftRelease(tag, version, chosen.Name, baseUrl + Uri.EscapeDataString(chosen.Name), chosen.Sha256);
    }

    /// <summary>El MSI de 64 bits (o ARM64, según el equipo) de una lista de archivos con su huella.</summary>
    private static (string Sha256, string Name)? PickMsi(IEnumerable<(string Sha256, string Name)> files)
    {
        var arm = RuntimeInformation.OSArchitecture == Architecture.Arm64;
        foreach (var file in files)
        {
            if (!file.Name.EndsWith(".msi", StringComparison.OrdinalIgnoreCase) || file.Sha256.Length != 64) continue;
            var isArm = file.Name.Contains("arm64", StringComparison.OrdinalIgnoreCase);
            if (arm ? isArm : !isArm && file.Name.Contains("x64", StringComparison.OrdinalIgnoreCase)) return file;
        }
        return null;
    }

    /// <summary>Archivos de una versión con su SHA-256, según la API de GitHub (una sola consulta).</summary>
    private static async Task<List<(string Sha256, string Name)>> ReadReleaseDigestsAsync(string repo, string tag, CancellationToken token)
    {
        var files = new List<(string, string)>();
        var json = await Web.GetStringAsync($"https://api.github.com/repos/storytold/{repo}/releases/tags/{Uri.EscapeDataString(tag)}", token);
        using var document = JsonDocument.Parse(json);
        foreach (var asset in document.RootElement.GetProperty("assets").EnumerateArray())
        {
            if (asset.TryGetProperty("digest", out var digest) && digest.GetString() is { } text &&
                text.StartsWith("sha256:", StringComparison.Ordinal))
            {
                files.Add((text["sha256:".Length..].ToLowerInvariant(), asset.GetProperty("name").GetString() ?? ""));
            }
        }
        return files;
    }

    /// <summary>Instala un MSI sin preguntas ni reinicio. Si hay otra instalación en marcha (1618), espera y lo reintenta.</summary>
    private static async Task<int> RunMsiAsync(string file, string log)
    {
        for (var attempt = 1; ; attempt++)
        {
            var startInfo = new ProcessStartInfo("msiexec.exe") { UseShellExecute = false, CreateNoWindow = true };
            foreach (var argument in new[] { "/i", file, "/qn", "/norestart", "/l*v", log }) startInfo.ArgumentList.Add(argument);
            using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("No se ha podido iniciar Windows Installer.");
            // No se corta a medias: una instalación interrumpida puede dejar la app rota.
            await process.WaitForExitAsync();
            if (process.ExitCode != 1618 || attempt == 4) return process.ExitCode;
            Log.Info("Hay otra instalación en marcha; se espera y se reintenta.");
            await Task.Delay(TimeSpan.FromSeconds(15));
        }
    }

    // ---- GitHub (instaladores de electron-builder) ----

    private static async Task<InstallResult> InstallGitHubAsync(CatalogApp app, string folder, TaskContext context, double start, double share)
    {
        var token = context.Token;
        string? file = null;
        try
        {
            context.Report($"{app.Name}: buscando la última versión…", start);
            var release = await ResolveGitHubAsync(app.Key, token);
            Log.Info($"{app.Name} {release.Version}: descargando {release.FileName}…");

            file = Path.Combine(folder, release.FileName);
            await Web.DownloadAsync(release.Url, file, DownloadProgress(app, context, start, share), token);
            context.Report($"{app.Name}: comprobando la descarga…", start + share * 0.7);
            if (!await MatchesSha512Async(file, release.Sha512, token))
            {
                return Fail(app, "la descarga no coincide con la huella SHA-512 publicada y se ha descartado");
            }

            context.Report($"{app.Name}: instalando…", start + share * 0.75);
            var exitCode = await RunSilentSetupAsync(file);
            if (exitCode != 0) return Fail(app, $"el instalador ha terminado con el código {exitCode}");

            // El instalador no informa de nada más: se comprueba que la app aparece entre los programas instalados.
            if (!InstalledPrograms.IsInstalled(app, InstalledPrograms.Read()))
            {
                Log.Warning($"{app.Name}: el instalador ha terminado bien, pero no aparece entre los programas instalados.");
                return new InstallResult(app, InstallOutcome.NotDetected, "No aparece entre los programas instalados.");
            }
            Log.Success($"{app.Name} {release.Version} instalada.");
            return new InstallResult(app, InstallOutcome.Installed, $"Versión {release.Version}.");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return Fail(app, ex.Message);
        }
        finally
        {
            if (file is not null) TryDelete(file);
        }
    }

    private sealed record GitHubRelease(string Version, string FileName, string Url, string Sha512);

    /// <summary>
    /// Última versión de una app de GitHub hecha con electron-builder. La etiqueta sale de a dónde redirige releases/latest
    /// y el nombre del instalador y su huella, del latest.yml de esa versión: el mismo archivo que usa la propia app para
    /// actualizarse sola. Así no se gastan consultas de la API de GitHub.
    /// </summary>
    private static async Task<GitHubRelease> ResolveGitHubAsync(string repo, CancellationToken token)
    {
        var latest = await Web.GetRedirectAsync($"https://github.com/{repo}/releases/latest", token)
                     ?? throw new InvalidOperationException("GitHub no indica cuál es la última versión.");
        var tagIndex = latest.AbsolutePath.LastIndexOf("/tag/", StringComparison.Ordinal);
        if (tagIndex < 0) throw new InvalidOperationException("Todavía no hay ninguna versión publicada.");
        var tag = Uri.UnescapeDataString(latest.AbsolutePath[(tagIndex + 5)..]);
        var baseUrl = $"https://github.com/{repo}/releases/download/{Uri.EscapeDataString(tag)}/";

        var yaml = await Web.GetStringAsync(baseUrl + "latest.yml", token);
        var values = new Dictionary<string, string>();
        foreach (Match match in YamlTopLevel().Matches(yaml))
        {
            values.TryAdd(match.Groups["key"].Value, match.Groups["value"].Value.Trim().Trim('\'', '"'));
        }
        var fileName = values.GetValueOrDefault("path", "");
        var sha512 = values.GetValueOrDefault("sha512", "");
        if (!fileName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || sha512.Length == 0)
        {
            throw new InvalidOperationException($"La versión {tag} no trae instalador para Windows.");
        }

        var version = values.GetValueOrDefault("version") is { Length: > 0 } v ? v
            : VersionNumber().Match(tag) is { Success: true } number ? number.Value : tag;
        return new GitHubRelease(version, fileName, baseUrl + Uri.EscapeDataString(fileName), sha512);
    }

    /// <summary>Si el archivo tiene la huella SHA-512 que publica electron-builder (en Base64).</summary>
    private static async Task<bool> MatchesSha512Async(string file, string expected, CancellationToken token)
    {
        await using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, useAsync: true);
        return Convert.ToBase64String(await SHA512.HashDataAsync(stream, token)) == expected;
    }

    /// <summary>
    /// Ejecuta un instalador de electron-builder (NSIS) sin preguntas: con /S instala para el usuario actual, o para todos si
    /// ya estaba instalada así, y no abre la app al terminar (eso solo lo hace si además se le pasa --force-run).
    /// </summary>
    private static async Task<int> RunSilentSetupAsync(string file)
    {
        var startInfo = new ProcessStartInfo(file) { UseShellExecute = false, CreateNoWindow = true };
        startInfo.ArgumentList.Add("/S");
        using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("No se ha podido abrir el instalador.");
        // No se corta a medias: una instalación interrumpida puede dejar la app rota.
        await process.WaitForExitAsync();
        return process.ExitCode;
    }

    // ---- Ninite ----

    private static async Task<List<InstallResult>> InstallNiniteAsync(List<CatalogApp> apps, List<string> before, string folder,
        TaskContext context, double start)
    {
        var token = context.Token;
        var results = new List<InstallResult>();
        var pending = new List<CatalogApp>();
        foreach (var app in apps)
        {
            if (InstalledPrograms.IsInstalled(app, before))
            {
                Log.Info($"{app.Name} ya está instalada: se omite.");
                results.Add(new InstallResult(app, InstallOutcome.AlreadyInstalled, "Ya estaba instalada."));
            }
            else
            {
                pending.Add(app);
            }
        }
        if (pending.Count == 0) return results;

        try
        {
            Log.Info($"Ninite instalará: {string.Join(", ", pending.Select(a => a.Name))}.");
            await RunNiniteAsync(pending, folder, context, start);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            results.AddRange(pending.Select(app => Fail(app, $"Ninite: {ex.Message}")));
            return results;
        }

        // Ninite no informa del resultado: se mira qué aparece ahora en la lista de programas instalados.
        var after = InstalledPrograms.Read();
        foreach (var app in pending)
        {
            if (InstalledPrograms.IsInstalled(app, after))
            {
                Log.Success($"{app.Name} instalada con Ninite.");
                results.Add(new InstallResult(app, InstallOutcome.Installed, "Instalada con Ninite."));
            }
            else
            {
                Log.Warning($"{app.Name}: no aparece entre los programas instalados (puede que Ninite haya fallado o que se llame de otra forma).");
                results.Add(new InstallResult(app, InstallOutcome.NotDetected, "No aparece entre los programas instalados."));
            }
        }

        // Wireshark necesita Npcap para capturar, pero su instalación silenciosa (la de Ninite) no lo incluye,
        // y la licencia gratuita de Npcap no permite instalarlo sin que el usuario pase por su asistente.
        var wiresharkInstalled = results.Any(r => r.App.Key == "wireshark" && r.Outcome == InstallOutcome.Installed);
        if (wiresharkInstalled && !after.Any(name => name.StartsWith("Npcap", StringComparison.OrdinalIgnoreCase)))
        {
            Log.Warning("Wireshark ya está instalado, pero para capturar tráfico le falta Npcap, que no se puede instalar solo: " +
                        "descárgalo gratis de npcap.com e instálalo con las opciones que trae marcadas.");
        }
        return results;
    }

    /// <summary>
    /// Descarga el instalador de Ninite con esas apps, lo abre y espera a que el usuario cierre su ventana.
    /// Ninite instala las que faltan y actualiza las que ya están, así que sirve para las dos cosas.
    /// </summary>
    private static async Task RunNiniteAsync(IReadOnlyList<CatalogApp> apps, string folder, TaskContext context, double start)
    {
        var token = context.Token;
        var url = $"https://ninite.com/{string.Join("-", apps.Select(a => a.Key))}/ninite.exe";
        var installer = Path.Combine(folder, "ninite.exe");
        try
        {
            context.Report("Ninite: descargando el instalador…", start);
            await Web.DownloadAsync(url, installer, null, token);

            context.Report("Ninite está trabajando: sigue su ventana y ciérrala cuando termine", null);
            Log.Info("Se abre Ninite. Cuando termine, cierra su ventana para que Overhaul compruebe el resultado.");
            using var process = Process.Start(new ProcessStartInfo(installer) { UseShellExecute = true })
                                ?? throw new InvalidOperationException("No se ha podido abrir Ninite.");
            try
            {
                await process.WaitForExitAsync(token);
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch (Exception) { /* Ya había terminado. */ }
                Log.Warning("Ninite cerrado a mitad: alguna app puede haber quedado sin instalar o sin actualizar.");
                throw;
            }
        }
        finally
        {
            TryDelete(installer);
        }
    }

    // ---- Para la sección Actualizar ----

    /// <summary>Última versión publicada de una app que no es de Ninite (ArtCraft o GitHub).</summary>
    internal static async Task<string> LatestVersionAsync(CatalogApp app, CancellationToken token) => app.Source == AppSource.GitHub
        ? (await ResolveGitHubAsync(app.Key, token)).Version
        : (await ResolveArtCraftAsync(app.Key, token)).Version;

    /// <summary>Instala encima la última versión de una app que no es de Ninite: su instalador sustituye a la versión anterior.</summary>
    internal static Task<InstallResult> UpdateAsync(CatalogApp app, TaskContext context, double start, double share) =>
        InstallDirectAsync(app, InstallersFolder(), context, start, share);

    /// <summary>Pasa Ninite por esas apps (ya instaladas): las que tengan versión nueva se actualizan.</summary>
    internal static Task UpdateWithNiniteAsync(IReadOnlyList<CatalogApp> apps, TaskContext context)
    {
        Log.Info($"Ninite actualizará, si hay versión nueva: {string.Join(", ", apps.Select(a => a.Name))}.");
        return RunNiniteAsync(apps, InstallersFolder(), context, 0);
    }

    private static string InstallersFolder()
    {
        var folder = Path.Combine(Path.GetTempPath(), "Overhaul", "instaladores");
        Directory.CreateDirectory(folder);
        return folder;
    }

    // ---- Utilidades ----

    private static InstallResult Fail(CatalogApp app, string reason)
    {
        Log.Error($"{app.Name}: no se ha podido instalar: {reason}.");
        return new InstallResult(app, InstallOutcome.Failed, reason);
    }

    /// <summary>Guarda el registro de Windows Installer junto a los logs de Overhaul para poder revisar el fallo.</summary>
    private static void KeepMsiLog(CatalogApp app, string log)
    {
        try
        {
            if (!File.Exists(log)) return;
            var target = Path.Combine(AppPaths.Ensure(AppPaths.Logs), $"msi_{app.Key}_{DateTime.Now:yyyy-MM-dd_HH-mm-ss}.log");
            File.Copy(log, target, overwrite: true);
            Log.Info($"Registro de Windows Installer guardado en {target}.");
        }
        catch (Exception ex)
        {
            Log.Debug($"No se ha podido guardar el registro de Windows Installer: {ex.Message}");
        }
    }

    private static string MsiError(int code) => code switch
    {
        1602 => "instalación cancelada",
        1603 => "error grave durante la instalación",
        1618 => "había otra instalación en marcha",
        1619 => "no se ha podido abrir el paquete",
        1625 => "una directiva del sistema lo impide",
        1638 => "ya hay otra versión instalada",
        _ => "error de Windows Installer",
    };

    private static string Megabytes(long bytes) => (bytes / 1e6).ToString("0.0", Spanish) + " MB";

    private static void TryDelete(string file)
    {
        try
        {
            if (File.Exists(file)) File.Delete(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Debug($"No se ha podido borrar {file}: {ex.Message}");
        }
    }

    [GeneratedRegex(@"^([0-9a-fA-F]{64})\s+\*?(.+)$", RegexOptions.Multiline)]
    private static partial Regex ChecksumLine();

    [GeneratedRegex(@"\d+(\.\d+)+")]
    private static partial Regex VersionNumber();

    // Las claves de primer nivel de un latest.yml (sin sangría): version, path, sha512… La lista «files» va sangrada y no entra.
    [GeneratedRegex(@"^(?<key>[A-Za-z0-9]+):[ \t]*(?<value>[^\r\n]*)", RegexOptions.Multiline)]
    private static partial Regex YamlTopLevel();
}
