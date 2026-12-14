using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace Overhaul.Services.Updates;

/// <summary>Una app con versión nueva según winget. RequiresExplicit: su autor pide actualizarla solo a propósito.</summary>
public sealed record WingetUpgrade(string Name, string Id, string Version, string Available, string Source, bool RequiresExplicit)
{
    /// <summary>
    /// Si winget ha recortado el Id con «…» porque la tabla no cabía: con él no se puede pedir la actualización
    /// (winget respondería que no la encuentra).
    /// </summary>
    public bool IsIdCut => Id.EndsWith('…');
}

/// <summary>
/// winget, el gestor de paquetes que trae Windows 10 y 11 (forma parte del «Instalador de aplicaciones» de la Store).
/// No tiene una salida pensada para programas: su resultado es una tabla de texto, que se lee por la posición de las
/// columnas (Nombre, Id, Versión, Disponible, Origen), tomada de la cabecera, así que vale en cualquier idioma. winget
/// alinea por el ancho en pantalla: los caracteres chinos, japoneses o coreanos y los emojis ocupan dos posiciones.
/// </summary>
internal static partial class Winget
{
    /// <summary>
    /// Ruta de winget.exe, o null si no está. Lo normal es el alias del usuario en WindowsApps; si Overhaul se ha abierto
    /// con otra cuenta de administrador, que no lo tiene, se busca el ejecutable dentro del paquete.
    /// </summary>
    public static string? FindExecutable()
    {
        var alias = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Microsoft\WindowsApps\winget.exe");
        if (File.Exists(alias)) return alias;
        try
        {
            var windowsApps = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "WindowsApps");
            return new DirectoryInfo(windowsApps).EnumerateDirectories("Microsoft.DesktopAppInstaller_*__8wekyb3d8bbwe")
                .OrderByDescending(d => d.LastWriteTimeUtc)
                .Select(d => Path.Combine(d.FullName, "winget.exe"))
                .FirstOrDefault(File.Exists);
        }
        catch (Exception)
        {
            return null;
        }
    }

    public static async Task<IReadOnlyList<WingetUpgrade>> ListUpgradesAsync(string winget, CancellationToken token)
    {
        var (code, output) = await RunAsync(winget, "upgrade --accept-source-agreements --disable-interactivity", token, TimeSpan.FromMinutes(5));
        var (rows, unreadable) = Parse(output);
        if (unreadable > 0)
        {
            // Que no se pueda leer una fila no debe acabar en «todo al día».
            if (rows.Count == 0) throw new InvalidOperationException("no se ha podido leer la lista de actualizaciones de winget");
            Log.Warning($"winget: {(unreadable == 1 ? "una fila de su lista no se ha podido leer y no sale" : $"{unreadable} filas de su lista no se han podido leer y no salen")}.");
        }
        var upgrades = rows
            .Where(u => !u.Id.Equals("Microsoft.AppInstaller", StringComparison.OrdinalIgnoreCase)) // winget no se actualiza a sí mismo
            .ToList();
        if (upgrades.Count == 0 && code != 0 && unchecked((uint)code) != NoApplicationsFound)
        {
            throw new InvalidOperationException($"winget no ha podido buscar actualizaciones: {ErrorText(code)}.");
        }
        return upgrades;
    }

    /// <summary>Actualiza una app, sin ventanas. Lo que esté instalando no se puede interrumpir a medias.</summary>
    public static async Task<(bool Succeeded, bool RebootRequired, string Message)> UpgradeAsync(string winget, WingetUpgrade upgrade)
    {
        var source = upgrade.Source.Length > 0 ? $" --source \"{upgrade.Source}\"" : "";
        var (code, _) = await RunAsync(winget,
            $"upgrade --id \"{upgrade.Id}\" --exact{source} --silent --accept-package-agreements --accept-source-agreements --disable-interactivity",
            CancellationToken.None, TimeSpan.FromMinutes(30));
        return unchecked((uint)code) switch
        {
            0 => (true, false, $"Actualizada a la {upgrade.Available}"),
            RebootRequiredToFinish or RebootInitiated => (true, true, $"Actualizada a la {upgrade.Available}: falta reiniciar"),
            _ => (false, false, ErrorText(code)),
        };
    }

    /// <summary>
    /// Instala una app del catálogo de winget (source «winget») o de la Microsoft Store («msstore»), sin ventanas.
    /// Lo que esté instalando no se puede interrumpir a medias.
    /// </summary>
    public static async Task<(bool Succeeded, bool RebootRequired, string Message)> InstallAsync(string winget, string id, string source)
    {
        var (code, _) = await RunAsync(winget,
            $"install --id \"{id}\" --exact --source {source} --silent --accept-package-agreements --accept-source-agreements --disable-interactivity",
            CancellationToken.None, TimeSpan.FromMinutes(30));
        return unchecked((uint)code) switch
        {
            0 => (true, false, "Instalada"),
            RebootRequiredToFinish or RebootInitiated => (true, true, "Instalada: falta reiniciar el equipo"),
            // Si ya está, winget intenta actualizarla; si no hay versión nueva, devuelve «no hay actualización aplicable».
            AlreadyInstalled or UpdateNotApplicable => (true, false, "Ya estaba instalada y al día"),
            NoApplicationsFound => (false, false, "winget ya no la tiene en su catálogo"),
            _ => (false, false, ErrorText(code)),
        };
    }

    // ---- Leer la tabla ----

    /// <summary>Las filas de todas las tablas, y cuántas no se han podido leer.</summary>
    private static (List<WingetUpgrade> Upgrades, int Unreadable) Parse(string output)
    {
        // Los avisos de progreso se reescriben en la misma línea con \r: de cada línea vale lo que hay tras el último.
        var lines = output.Replace("\r\n", "\n").Split('\n')
            .Select(line => line.LastIndexOf('\r') is var r and >= 0 ? line[(r + 1)..] : line)
            .Select(line => line.TrimEnd())
            .ToList();

        var upgrades = new List<WingetUpgrade>();
        var unreadable = 0;
        for (var i = 1; i < lines.Count; i++)
        {
            // Una tabla es una cabecera seguida de una línea de guiones.
            if (!Separator().IsMatch(lines[i])) continue;
            var header = lines[i - 1];
            var columns = Words().Matches(header).Select(m => ScreenWidth(header[..m.Index])).ToList();
            if (columns.Count < 4) continue;

            // Las tablas que van después de una explicación («…requieren un destino explícito para la actualización:»)
            // son de apps que su autor pide actualizar solo a propósito.
            var requiresExplicit = i >= 2 && lines[i - 2].EndsWith(':');

            // Las filas llegan hasta la primera línea vacía, la explicación o la cabecera de otra tabla; la última puede ser
            // el recuento («9 actualizaciones disponibles.»).
            var block = new List<string>();
            for (var j = i + 1; j < lines.Count && lines[j].Length > 0 && !lines[j].EndsWith(':') &&
                                !(j + 1 < lines.Count && Separator().IsMatch(lines[j + 1])); j++)
            {
                block.Add(lines[j]);
            }
            for (var j = 0; j < block.Count; j++)
            {
                var row = block[j];
                var id = Cell(row, columns, 1);
                var available = Cell(row, columns, 3);
                if (id.Length == 0 || id.Contains(' ') || available.Length == 0)
                {
                    if (j < block.Count - 1) unreadable++;
                    continue;
                }
                upgrades.Add(new WingetUpgrade(Cell(row, columns, 0), id, Cell(row, columns, 2), available,
                    columns.Count > 4 ? Cell(row, columns, 4) : "", requiresExplicit));
            }
            i += block.Count;
        }
        return (upgrades, unreadable);
    }

    /// <summary>El texto de esa columna de la fila (columns son posiciones en pantalla, no en caracteres).</summary>
    private static string Cell(string row, List<int> columns, int column)
    {
        var start = IndexAt(row, columns[column]);
        if (start >= row.Length) return "";
        var end = column + 1 < columns.Count ? IndexAt(row, columns[column + 1]) : row.Length;
        return row[start..end].Trim();
    }

    /// <summary>El primer carácter que empieza en esa posición de pantalla o después (o el final de la línea).</summary>
    private static int IndexAt(string text, int position)
    {
        var width = 0;
        for (var i = 0; i < text.Length; i++)
        {
            if (width >= position) return i;
            if (char.IsHighSurrogate(text[i]) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
            {
                width += Width(char.ConvertToUtf32(text[i], text[i + 1]));
                i++;
            }
            else
            {
                width += Width(text[i]);
            }
        }
        return text.Length;
    }

    private static int ScreenWidth(string text)
    {
        var width = 0;
        for (var i = 0; i < text.Length; i++)
        {
            if (char.IsHighSurrogate(text[i]) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
            {
                width += Width(char.ConvertToUtf32(text[i], text[i + 1]));
                i++;
            }
            else
            {
                width += Width(text[i]);
            }
        }
        return width;
    }

    /// <summary>
    /// Cuántas posiciones ocupa un carácter en la consola: 2 los anchos de Unicode (chino, japonés, coreano, formas de
    /// ancho completo y emojis), 0 los acentos sueltos que se combinan con la letra anterior, y 1 el resto.
    /// </summary>
    private static int Width(int codePoint) => codePoint switch
    {
        >= 0x0300 and <= 0x036F => 0,
        >= 0x1100 and <= 0x115F or >= 0x2E80 and <= 0x303E or >= 0x3041 and <= 0x33FF or >= 0x3400 and <= 0x4DBF
            or >= 0x4E00 and <= 0x9FFF or >= 0xA000 and <= 0xA4CF or >= 0xAC00 and <= 0xD7A3 or >= 0xF900 and <= 0xFAFF
            or >= 0xFE30 and <= 0xFE4F or >= 0xFF00 and <= 0xFF60 or >= 0xFFE0 and <= 0xFFE6
            or >= 0x1F300 and <= 0x1F64F or >= 0x1F900 and <= 0x1F9FF or >= 0x20000 and <= 0x3FFFD => 2,
        _ => 1,
    };

    [GeneratedRegex(@"^-{5,}$")]
    private static partial Regex Separator();

    [GeneratedRegex(@"\S+")]
    private static partial Regex Words();

    // ---- Ejecutar winget ----

    private static async Task<(int ExitCode, string Output)> RunAsync(string winget, string arguments, CancellationToken token, TimeSpan timeout)
    {
        var info = new ProcessStartInfo(winget, arguments)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        using var process = Process.Start(info) ?? throw new InvalidOperationException("No se ha podido abrir winget.");
        var output = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
        var error = process.StandardError.ReadToEndAsync(CancellationToken.None);

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(timeout);
        try
        {
            await process.WaitForExitAsync(limit.Token);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch (Exception) { /* Ya había terminado. */ }
            if (token.IsCancellationRequested) throw;
            throw new TimeoutException($"winget no ha terminado en {timeout.TotalMinutes:0} minutos y se ha detenido.");
        }
        return (process.ExitCode, await output + await error);
    }

    // ---- Códigos de winget (https://aka.ms/winget-returncodes) ----

    private const uint NoApplicationsFound = 0x8A150014;
    private const uint RebootRequiredToFinish = 0x8A150109;
    private const uint RebootInitiated = 0x8A15010B;
    private const uint AlreadyInstalled = 0x8A150061;
    private const uint UpdateNotApplicable = 0x8A15002B;

    public static string ErrorText(int exitCode) => unchecked((uint)exitCode) switch
    {
        0x8A150101 or 0x8A150103 => "la app está abierta: ciérrala y vuelve a intentarlo",
        0x8A150102 => "hay otra instalación en marcha; inténtalo en unos minutos",
        0x8A150105 => "no hay espacio suficiente en el disco",
        0x8A150107 or 0x8A150008 => "no se ha podido descargar (revisa la conexión a internet)",
        0x8A15010A => "hay que reiniciar el equipo antes de actualizarla",
        0x8A15010C => "se ha cancelado",
        0x8A15010F => "la política de la empresa no lo permite",
        0x8A15002B => "ya no hay una versión nueva que se pueda instalar",
        0x8A150010 => "no hay un instalador para este equipo",
        0x8A150011 => "la descarga no coincide con la oficial y se ha descartado por seguridad",
        0x8A150014 => "winget ya no la encuentra instalada",
        0x8A15000F or 0x8A150044 => "no se ha podido leer el catálogo de winget (revisa la conexión a internet)",
        var code => $"winget ha terminado con el código 0x{code:X8}",
    };
}
