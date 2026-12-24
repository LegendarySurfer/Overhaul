using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Overhaul.Services.Updates;

namespace Overhaul.Services.Apps;

/// <summary>Resultado de instalar una app. Opened: se ha abierto su instalador, que sigue el usuario en su ventana.</summary>
public enum InstallOutcome { Installed, AlreadyInstalled, NotDetected, Failed, Opened }

public sealed record InstallResult(CatalogApp App, InstallOutcome Outcome, string Detail);

/// <summary>
/// Instala las apps elegidas:
/// - ArtCraft, una a una y en silencio: se descarga el MSI de su última versión en GitHub, se comprueba con su
///   SHA256SUMS.txt y se instala con Windows Installer.
/// - Las de GitHub (Hydra Launcher), una a una y en silencio: se descarga el instalador de su última versión, se
///   comprueba con la huella de su latest.yml y se ejecuta sin preguntas.
/// - Las de winget y la Microsoft Store, una a una y en silencio, con winget (que comprueba la huella de cada instalador).
/// - Las de la web de su fabricante (NVIDIA App, AMD Software): se descarga su instalador, se comprueba su firma digital
///   y se ejecuta; el de NVIDIA en silencio y el de AMD, que no tiene modo silencioso, con su ventana, al final de todo.
/// - Ninite, todas a la vez con un único instalador de ninite.com, que muestra su propia ventana.
/// Lo que ya está instalado se omite, y cada app se da por instalada cuando aparece entre los programas instalados.
/// Todo instalador descargado se comprueba (huella o firma digital) y se ejecuta sin soltarlo, para que nadie lo cambie entre medias.
/// </summary>
public static partial class AppInstaller
{
    /// <summary>Lo más que se espera a un instalador silencioso: si se cuelga (con un diálogo que no se ve), se deja de esperar.</summary>
    private static readonly TimeSpan InstallerTimeout = TimeSpan.FromMinutes(30);

    /// <param name="reported">Se llama con el resultado de cada app en cuanto se sabe (desde el hilo de la tarea).</param>
    public static async Task<IReadOnlyList<InstallResult>> InstallAsync(IReadOnlyList<CatalogApp> apps, TaskContext context,
        Action<InstallResult>? reported = null)
    {
        var token = context.Token;
        var folder = InstallersFolder();
        var before = InstalledPrograms.Read();
        var results = new List<InstallResult>();

        // Primero las que se instalan solas, una a una; después Ninite, que abre su ventana, y por último las que hay que
        // instalar a mano en su ventana (AMD), para que no coincidan con otra instalación.
        var direct = apps.Where(a => a.Source != AppSource.Ninite && !IsInteractive(a)).ToList();
        var ninite = apps.Where(a => a.Source == AppSource.Ninite).ToList();
        var interactive = apps.Where(IsInteractive).ToList();
        var steps = direct.Count + (ninite.Count > 0 ? 1 : 0) + interactive.Count;
        var step = 0;

        void Add(InstallResult result)
        {
            results.Add(result);
            reported?.Invoke(result);
        }

        foreach (var app in direct)
        {
            token.ThrowIfCancellationRequested();
            Add(await InstallOneAsync(app, before, folder, context, step++, steps));
        }

        if (ninite.Count > 0)
        {
            token.ThrowIfCancellationRequested();
            foreach (var result in await InstallNiniteAsync(ninite, before, folder, context, step++ * 100.0 / steps)) Add(result);
        }

        foreach (var app in interactive)
        {
            token.ThrowIfCancellationRequested();
            Add(await InstallOneAsync(app, before, folder, context, step++, steps));
        }

        var installed = results.Count(r => r.Outcome == InstallOutcome.Installed);
        var failed = results.Where(r => r.Outcome is InstallOutcome.Failed or InstallOutcome.NotDetected).ToList();
        var summary = $"Resultado: {installed} instaladas, {results.Count(r => r.Outcome == InstallOutcome.AlreadyInstalled)} ya lo estaban";
        if (results.Count(r => r.Outcome == InstallOutcome.Opened) is var opened and > 0)
        {
            summary += $", {opened} con su instalador abierto para que sigas sus pasos";
        }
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

    /// <summary>Instala una app que no es de Ninite (paso step de steps), salvo que ya esté instalada.</summary>
    private static async Task<InstallResult> InstallOneAsync(CatalogApp app, List<string> before, string folder, TaskContext context,
        int step, int steps)
    {
        if (InstalledPrograms.IsInstalled(app, before)) return AlreadyInstalled(app);
        return await InstallDirectAsync(app, folder, context, step * 100.0 / steps, 100.0 / steps);
    }

    /// <summary>Si su instalador necesita al usuario (no tiene modo silencioso): el de AMD.</summary>
    private static bool IsInteractive(CatalogApp app) => app.Source == AppSource.Official && app.Key == AppCatalog.AmdSoftware;

    /// <summary>Instala, o instala encima para actualizarla, una app que no es de Ninite, con su instalador oficial.</summary>
    private static Task<InstallResult> InstallDirectAsync(CatalogApp app, string folder, TaskContext context, double start, double share) =>
        app.Source switch
        {
            AppSource.GitHub => InstallGitHubAsync(app, folder, context, start, share),
            AppSource.Winget or AppSource.Store => InstallWithWingetAsync(app, context, start),
            AppSource.Official => InstallOfficialAsync(app, folder, context, start, share),
            AppSource.ArtCraft => InstallArtCraftAsync(app, folder, context, start, share),
            _ => Task.FromResult(Fail(app, "no se sabe instalarla así (las de Ninite van todas juntas)")),
        };

    /// <summary>Progreso de una descarga: ocupa el primer 70 % de la parte de la barra que le toca (de start a start + share).</summary>
    private static Action<long, long?> DownloadProgress(string name, TaskContext context, double start, double share) =>
        (done, total) => context.Report($"{name}: descargando ({ByteSize.Amount(done)}{(total is { } t ? $" de {ByteSize.Amount(t)}" : "")})",
            total is { } size && size > 0 ? start + share * 0.7 * done / size : null);

    // ---- ArtCraft ----

    private static async Task<InstallResult> InstallArtCraftAsync(CatalogApp app, string folder, TaskContext context, double start, double share)
    {
        var token = context.Token;
        string? file = null;
        string? log = null;
        try
        {
            context.Report($"{app.Name}: buscando la última versión…", start);
            var release = await ResolveArtCraftAsync(app.Key, token);
            Log.Info($"{app.Name} {release.Version}: descargando {release.FileName}…");

            file = Path.Combine(folder, SafeFileName(release.FileName));
            await Web.DownloadAsync(release.Url, file, DownloadProgress(app.Name, context, start, share), token);
            context.Report($"{app.Name}: comprobando la descarga…", start + share * 0.7);
            using var locked = LockInstaller(file);
            if (Convert.ToHexStringLower(await SHA256.HashDataAsync(locked, token)) != release.Sha256)
            {
                return Fail(app, "la descarga no coincide con la huella SHA-256 publicada y se ha descartado");
            }

            context.Report($"{app.Name}: instalando…", start + share * 0.75);
            log = Path.ChangeExtension(file, ".log");
            var exitCode = await RunMsiAsync(file, log, token);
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
            // El registro de msiexec pesa varios MB: si ha fallado, ya se ha copiado junto a los de Overhaul.
            if (log is not null) TryDelete(log);
        }
    }

    private sealed record ArtCraftRelease(string Version, string FileName, string Url, string Sha256);

    /// <summary>
    /// Última versión de una app de ArtCraft. La etiqueta sale de a dónde redirige releases/latest (sin gastar consultas
    /// de la API de GitHub) y el nombre del MSI y su huella, del SHA256SUMS.txt de esa versión.
    /// </summary>
    private static async Task<ArtCraftRelease> ResolveArtCraftAsync(string repo, CancellationToken token)
    {
        var tag = await LatestTagAsync($"storytold/{repo}", token);
        var baseUrl = $"https://github.com/storytold/{repo}/releases/download/{Uri.EscapeDataString(tag)}/";

        var version = VersionOf(tag);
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

        return new ArtCraftRelease(version, chosen.Name, baseUrl + Uri.EscapeDataString(chosen.Name), chosen.Sha256);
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
        var release = await GitHubReleases.ReleaseAsync($"storytold/{repo}", tag, token);
        foreach (var asset in release.GetProperty("assets").EnumerateArray())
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
    private static async Task<int> RunMsiAsync(string file, string log, CancellationToken token)
    {
        for (var attempt = 1; ; attempt++)
        {
            var startInfo = new ProcessStartInfo("msiexec.exe") { UseShellExecute = false, CreateNoWindow = true };
            foreach (var argument in new[] { "/i", file, "/qn", "/norestart", "/l*v", log }) startInfo.ArgumentList.Add(argument);
            using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("No se ha podido iniciar Windows Installer.");
            await WaitForInstallerAsync(process, "Windows Installer", token);
            if (process.ExitCode != 1618 || attempt == 4) return process.ExitCode;
            Log.Info("Hay otra instalación en marcha; se espera y se reintenta.");
            await Task.Delay(TimeSpan.FromSeconds(15), token);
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

            file = Path.Combine(folder, SafeFileName(release.FileName));
            await Web.DownloadAsync(release.Url, file, DownloadProgress(app.Name, context, start, share), token);

            context.Report($"{app.Name}: comprobando la descarga…", start + share * 0.7);
            using var locked = LockInstaller(file);
            if (!await MatchesSha512Async(locked, release.Sha512, token))
            {
                return Fail(app, "la descarga no coincide con la huella SHA-512 publicada y se ha descartado");
            }

            context.Report($"{app.Name}: instalando…", start + share * 0.75);
            var exitCode = await RunSilentSetupAsync(file, ["/S"], app.Name, token);
            if (exitCode != 0) return Fail(app, $"el instalador ha terminado con el código {exitCode}");

            // El instalador no informa de nada más: se comprueba que la app aparece entre los programas instalados.
            return await ConfirmAsync(app, $"Versión {release.Version}.", token, checks: 3);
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

    private sealed record ElectronRelease(string Version, string FileName, string Url, string Sha512);

    /// <summary>
    /// Última versión de una app de GitHub hecha con electron-builder. La etiqueta sale de a dónde redirige releases/latest
    /// y el nombre del instalador y su huella, del latest.yml de esa versión: el mismo archivo que usa la propia app para
    /// actualizarse sola. Así no se gastan consultas de la API de GitHub.
    /// </summary>
    private static async Task<ElectronRelease> ResolveGitHubAsync(string repo, CancellationToken token)
    {
        var tag = await LatestTagAsync(repo, token);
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
            : VersionOf(tag);
        return new ElectronRelease(version, fileName, baseUrl + Uri.EscapeDataString(fileName), sha512);
    }

    /// <summary>Si el archivo tiene la huella SHA-512 que publica electron-builder (en Base64).</summary>
    private static async Task<bool> MatchesSha512Async(Stream file, string expected, CancellationToken token) =>
        Convert.ToBase64String(await SHA512.HashDataAsync(file, token)) == expected;

    /// <summary>
    /// Ejecuta un instalador sin ventanas y con su opción para no hacer preguntas. Los de electron-builder (NSIS) usan /S:
    /// instalan para el usuario actual, o para todos si ya estaba instalada así, y no abren la app al terminar (eso solo lo
    /// hacen si además se les pasa --force-run). El de NVIDIA usa -s.
    /// </summary>
    private static async Task<int> RunSilentSetupAsync(string file, IReadOnlyList<string> arguments, string appName, CancellationToken token)
    {
        var startInfo = new ProcessStartInfo(file) { UseShellExecute = false, CreateNoWindow = true };
        foreach (var argument in arguments) startInfo.ArgumentList.Add(argument);
        using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("No se ha podido abrir el instalador.");
        await WaitForInstallerAsync(process, $"El instalador de {appName}", token);
        return process.ExitCode;
    }

    /// <summary>
    /// Espera a que termine un instalador. No se cierra nunca a medias (una instalación interrumpida puede dejar la app
    /// rota): si se cancela, o si pasan 30 minutos (se ha colgado con un diálogo que no se ve), Overhaul deja de esperarlo.
    /// </summary>
    private static async Task WaitForInstallerAsync(Process process, string name, CancellationToken token)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(InstallerTimeout);
        try
        {
            await process.WaitForExitAsync(limit.Token);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException($"{name} sigue trabajando después de {InstallerTimeout.TotalMinutes:0} minutos: " +
                                       "Overhaul deja de esperarlo, pero no lo cierra, por si aún está terminando");
        }
        catch (OperationCanceledException)
        {
            Log.Warning($"{name} seguía trabajando al cancelar: no se cierra, para no dejar la instalación a medias.");
            throw;
        }
    }

    // ---- winget y Microsoft Store ----

    private static async Task<InstallResult> InstallWithWingetAsync(CatalogApp app, TaskContext context, double start)
    {
        try
        {
            if (Winget.FindExecutable() is not { } winget)
            {
                return Fail(app, "falta winget: actualiza el «Instalador de aplicaciones» desde la Microsoft Store y vuelve a intentarlo");
            }
            var store = app.Source == AppSource.Store;
            context.Report($"{app.Name}: instalando {(store ? "desde la Microsoft Store" : "con winget")}…", start);
            Log.Info($"{app.Name}: se instala con winget ({app.Key}, {(store ? "de la Microsoft Store" : "de su catálogo")}).");
            var (succeeded, reboot, message) = await Winget.InstallAsync(winget, app.Key, store ? "msstore" : "winget");
            if (!succeeded) return Fail(app, message);
            return await ConfirmAsync(app, reboot ? "Pide reiniciar el equipo." : "", context.Token);
        }
        catch (OperationCanceledException) when (context.Token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return Fail(app, ex.Message);
        }
    }

    // ---- Web del fabricante (NVIDIA y AMD, que no están en winget) ----

    private sealed record OfficialDownload(string Version, string FileName, string Url, string Signer, string? Referer);

    private static async Task<InstallResult> InstallOfficialAsync(CatalogApp app, string folder, TaskContext context, double start, double share)
    {
        var token = context.Token;
        string? file = null;
        try
        {
            context.Report($"{app.Name}: buscando la última versión…", start);
            var download = await ResolveOfficialAsync(app, token);
            Log.Info($"{app.Name} {download.Version}: descargando {download.FileName}…");

            file = Path.Combine(folder, SafeFileName(download.FileName));
            await Web.DownloadAsync(download.Url, file, DownloadProgress(app.Name, context, start, share), token, download.Referer);

            // No publican la huella de sus instaladores: se comprueba que llevan una firma digital válida a su nombre.
            context.Report($"{app.Name}: comprobando la firma digital…", start + share * 0.7);
            using var locked = LockInstaller(file);
            if (!Authenticode.IsSignedBy(file, download.Signer, out var problem))
            {
                return Fail(app, $"el instalador descargado no tiene una firma válida de {download.Signer} ({problem}) y se ha descartado");
            }

            if (IsInteractive(app)) return await RunInteractiveAsync(app, file, download.Version, context);

            context.Report($"{app.Name}: instalando…", start + share * 0.75);
            var exitCode = await RunSilentSetupAsync(file, ["-s"], app.Name, token);
            if (exitCode is not (0 or 3010 or 1641)) return Fail(app, $"el instalador ha terminado con el código {exitCode}");
            return await ConfirmAsync(app, $"Versión {download.Version}.{(exitCode != 0 ? " Pide reiniciar el equipo." : "")}", token);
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
            // Si su ventana sigue abierta (se ha cancelado la espera), no se puede borrar y se queda en la carpeta temporal.
            if (file is not null) TryDelete(file);
        }
    }

    /// <summary>Enlace al instalador oficial más reciente, sacado de la página de descargas de su fabricante.</summary>
    private static async Task<OfficialDownload> ResolveOfficialAsync(CatalogApp app, CancellationToken token)
    {
        var arm = RuntimeInformation.OSArchitecture == Architecture.Arm64;
        switch (app.Key)
        {
            case AppCatalog.NvidiaApp:
            {
                var html = await Web.GetPageAsync("https://www.nvidia.com/en-us/software/nvidia-app/", token);
                var match = Newest(NvidiaInstaller().Matches(html).Where(m => m.Groups["arch"].Value.Equals(arm ? "arm64" : "x64",
                                StringComparison.OrdinalIgnoreCase)))
                            ?? throw new InvalidOperationException("no se encuentra el enlace de descarga en la web de NVIDIA");
                return new OfficialDownload(match.Groups["version"].Value, Path.GetFileName(new Uri(match.Value).AbsolutePath),
                    match.Value, "NVIDIA Corporation", null);
            }
            case AppCatalog.AmdSoftware:
            {
                if (arm) throw new InvalidOperationException("AMD no tiene instalador para equipos ARM");
                // La descarga solo se permite si viene de su web (con su dirección como Referer).
                var html = await Web.GetPageAsync("https://www.amd.com/en/support/download/drivers.html", token);
                var match = Newest(AmdInstaller().Matches(html))
                            ?? throw new InvalidOperationException("no se encuentra el enlace de descarga en la web de AMD");
                return new OfficialDownload(match.Groups["version"].Value, Path.GetFileName(new Uri(match.Value).AbsolutePath),
                    match.Value, "Advanced Micro Devices", "https://www.amd.com/");
            }
            default:
                throw new InvalidOperationException("no se sabe de dónde descargarla");
        }
    }

    /// <summary>La última versión de una app que se descarga de la web de su fabricante (NVIDIA App, AMD Software).</summary>
    internal static async Task<string> LatestOfficialVersionAsync(CatalogApp app, CancellationToken token) =>
        (await ResolveOfficialAsync(app, token)).Version;

    /// <summary>
    /// Descarga un instalador oficial (de un driver, por ejemplo), comprueba que lleva una firma válida de signer y lo
    /// ejecuta sin ventanas con sus opciones. Devuelve su código de salida; el instalador se borra al acabar.
    /// </summary>
    internal static async Task<int> RunSignedInstallerAsync(string url, string signer, string? referer, IReadOnlyList<string> arguments,
        string name, TaskContext context, double start, double share)
    {
        var token = context.Token;
        var file = Path.Combine(InstallersFolder(), SafeFileName(Path.GetFileName(new Uri(url).AbsolutePath)));
        try
        {
            Log.Info($"{name}: descargando {Path.GetFileName(file)}…");
            await Web.DownloadAsync(url, file, DownloadProgress(name, context, start, share), token, referer);

            context.Report($"{name}: comprobando la firma digital…", start + share * 0.7);
            using var locked = LockInstaller(file);
            if (!Authenticode.IsSignedBy(file, signer, out var problem))
            {
                throw new InvalidOperationException($"el instalador descargado no tiene una firma válida de {signer} ({problem}) y se ha descartado");
            }

            context.Report($"{name}: instalando… No apagues el equipo.", start + share * 0.75);
            return await RunSilentSetupAsync(file, arguments, name, token);
        }
        finally
        {
            TryDelete(file);
        }
    }

    /// <summary>De los enlaces encontrados, el de la versión más alta (grupo «version»), o null si no hay ninguno.</summary>
    private static Match? Newest(IEnumerable<Match> matches) => matches
        .OrderByDescending(m => Version.TryParse(m.Groups["version"].Value, out var v) ? v : new Version())
        .FirstOrDefault();

    /// <summary>
    /// Abre un instalador con su ventana y espera a que se cierre. El de AMD puede cerrarse enseguida y dejar trabajando a
    /// otro programa suyo: si al cerrarse la app aún no aparece, queda como abierta y el usuario termina en su ventana.
    /// </summary>
    private static async Task<InstallResult> RunInteractiveAsync(CatalogApp app, string file, string version, TaskContext context)
    {
        context.Report($"{app.Name}: sigue los pasos de su instalador", null);
        Log.Info($"Se abre el instalador de {app.Name} {version}: detecta la gráfica y el procesador; sigue sus pasos en su ventana.");
        WindowPin.LetOthersInFront();
        using var process = Process.Start(new ProcessStartInfo(file) { UseShellExecute = true })
                            ?? throw new InvalidOperationException("No se ha podido abrir el instalador.");
        try
        {
            await process.WaitForExitAsync(context.Token);
        }
        catch (OperationCanceledException)
        {
            // No se cierra: cortar a medias la instalación de un driver puede dejar la gráfica sin él.
            Log.Warning($"El instalador de {app.Name} sigue abierto: termina sus pasos o ciérralo.");
            throw;
        }

        if (InstalledPrograms.IsInstalled(app, InstalledPrograms.Read()))
        {
            Log.Success($"{app.Name} {version} instalada.");
            return new InstallResult(app, InstallOutcome.Installed, $"Versión {version}.");
        }
        Log.Info($"{app.Name} aún no aparece instalada: si su instalador sigue abierto, termina sus pasos y aparecerá al acabar.");
        return new InstallResult(app, InstallOutcome.Opened, "Termina la instalación en la ventana de su instalador.");
    }

    /// <summary>
    /// Comprueba que una app recién instalada aparece entre los programas instalados: su instalador no siempre lo dice, y
    /// algunos terminan dejando a otro proceso suyo acabando el trabajo, así que se mira cada 5 s (por defecto, durante
    /// un par de minutos).
    /// </summary>
    private static async Task<InstallResult> ConfirmAsync(CatalogApp app, string detail, CancellationToken token, int checks = 25)
    {
        for (var check = 1; !InstalledPrograms.IsInstalled(app, InstalledPrograms.Read()); check++)
        {
            if (check >= checks) return NotDetected(app, "el instalador ha terminado bien, pero");
            await Task.Delay(TimeSpan.FromSeconds(5), token);
        }
        Log.Success($"{app.Name} instalada.{(detail.Length > 0 ? " " + detail : "")}");
        return new InstallResult(app, InstallOutcome.Installed, detail.Length > 0 ? detail : "Instalada.");
    }

    private static InstallResult AlreadyInstalled(CatalogApp app)
    {
        Log.Info($"{app.Name} ya está instalada: se omite.");
        return new InstallResult(app, InstallOutcome.AlreadyInstalled, "Ya estaba instalada.");
    }

    private static InstallResult NotDetected(CatalogApp app, string reason)
    {
        Log.Warning($"{app.Name}: {reason} no aparece entre los programas instalados (puede que se llame de otra forma).");
        return new InstallResult(app, InstallOutcome.NotDetected, "No aparece entre los programas instalados.");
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
            if (InstalledPrograms.IsInstalled(app, before)) results.Add(AlreadyInstalled(app));
            else pending.Add(app);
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
                results.Add(NotDetected(app, "Ninite ha terminado, pero"));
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

            // Se abre como administrador: antes se comprueba que es de verdad de Ninite (su firma digital).
            using var locked = LockInstaller(installer);
            if (!Authenticode.IsSignedBy(installer, NiniteSigner, out var problem))
            {
                throw new InvalidOperationException($"el instalador descargado no tiene una firma válida de Ninite ({problem}) y se ha descartado");
            }

            context.Report("Ninite está trabajando: sigue su ventana y ciérrala cuando termine", null);
            Log.Info("Se abre Ninite. Cuando termine, cierra su ventana para que Overhaul compruebe el resultado.");
            WindowPin.LetOthersInFront();
            using var process = Process.Start(new ProcessStartInfo(installer) { UseShellExecute = true })
                                ?? throw new InvalidOperationException("No se ha podido abrir Ninite.");
            try
            {
                await process.WaitForExitAsync(token);
            }
            catch (OperationCanceledException)
            {
                // No se cierra: cortarlo a mitad puede dejar alguna app instalada a medias.
                Log.Warning("Se ha dejado de esperar a Ninite, pero sigue abierto: deja que termine y cierra su ventana.");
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
        // Para ArtCraft basta con la etiqueta (sin leer SHA256SUMS.txt ni gastar consultas de la API).
        : VersionOf(await LatestTagAsync($"storytold/{app.Key}", token));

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

    /// <summary>Quien firma ninite.exe (el «O=» de su certificado).</summary>
    private const string NiniteSigner = "Secure By Design Inc.";

    /// <summary>La etiqueta de la última versión de un repositorio de GitHub, sin gastar consultas de su API.</summary>
    private static async Task<string> LatestTagAsync(string repository, CancellationToken token) =>
        await GitHubReleases.LatestTagAsync(repository, token) ?? throw new InvalidOperationException("todavía no hay ninguna versión publicada");

    private static string VersionOf(string tag) => VersionNumber().Match(tag) is { Success: true } v ? v.Value : tag;

    /// <summary>
    /// Un nombre de archivo que viene de internet (SHA256SUMS.txt, latest.yml, la web del fabricante): solo vale un nombre,
    /// sin carpetas. Con «..\» o una ruta entera, el instalador se guardaría (y luego se borraría) fuera de su carpeta.
    /// </summary>
    private static string SafeFileName(string name) =>
        name.Trim('.', ' ').Length > 0 && name == Path.GetFileName(name) && name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0
            ? name
            : throw new InvalidOperationException($"el nombre del instalador publicado no es válido («{name}»)");

    /// <summary>
    /// Abre el instalador descargado de forma que nadie pueda cambiarlo, borrarlo ni renombrarlo mientras siga abierto: se
    /// comprueba (huella o firma) y se ejecuta sin soltarlo. Está en la carpeta temporal del usuario, donde cualquier
    /// programa sin permisos de administrador podría cambiarlo entre la comprobación y la instalación, que va como administrador.
    /// </summary>
    private static FileStream LockInstaller(string file) =>
        new(file, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.Asynchronous);

    private static InstallResult Fail(CatalogApp app, string reason)
    {
        Log.Error($"{app.Name}: no se ha podido instalar: {reason}.");
        return new InstallResult(app, InstallOutcome.Failed, reason);
    }

    /// <summary>Copia al registro de Overhaul lo que dice el de Windows Installer del fallo («Return value 3»).</summary>
    private static void KeepMsiLog(CatalogApp app, string log)
    {
        if (File.Exists(log) && Log.AddToolLog($"Registro de Windows Installer de {app.Name}", log, around: "Return value 3"))
        {
            Log.Info("Lo que dice Windows Installer del fallo está en el registro (botón «Abrir el registro»).");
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

    // https://us.download.nvidia.com/nvapp/client/11.0.9.585/x64/NVIDIA_app_v11.0.9.585_x64.exe
    [GeneratedRegex(@"https://[a-z0-9.-]+\.nvidia\.com/nvapp/client/(?<version>\d+(?:\.\d+)+)/(?<arch>x64|arm64)/[\w.-]+\.exe", RegexOptions.IgnoreCase)]
    private static partial Regex NvidiaInstaller();

    // https://drivers.amd.com/drivers/installer/26.20/whql/amd-software-adrenalin-edition-26.11.2-minimalsetup-261118_web.exe
    [GeneratedRegex(@"https://drivers\.amd\.com/[\w./-]*?amd-software-adrenalin-edition-(?<version>\d+(?:\.\d+)+)-minimalsetup-[\w.-]+\.exe", RegexOptions.IgnoreCase)]
    private static partial Regex AmdInstaller();
}
