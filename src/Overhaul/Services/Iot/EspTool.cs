using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;

namespace Overhaul.Services.Iot;

/// <summary>Lo que dice esptool de la placa conectada.</summary>
/// <param name="Family">La familia del chip, como la nombran los firmwares: «ESP32», «ESP32-S3», «ESP8266»…</param>
/// <param name="Description">Lo que dice esptool del chip: «ESP32-D0WD-V3 (revision v3.1)».</param>
/// <param name="FlashSize">La memoria flash, como la dice esptool («4MB»), o vacío si no la ha podido leer.</param>
public sealed record EspChip(string Family, string Description, string FlashSize, string Mac)
{
    public string Text => MachineInfo.JoinParts(Description, FlashSize.Length > 0 ? $"memoria de {FlashSize.Replace("MB", " MB")}" : "",
        Mac.Length > 0 ? $"MAC {Mac}" : "");
}

/// <summary>Una parte de un firmware ya descargada y la dirección de la memoria donde va.</summary>
public sealed record FlashPart(string File, long Offset);

/// <summary>
/// esptool, la herramienta oficial de Espressif para grabar los ESP32 y ESP8266. Se descarga la primera vez de sus
/// versiones de GitHub (comprobada con su huella y con la firma de Espressif) y se guarda en datos\descargas, como un
/// solo archivo esptool-vX.Y.Z.exe.
/// </summary>
internal static partial class EspTool
{
    private const string Repository = "espressif/esptool";
    private const string Signer = "Espressif Systems";

    /// <summary>La velocidad para grabar. Si falla a mitad (cables largos, chips CH340 baratos), se repite más despacio.</summary>
    private const int FastBaud = 460800;
    private const int SafeBaud = 115200;

    private static string Folder => AppPaths.Tools;

    /// <summary>El esptool ya descargado (la versión más nueva), o null si no hay ninguno.</summary>
    public static (string Version, string Path)? FindLocal()
    {
        try
        {
            if (!Directory.Exists(Folder)) return null;
            return Directory.EnumerateFiles(Folder, "esptool-v*.exe")
                .Select(file => (File: file, Match: ExeName().Match(System.IO.Path.GetFileName(file))))
                .Where(x => x.Match.Success && Version.TryParse(x.Match.Groups["version"].Value, out _))
                .OrderByDescending(x => Version.Parse(x.Match.Groups["version"].Value))
                .Select(x => (x.Match.Groups["version"].Value, x.File))
                .Cast<(string, string)?>()
                .FirstOrDefault();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Debug($"No se ha podido mirar si hay esptool descargado: {ex.Message}");
            return null;
        }
    }

    /// <summary>El esptool descargado o, si no hay ninguno, descarga el último de GitHub. Devuelve la ruta del programa.</summary>
    public static async Task<string> EnsureAsync(TaskContext context)
    {
        // El de la carpeta datos se comprueba cada vez antes de ejecutarlo: está en el USB, donde cualquiera puede dejar
        // otro programa con ese nombre, y Overhaul suele ir como administrador.
        while (FindLocal() is { } local)
        {
            if (Authenticode.IsSignedBy(local.Path, Signer, out var localDetail)) return local.Path;
            Log.Warning($"El esptool de la carpeta datos no está firmado por Espressif ({localDetail}): se borra y se descarga otra vez.");
            try
            {
                File.Delete(local.Path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new InvalidOperationException($"El esptool de la carpeta datos no es el de Espressif y no se ha podido borrar: bórralo a mano ({local.Path}).");
            }
        }

        context.Report("Buscando la última versión de esptool…");
        var release = await GitHubReleases.LatestAsync(Repository, context.Token)
                      ?? throw new InvalidOperationException("GitHub no tiene ninguna versión de esptool publicada.");
        var tag = release.Tag.StartsWith('v') ? release.Tag : "v" + release.Tag;
        var zipName = $"esptool-{tag}-windows-amd64.zip";
        var url = release.DownloadUrl(zipName);
        string? sha256 = null;
        if (release.Json is { } json && json.TryGetProperty("assets", out var assets))
        {
            foreach (var asset in assets.EnumerateArray())
            {
                if (asset.GetProperty("name").GetString() != zipName) continue;
                url = asset.GetProperty("browser_download_url").GetString() ?? url;
                if (asset.TryGetProperty("digest", out var digest) && digest.GetString() is { } text &&
                    text.StartsWith("sha256:", StringComparison.Ordinal))
                {
                    sha256 = text["sha256:".Length..].ToLowerInvariant();
                }
            }
        }

        var folder = AppPaths.Ensure(Folder);
        var target = System.IO.Path.Combine(folder, $"esptool-{tag}.exe");
        var zip = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "Overhaul", zipName);
        var partial = target + ".part";
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(zip)!);
        try
        {
            Log.Info($"Descargando esptool {tag} desde GitHub…");
            var hash = await Web.DownloadAsync(url, zip, (done, total) =>
                context.Report($"Descargando esptool… {ByteSize.Amount(done)}{(total is > 0 ? $" de {ByteSize.Amount(total.Value)}" : "")}",
                    total is > 0 ? done * 100.0 / total.Value : null), context.Token);
            // Sin la API de GitHub (limitada) no hay huella: queda la firma de Espressif, que se comprueba siempre.
            if (sha256 is not null && hash != sha256)
            {
                throw new InvalidDataException("La descarga de esptool no coincide con la huella SHA-256 publicada: se ha descartado.");
            }

            using (var archive = ZipFile.OpenRead(zip))
            {
                var entry = archive.Entries.FirstOrDefault(e => e.Name.Equals("esptool.exe", StringComparison.OrdinalIgnoreCase))
                            ?? throw new InvalidDataException("El paquete de esptool no trae esptool.exe.");
                entry.ExtractToFile(partial, overwrite: true);
            }
            if (!Authenticode.IsSignedBy(partial, Signer, out var detail))
            {
                throw new InvalidDataException($"esptool.exe no tiene la firma de Espressif ({detail}): se ha descartado.");
            }
            File.Move(partial, target, overwrite: true);
            Log.Success($"esptool {tag} descargado y comprobado (firma de Espressif{(sha256 is not null ? " y huella SHA-256" : "")}).");
        }
        finally
        {
            TryDelete(zip);
            TryDelete(partial);
        }

        foreach (var old in Directory.EnumerateFiles(folder, "esptool-v*.exe").Where(f => !f.Equals(target, StringComparison.OrdinalIgnoreCase)))
        {
            TryDelete(old);
        }
        return target;
    }

    /// <summary>Pregunta a la placa qué chip es y cuánta memoria tiene (esptool flash-id). No cambia nada en ella.</summary>
    public static async Task<EspChip> DetectAsync(string exe, string port, CancellationToken token)
    {
        var (code, output) = await RunAsync(exe, ["--port", port, "--baud", SafeBaud.ToString(), "flash-id"], null, token, TimeSpan.FromMinutes(1));
        if (code != 0) throw new InvalidOperationException(Explain(output, port));
        return ParseChip(output) ?? throw new InvalidOperationException("esptool no ha dicho qué chip es la placa.");
    }

    internal static EspChip? ParseChip(string output)
    {
        var detected = DetectedChip().Match(output);
        var described = ChipType().Match(output);
        if (!detected.Success && !described.Success) return null;
        var family = detected.Success ? detected.Groups["chip"].Value : described.Groups["desc"].Value;
        family = FamilyOf(family);
        var description = described.Success ? described.Groups["desc"].Value.Trim() : family;
        var flash = FlashSize().Match(output) is { Success: true } size ? size.Groups["size"].Value : "";
        var mac = MacAddress().Match(output) is { Success: true } m ? m.Groups["mac"].Value.ToUpperInvariant() : "";
        return new EspChip(family, description, flash, mac);
    }

    /// <summary>«ESP32-D0WD-V3» → «ESP32»; «ESP32-S3 (QFN56)» → «ESP32-S3»; «ESP8285» → «ESP8266».</summary>
    internal static string FamilyOf(string chip)
    {
        var text = chip.Trim().ToUpperInvariant();
        if (text.StartsWith("ESP8266") || text.StartsWith("ESP8285")) return "ESP8266";
        var match = Family().Match(text);
        return match.Success ? match.Value : text.Split(' ')[0];
    }

    /// <summary>
    /// Graba las partes en la placa (esptool write-flash). Con eraseAll borra antes toda la memoria (lo recomendable al
    /// cambiar de firmware: no quedan restos del anterior). Informa del progreso de 0 a 100.
    /// </summary>
    public static async Task FlashAsync(string exe, string port, IReadOnlyList<FlashPart> parts, bool eraseAll,
        Action<string, double?> progress, CancellationToken token)
    {
        var (code, output) = await WriteAsync(exe, port, parts, eraseAll, FastBaud, progress, token);
        if (code != 0 && FailedMidway(output))
        {
            // Si ha llegado a hablar con la placa y se ha cortado la comunicación a mitad, suele ser la velocidad (cables
            // largos, chips CH340 baratos): se repite más despacio. Otros fallos (no cabe, archivo malo) no se repiten.
            Log.Warning($"esptool ha fallado grabando a {FastBaud} baudios: se repite a {SafeBaud}.");
            (code, output) = await WriteAsync(exe, port, parts, eraseAll, SafeBaud, progress, token);
        }
        if (code != 0) throw new InvalidOperationException(Explain(output, port));
    }

    private static Task<(int, string)> WriteAsync(string exe, string port, IReadOnlyList<FlashPart> parts, bool eraseAll, int baud,
        Action<string, double?> progress, CancellationToken token)
    {
        var args = new List<string> { "--port", port, "--baud", baud.ToString(), "write-flash" };
        if (eraseAll) args.Add("--erase-all");
        args.AddRange(["--flash-size", "detect"]);
        foreach (var part in parts) args.AddRange([$"0x{part.Offset:x}", part.File]);

        var index = 0;
        var last = 0.0;
        progress(eraseAll ? "Borrando la memoria de la placa…" : "Conectando con la placa…", null);
        return RunAsync(exe, args, line =>
        {
            if (line.Contains("Erasing flash", StringComparison.OrdinalIgnoreCase))
            {
                progress("Borrando la memoria de la placa…", null);
                return;
            }
            if (!line.Contains("Writing", StringComparison.OrdinalIgnoreCase)) return;
            if (Percent().Match(line) is not { Success: true } match ||
                !double.TryParse(match.Groups["value"].Value, System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var percent)) return;
            // Cada parte empieza otra vez en 0 %: si baja mucho, es la siguiente.
            if (percent + 30 < last && index < parts.Count - 1) index++;
            last = percent;
            var overall = (index + Math.Clamp(percent, 0, 100) / 100) / parts.Count * 100;
            progress($"Grabando la placa… {overall:0} %", overall);
        }, token, TimeSpan.FromMinutes(10));
    }

    /// <summary>Si la comunicación con la placa se ha cortado o ha llegado mal a mitad de grabar.</summary>
    private static bool FailedMidway(string output) =>
        !CouldNotConnect(output) &&
        new[] { "Timed out", "Packet content transfer stopped", "Invalid head of packet", "MD5 of file does not match",
                "Serial data stream stopped", "returned no data", "SerialException" }
            .Any(text => output.Contains(text, StringComparison.OrdinalIgnoreCase));

    private static bool CouldNotConnect(string output) =>
        output.Contains("Failed to connect", StringComparison.OrdinalIgnoreCase) ||
        output.Contains("could not open port", StringComparison.OrdinalIgnoreCase) ||
        output.Contains("No serial data received", StringComparison.OrdinalIgnoreCase);

    /// <summary>Lo que ha ido mal, dicho para quien no conoce esptool. El detalle completo queda en el registro.</summary>
    internal static string Explain(string output, string port)
    {
        if (output.Contains("could not open port", StringComparison.OrdinalIgnoreCase) ||
            output.Contains("port is busy", StringComparison.OrdinalIgnoreCase))
        {
            return $"El puerto {port} está ocupado o ya no está: cierra Arduino IDE, otros monitores serie o cualquier programa que lo use, y comprueba que la placa sigue enchufada.";
        }
        if (CouldNotConnect(output))
        {
            return "La placa no contesta. Mantén pulsado su botón BOOT (o IO0), vuelve a pulsar «Grabar» o «Ver la placa» y suéltalo cuando empiece. Si sigue igual, prueba con otro cable USB: algunos solo cargan.";
        }
        if (output.Contains("will not fit", StringComparison.OrdinalIgnoreCase) ||
            output.Contains("does not fit", StringComparison.OrdinalIgnoreCase) ||
            output.Contains("exceeds", StringComparison.OrdinalIgnoreCase))
        {
            return "El firmware no cabe en la memoria de esta placa.";
        }
        var error = output.Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.StartsWith("A fatal error", StringComparison.OrdinalIgnoreCase) ||
                                                                               l.StartsWith("ERROR", StringComparison.OrdinalIgnoreCase));
        return error is { Length: > 0 } ? $"esptool no ha podido terminar: {error}" : "esptool no ha podido terminar: el detalle está en el registro.";
    }

    /// <summary>
    /// Ejecuta esptool sin ventana y pasa a onLine cada línea que escribe, también las de su barra de progreso, que se
    /// reescriben con \r. Cancelar lo cierra. Lo que escribe queda en el registro (en modo detallado).
    /// </summary>
    private static async Task<(int ExitCode, string Output)> RunAsync(string exe, IReadOnlyList<string> args, Action<string>? onLine,
        CancellationToken token, TimeSpan timeout)
    {
        var info = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var arg in args) info.ArgumentList.Add(arg);
        // Sin colores ni dibujos de consola, en UTF-8 y sin esperar a llenar un búfer.
        info.Environment["PYTHONIOENCODING"] = "utf-8";
        info.Environment["PYTHONUNBUFFERED"] = "1";
        info.Environment["NO_COLOR"] = "1";
        info.Environment["TERM"] = "dumb";
        info.Environment["COLUMNS"] = "160";

        Log.Debug($"esptool {string.Join(' ', args.Select(a => a.Contains(' ') ? $"\"{a}\"" : a))}");
        using var process = Process.Start(info) ?? throw new InvalidOperationException("no se ha podido abrir esptool");
        var output = new StringBuilder();
        var gate = new object();
        void Add(string line)
        {
            lock (gate) output.AppendLine(line);
            if (line.Length > 0) onLine?.Invoke(line);
        }
        var reading = Task.WhenAll(ReadLinesAsync(process.StandardOutput, Add), ReadLinesAsync(process.StandardError, Add));

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(timeout);
        try
        {
            await process.WaitForExitAsync(limit.Token);
            await reading;
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch (Exception) { /* Ya había terminado. */ }
            token.ThrowIfCancellationRequested();
            throw new TimeoutException("esptool no ha terminado a tiempo.");
        }

        var text = output.ToString();
        foreach (var line in text.Split('\n').Select(l => l.TrimEnd()).Where(l => l.Length > 0).Distinct().TakeLast(25))
        {
            Log.Debug($"   esptool: {line}");
        }
        return (process.ExitCode, text);
    }

    /// <summary>Lee de a trozos y corta en \n y en \r (la barra de progreso se reescribe con \r, sin saltar de línea).</summary>
    private static async Task ReadLinesAsync(StreamReader reader, Action<string> onLine)
    {
        var buffer = new char[4096];
        var line = new StringBuilder();
        int read;
        while ((read = await reader.ReadAsync(buffer, CancellationToken.None)) > 0)
        {
            for (var i = 0; i < read; i++)
            {
                var c = buffer[i];
                if (c is '\n' or '\r')
                {
                    if (line.Length > 0) onLine(line.ToString());
                    line.Clear();
                }
                else line.Append(c);
            }
        }
        if (line.Length > 0) onLine(line.ToString());
    }

    private static void TryDelete(string file)
    {
        try { if (File.Exists(file)) File.Delete(file); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Log.Debug($"No se ha podido borrar {file}: {ex.Message}"); }
    }

    [GeneratedRegex(@"^esptool-v(?<version>\d+(\.\d+){1,3})\.exe$", RegexOptions.IgnoreCase)]
    private static partial Regex ExeName();

    [GeneratedRegex(@"Detecting chip type\W*(?<chip>ESP[\w-]+)", RegexOptions.IgnoreCase)]
    private static partial Regex DetectedChip();

    [GeneratedRegex(@"(?:Chip type|Chip is):?\s+(?<desc>[^\r\n]+)", RegexOptions.IgnoreCase)]
    private static partial Regex ChipType();

    [GeneratedRegex(@"ESP32(-(S31|S2|S3|C2|C3|C5|C61|C6|H2|H4|P4))?")]
    private static partial Regex Family();

    [GeneratedRegex(@"Detected flash size:\s*(?<size>\d+\s*[KM]B)", RegexOptions.IgnoreCase)]
    private static partial Regex FlashSize();

    [GeneratedRegex(@"MAC:\s*(?<mac>([0-9a-f]{2}:){5}[0-9a-f]{2})", RegexOptions.IgnoreCase)]
    private static partial Regex MacAddress();

    [GeneratedRegex(@"(?<value>\d{1,3}(\.\d+)?)\s?%")]
    private static partial Regex Percent();
}
