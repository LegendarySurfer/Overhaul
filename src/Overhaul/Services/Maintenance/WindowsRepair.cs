using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace Overhaul.Services.Maintenance;

public enum RepairOutcome
{
    /// <summary>No había nada dañado.</summary>
    Healthy,

    /// <summary>Había algo dañado y se ha reparado.</summary>
    Repaired,

    /// <summary>Había algo dañado y no se ha podido reparar (todo o parte).</summary>
    NotRepaired,

    /// <summary>La herramienta no ha podido terminar.</summary>
    Failed,

    /// <summary>Solo se ha comprobado (sin reparar) y hay algo dañado que se puede reparar.</summary>
    Damaged,
}

/// <summary>Lo que ha dado un paso de la reparación: el resultado, el texto para el usuario y si hay que reiniciar.</summary>
public sealed record RepairResult(RepairOutcome Outcome, string Message, bool RestartNeeded = false);

/// <summary>
/// Reparar Windows como se haría desde la consola con «DISM /Online /Cleanup-Image /RestoreHealth» y «sfc /scannow»:
/// primero DISM repara el almacén de componentes (la copia de los archivos de Windows de la que se sacan las
/// reparaciones), descargando de Windows Update lo que haga falta, y después SFC repara con él los archivos del sistema.
/// DISM se usa con su API (dismapi.dll): da el progreso, se puede cancelar de forma limpia y dice si había daños.
/// SFC no tiene API: se ejecuta sin ventana y se lee su salida (progreso y mensaje final, en el idioma de Windows) y
/// las líneas [SR] que deja en CBS.log (en inglés siempre).
/// Todo necesita permisos de administrador.
/// </summary>
public static partial class WindowsRepair
{
    private const string CbsLog = @"Logs\CBS\CBS.log";

    /// <summary>
    /// Windows tiene algo a medio instalar o reparar que necesita un reinicio: la clave RebootPending de CBS o el
    /// WinSxS\pending.xml (con este, SFC no funciona hasta reiniciar).
    /// </summary>
    public static bool RestartPending()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\RebootPending");
            return key is not null ||
                   File.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), @"WinSxS\pending.xml"));
        }
        catch (Exception)
        {
            return false;
        }
    }

    // ---- DISM ----

    /// <summary>
    /// Comprueba el almacén de componentes (como /ScanHealth) y, si está dañado, lo repara (como /RestoreHealth).
    /// progress va de 0 a 1.
    /// </summary>
    public static Task<RepairResult> RestoreHealthAsync(Action<string, double> progress, CancellationToken token) => Task.Run(() =>
    {
        uint? session = null;
        try
        {
            // Dentro del try: los errores al abrir DISM (sin permisos, otra reparación en marcha…) también se explican.
            Dism.Initialize();
            session = Dism.OpenOnline();
            progress("Comprobando la imagen de Windows (DISM)…", 0);
            var state = Dism.CheckHealth(session.Value, fraction => progress("Comprobando la imagen de Windows (DISM)…", fraction * 0.5), token);
            Log.Debug($"DISM: estado de la imagen de Windows: {state}.");
            switch (state)
            {
                case Dism.HealthState.Healthy:
                    return new RepairResult(RepairOutcome.Healthy, "La imagen de Windows está bien: no tiene daños.");
                case Dism.HealthState.NonRepairable:
                    return new RepairResult(RepairOutcome.NotRepaired,
                        "La imagen de Windows está tan dañada que DISM no puede repararla. Lo que queda es reinstalar Windows conservando " +
                        $"tus archivos y aplicaciones: {HowToReinstall()}");
            }

            progress("Reparando la imagen de Windows (DISM)…", 0.5);
            var hr = Dism.RestoreHealth(session.Value, fraction => progress("Reparando la imagen de Windows (DISM)…", 0.5 + fraction * 0.5), token);
            var restart = hr is Dism.SuccessRestartRequired or Dism.SuccessRestartRequiredHresult;
            return new RepairResult(RepairOutcome.Repaired,
                "La imagen de Windows estaba dañada y se ha reparado" + (restart ? "; falta reiniciar el equipo." : "."), restart);
        }
        catch (DismException ex)
        {
            Log.Warning($"DISM ha fallado con 0x{ex.HResult:X8}: {ex.Message}");
            return new RepairResult(RepairOutcome.Failed, Dism.Explain(ex));
        }
        finally
        {
            if (session is { } open) Dism.Close(open);
        }
    }, token);

    /// <summary>
    /// Solo comprueba el almacén de componentes (como /ScanHealth), sin reparar nada: para la comprobación de Inicio.
    /// Damaged si tiene daños que DISM puede reparar; NotRepaired si ni DISM puede. progress va de 0 a 1.
    /// </summary>
    public static Task<RepairResult> ScanHealthAsync(Action<string, double> progress, CancellationToken token) => Task.Run(() =>
    {
        uint? session = null;
        try
        {
            Dism.Initialize();
            session = Dism.OpenOnline();
            progress(DismCheckStatus, 0);
            var state = Dism.CheckHealth(session.Value, fraction => progress(DismCheckStatus, fraction), token);
            Log.Debug($"DISM: estado de la imagen de Windows: {state}.");
            return state switch
            {
                Dism.HealthState.Healthy => new RepairResult(RepairOutcome.Healthy, "La imagen de Windows está bien: no tiene daños."),
                Dism.HealthState.NonRepairable => new RepairResult(RepairOutcome.NotRepaired,
                    "La imagen de Windows está tan dañada que DISM no puede repararla. Lo que queda es reinstalar Windows conservando " +
                    $"tus archivos y aplicaciones: {HowToReinstall()}"),
                _ => new RepairResult(RepairOutcome.Damaged, "La imagen de Windows tiene daños que se pueden reparar."),
            };
        }
        catch (DismException ex)
        {
            Log.Warning($"DISM ha fallado con 0x{ex.HResult:X8}: {ex.Message}");
            return new RepairResult(RepairOutcome.Failed, Dism.Explain(ex));
        }
        finally
        {
            if (session is { } open) Dism.Close(open);
        }
    }, token);

    public const string DismCheckStatus = "Comprobando la imagen de Windows (DISM)…";

    /// <summary>
    /// Cómo reinstalar Windows encima conservando archivos y aplicaciones. «Reinstalar ahora» (Corregir problemas con
    /// Windows Update) solo está en Windows 11 22H2 y posteriores, con las actualizaciones de 2024; en Windows 10, con la
    /// herramienta de Microsoft.
    /// </summary>
    private static string HowToReinstall() => Environment.OSVersion.Version.Build >= 22621
        ? "en Configuración › Sistema › Recuperación › Reinstalar ahora o, si no te sale, con el Asistente de instalación de " +
          "Windows 11 de la web de Microsoft."
        : "con la Herramienta de creación de medios de Windows 10 de la web de Microsoft, eligiendo «Actualizar este equipo ahora».";

    // ---- SFC ----

    /// <summary>Lo que dice la barra de abajo mientras trabaja SFC: casi todo el tiempo está comprobando.</summary>
    public const string SfcStatus = "Comprobando los archivos del sistema (SFC)…";

    /// <summary>
    /// Ejecuta «sfc /scannow» y espera a que termine. progress va de 0 a 1. Si se cancela, se cierra sfc.exe: es lo mismo
    /// que cerrar su ventana, y Windows lo tiene previsto (las reparaciones se hacen en una transacción al final).
    /// </summary>
    public static Task<RepairResult> ScanNowAsync(Action<string, double> progress, CancellationToken token) =>
        RunSfcAsync(repair: true, progress, token);

    /// <summary>
    /// Ejecuta «sfc /verifyonly»: comprueba los archivos protegidos sin cambiar nada (para la comprobación de Inicio).
    /// Damaged si ha encontrado archivos dañados. Solo da Healthy si CBS.log dice que ha terminado.
    /// </summary>
    public static Task<RepairResult> VerifyOnlyAsync(Action<string, double> progress, CancellationToken token) =>
        RunSfcAsync(repair: false, progress, token);

    private static async Task<RepairResult> RunSfcAsync(bool repair, Action<string, double> progress, CancellationToken token)
    {
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var cbs = Path.Combine(windows, CbsLog);
        var start = CbsLength(cbs);
        var argument = repair ? "/scannow" : "/verifyonly";

        var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "sfc.exe"), argument)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        Log.Debug($"Ejecutando sfc {argument}");
        using var process = Process.Start(info) ?? throw new InvalidOperationException("No se ha podido abrir sfc.exe.");
        var output = new StringBuilder();
        var reading = ReadOutputAsync(process.StandardOutput.BaseStream, output, percent => progress(SfcStatus, percent / 100.0));
        var errors = process.StandardError.ReadToEndAsync(CancellationToken.None);
        try
        {
            await process.WaitForExitAsync(token);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch (Exception) { /* Ya había terminado. */ }
            Log.Warning("SFC se ha detenido a medias (cancelado).");
            throw;
        }
        await reading;
        var text = output.ToString();
        var error = (await errors).Trim();
        Log.Debug($"sfc.exe ha terminado con el código {process.ExitCode}.");

        var message = FinalMessage(text) ?? (error.Length > 0 ? error : null);
        var (repaired, unrepaired, damaged, finished) = ReadCbs(cbs, start, repair);
        // Sin reparar, el resultado sale de CBS.log, que puede escribirse un poco después de que acabe sfc.exe: se espera algo.
        for (var retry = 0; !repair && !finished && damaged == 0 && retry < 3; retry++)
        {
            await Task.Delay(TimeSpan.FromSeconds(1), CancellationToken.None);
            (repaired, unrepaired, damaged, finished) = ReadCbs(cbs, start, repair);
        }
        Log.Debug($"SFC según CBS.log: {repaired} reparados, {unrepaired} sin reparar, {damaged} dañados, {(finished ? "terminado" : "sin terminar")}.");
        if (message is not null) Log.Info($"SFC: {message}");

        if (!repair)
        {
            // Sin reparar, el mensaje de SFC solo dice si ha visto daños (en el idioma de Windows): manda CBS.log.
            if (damaged > 0)
            {
                return new RepairResult(RepairOutcome.Damaged,
                    $"SFC ha encontrado {MachineInfo.Plural(damaged, "archivo dañado", "archivos dañados")} (no ha cambiado nada).");
            }
            if (finished) return new RepairResult(RepairOutcome.Healthy, "SFC no ha encontrado ningún archivo dañado.");
            // El mensaje de SFC no vale como motivo (puede decir que todo está bien): se pone después, como lo que dijo.
            return new RepairResult(RepairOutcome.Failed,
                $"SFC ha terminado (código {process.ExitCode}), pero no se ha podido confirmar el resultado en CBS.log" +
                (message is not null ? $". SFC dice: «{message.TrimEnd('.')}»." : "."));
        }

        var restart = RestartPending();
        if (unrepaired > 0)
        {
            return new RepairResult(RepairOutcome.NotRepaired,
                message ?? $"SFC ha encontrado {MachineInfo.Plural(unrepaired, "archivo dañado", "archivos dañados")} que no ha podido reparar.", restart);
        }
        if (repaired > 0) return new RepairResult(RepairOutcome.Repaired, message ?? "SFC ha encontrado archivos dañados y los ha reparado.", restart);
        if (finished || (process.ExitCode == 0 && message is not null))
        {
            return new RepairResult(RepairOutcome.Healthy, message ?? "SFC no ha encontrado ningún archivo dañado.", restart);
        }
        return new RepairResult(RepairOutcome.Failed, message ?? $"SFC no ha podido terminar (código {process.ExitCode}).", restart);
    }

    /// <summary>
    /// Lee la salida de SFC según llega. Con la salida redirigida escribe en UTF-16 (y en la página de códigos de la
    /// consola en versiones antiguas): se mira en los primeros bytes. El progreso son líneas «… 45 % …» separadas con \r.
    /// </summary>
    private static async Task ReadOutputAsync(Stream stream, StringBuilder output, Action<int> percent)
    {
        var buffer = new byte[4096];
        Decoder? decoder = null;
        var chars = new char[8192];
        var last = -1;
        int read;
        while ((read = await stream.ReadAsync(buffer)) > 0)
        {
            decoder ??= (read >= 2 && buffer[1] == 0 ? Encoding.Unicode : ConsoleEncoding()).GetDecoder();
            var count = decoder.GetChars(buffer, 0, read, chars, 0);
            output.Append(chars, 0, count);
            var tail = output.ToString(Math.Max(0, output.Length - 200), Math.Min(200, output.Length));
            if (Percent().Matches(tail) is { Count: > 0 } matches && int.TryParse(matches[^1].Groups[1].Value, out var value) && value != last)
            {
                last = Math.Clamp(value, 0, 100);
                percent(last);
            }
        }
    }

    private static Encoding ConsoleEncoding()
    {
        try
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            return Encoding.GetEncoding((int)GetOEMCP());
        }
        catch (Exception)
        {
            return Encoding.Default;
        }
    }

    /// <summary>
    /// El mensaje con el que acaba SFC («Protección de recursos de Windows no encontró ninguna infracción de integridad.»),
    /// en el idioma de Windows: la primera frase del primer párrafo que viene después de la última línea de progreso. Si
    /// no ha llegado a comprobar nada (falta reiniciar, no hay permisos…), la del último párrafo.
    /// </summary>
    private static string? FinalMessage(string output)
    {
        // Cada línea acaba en \r\n y el progreso se reescribe con \r: de cada línea vale lo último que se escribió.
        var lines = output.Replace("\0", "").Split('\n').Select(l => l.TrimEnd('\r').Split('\r').Last().Trim()).ToList();
        var lastProgress = lines.FindLastIndex(l => Percent().IsMatch(l));
        var paragraphs = new List<List<string>>();
        var current = new List<string>();
        foreach (var line in lines.Skip(lastProgress + 1).Append(""))
        {
            if (line.Length > 0)
            {
                current.Add(line);
            }
            else if (current.Count > 0)
            {
                paragraphs.Add(current);
                current = [];
            }
        }
        if (paragraphs.Count == 0) return null;
        var text = string.Join(" ", lastProgress >= 0 ? paragraphs[0] : paragraphs[^1]);
        var end = FirstSentenceEnd().Match(text);
        return end.Success ? text[..(end.Index + 1)] : text;
    }

    private static long CbsLength(string file)
    {
        try
        {
            return new FileInfo(file).Length;
        }
        catch (Exception)
        {
            return 0;
        }
    }

    private const string CannotRepair = "Cannot repair member file";
    private const string CannotVerify = "Cannot verify component files for";
    private const string HashesFor = "Hashes for file member";
    private static readonly string[] RepairedPrefixes = ["Repairing corrupted file", "Repaired file"];

    /// <summary>
    /// Cuenta en lo que SFC ha añadido a CBS.log los archivos reparados y los que no se han podido reparar, y si llegó a
    /// terminar. Se cuentan archivos, no líneas (un mismo archivo puede salir varias veces), y un archivo que sale como
    /// «no se puede reparar» y después como reparado cuenta como reparado. Si el archivo ha encogido (Windows lo archiva
    /// al crecer), se lee entero.
    /// Damaged (para «sfc /verifyonly», que no repara): los archivos y componentes distintos que ha visto dañados, con las
    /// líneas de arriba, las de «Hashes for file member … do not match» y las de «Cannot verify component files».
    /// </summary>
    private static (int Repaired, int Unrepaired, int Damaged, bool Finished) ReadCbs(string file, long start, bool repair = true)
    {
        try
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length >= start) stream.Seek(start, SeekOrigin.Begin);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            // Nombre del archivo → la línea de CBS.log, para el registro.
            var unrepaired = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var repaired = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var damaged = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            bool finished = false, allRepaired = false;
            while (reader.ReadLine() is { } line)
            {
                var hashes = line.IndexOf(HashesFor, StringComparison.OrdinalIgnoreCase);
                if (hashes >= 0 && line.IndexOf("do not match", hashes, StringComparison.OrdinalIgnoreCase) is var end and > 0)
                {
                    var detail = line[(hashes + HashesFor.Length)..end].Trim();
                    damaged[CbsFileName(detail)] = detail;
                    continue;
                }
                var at = line.IndexOf("[SR] ", StringComparison.Ordinal);
                if (at < 0) continue;
                var entry = line[(at + 5)..].Trim();
                if (entry.StartsWith(CannotVerify, StringComparison.OrdinalIgnoreCase))
                {
                    // «Cannot verify component files for Microsoft-Windows-Algo, manifest is damaged (TRUE)».
                    var component = entry[CannotVerify.Length..].Split(',')[0].Trim();
                    damaged[component] = entry;
                }
                else if (entry.StartsWith(CannotRepair, StringComparison.OrdinalIgnoreCase))
                {
                    var detail = entry[CannotRepair.Length..].Trim();
                    var name = CbsFileName(detail);
                    repaired.Remove(name);
                    unrepaired[name] = detail;
                }
                else if (RepairedPrefixes.FirstOrDefault(p => entry.StartsWith(p, StringComparison.OrdinalIgnoreCase)) is { } prefix)
                {
                    var name = CbsFileName(entry[prefix.Length..]);
                    unrepaired.Remove(name);
                    repaired[name] = entry;
                }
                else if (entry.StartsWith("Verify complete", StringComparison.OrdinalIgnoreCase) ||
                         entry.StartsWith("Repair complete", StringComparison.OrdinalIgnoreCase) ||
                         entry.Contains("Transaction completed", StringComparison.OrdinalIgnoreCase))
                {
                    finished = true;
                    // «Verify and Repair Transaction completed. All files and registry keys listed in this transaction have been successfully repaired»
                    if (entry.Contains("successfully repaired", StringComparison.OrdinalIgnoreCase)) allRepaired = true;
                }
            }

            if (!repair)
            {
                // Sin reparar, lo de «no se puede reparar» o «reparando» también es un archivo dañado.
                foreach (var (name, detail) in unrepaired.Concat(repaired)) damaged.TryAdd(name, detail);
                foreach (var detail in damaged.Values.Take(20)) Log.Warning($"SFC ha encontrado dañado: {detail}");
                return (0, 0, damaged.Count, finished);
            }
            foreach (var detail in unrepaired.Values.Take(20)) Log.Warning($"SFC no ha podido reparar: {detail}");
            foreach (var detail in repaired.Values.Take(20)) Log.Info($"SFC ha reparado: {detail}");
            if (allRepaired && unrepaired.Count > 0)
            {
                Log.Warning($"CBS.log no cuadra: dice que SFC reparó todo lo de su transacción, pero {unrepaired.Count} archivos aparecen " +
                            "como no reparados y no vuelven a salir como reparados.");
            }
            return (repaired.Count, unrepaired.Count, damaged.Count, finished);
        }
        catch (Exception ex)
        {
            Log.Debug($"No se ha podido leer CBS.log: {ex.Message}");
            return (0, 0, 0, false);
        }
    }

    /// <summary>
    /// El nombre del archivo de una línea [SR] de CBS.log, para reconocerlo si sale más de una vez:
    /// «[l:20]"opencl.dll" of Microsoft-Windows-…» o «\??\C:\Windows\SysWOW64\\opencl.dll from store» → «opencl.dll».
    /// </summary>
    private static string CbsFileName(string text)
    {
        foreach (var end in new[] { " of ", " from store", " by copying" })
        {
            var at = text.IndexOf(end, StringComparison.OrdinalIgnoreCase);
            if (at > 0)
            {
                text = text[..at];
                break;
            }
        }
        return text.Split('\\', '"', '\'', ']').LastOrDefault(part => part.Trim().Length > 0)?.Trim() ?? text.Trim();
    }

    [GeneratedRegex(@"(\d{1,3})\s?%")]
    private static partial Regex Percent();

    [GeneratedRegex(@"[.!](\s|$)")]
    private static partial Regex FirstSentenceEnd();

    [DllImport("kernel32.dll")]
    private static extern uint GetOEMCP();
}

/// <summary>Un error de la API de DISM, con su mensaje (en el idioma de Windows) si lo da.</summary>
public sealed class DismException : Exception
{
    public DismException(int hresult, string message) : base(message) => HResult = hresult;
}

/// <summary>La API de DISM (dismapi.dll, en System32 desde Windows 8).</summary>
internal static class Dism
{
    public enum HealthState { Healthy = 0, Repairable = 1, NonRepairable = 2 }

    private const string OnlineImage = "DISM_{53BFAE52-B167-4E2F-A258-0A37B57FF845}";
    private const int LogErrorsWarningsInfo = 2;
    private const int AlreadyInitialized = unchecked((int)0xC0040001);
    private const int Cancelled = unchecked((int)0x800704C7);
    public const int SuccessRestartRequired = 3010;
    public const int SuccessRestartRequiredHresult = unchecked((int)0x80070BC2);

    private static readonly object Lock = new();
    private static bool _initialized;

    /// <summary>Se inicia una vez por proceso y se deja así: Windows recomienda no volver a iniciarla tras cerrarla.</summary>
    public static void Initialize()
    {
        lock (Lock)
        {
            if (_initialized) return;
            var hr = DismInitialize(LogErrorsWarningsInfo, null, null);
            if (hr < 0 && hr != AlreadyInitialized) throw Error(hr);
            _initialized = true;
        }
    }

    public static uint OpenOnline()
    {
        var hr = DismOpenSession(OnlineImage, null, null, out var session);
        if (hr < 0) throw Error(hr);
        return session;
    }

    public static void Close(uint session)
    {
        var hr = DismCloseSession(session);
        if (hr < 0) Log.Debug($"DISM: no se ha podido cerrar la sesión (0x{hr:X8}).");
    }

    public static HealthState CheckHealth(uint session, Action<double> progress, CancellationToken token)
    {
        var state = HealthState.Healthy;
        Run(token, progress, (cancel, callback) => DismCheckImageHealth(session, true, cancel, callback, IntPtr.Zero, out state));
        return state;
    }

    public static int RestoreHealth(uint session, Action<double> progress, CancellationToken token) =>
        Run(token, progress, (cancel, callback) => DismRestoreImageHealth(session, IntPtr.Zero, 0, false, cancel, callback, IntPtr.Zero));

    /// <summary>Llama a la API con un evento de cancelación unido al token y el progreso como fracción de 0 a 1.</summary>
    private static int Run(CancellationToken token, Action<double> progress, Func<IntPtr, ProgressCallback, int> call)
    {
        using var cancel = new ManualResetEvent(false);
        using var registration = token.Register(() => cancel.Set());
        ProgressCallback callback = (current, total, _) =>
        {
            if (total > 0) progress(Math.Clamp((double)current / total, 0, 1));
        };
        var hr = call(cancel.SafeWaitHandle.DangerousGetHandle(), callback);
        GC.KeepAlive(callback);
        if (hr == Cancelled || token.IsCancellationRequested) throw new OperationCanceledException(token);
        if (hr < 0 && hr != SuccessRestartRequiredHresult) throw Error(hr);
        return hr;
    }

    private static DismException Error(int hr)
    {
        string? text = null;
        if (DismGetLastErrorMessage(out var message) >= 0 && message != IntPtr.Zero)
        {
            text = Marshal.PtrToStringUni(Marshal.ReadIntPtr(message))?.Trim();
            DismDelete(message);
        }
        text ??= Marshal.GetExceptionForHR(hr)?.Message ?? $"error 0x{hr:X8}";
        return new DismException(hr, text.TrimEnd('.'));
    }

    /// <summary>El error de DISM explicado; los más corrientes, con qué hacer.</summary>
    public static string Explain(DismException ex) => (uint)ex.HResult switch
    {
        0x800F081F or 0x800F0906 or 0x800F0950 =>
            "DISM no ha podido descargar de Windows Update los archivos para repararla. Comprueba la conexión a internet y vuelve a intentarlo.",
        0x800F082F => "Windows tiene cambios a medio instalar que esperan un reinicio, y hasta entonces DISM no puede reparar. " +
                      "Reinicia el equipo y vuelve a repararlo.",
        0x800F0907 => "Una directiva del equipo (de la empresa o del colegio) impide que DISM descargue de Windows Update lo que necesita: " +
                      "pide ayuda a quien administre el equipo.",
        0x800702E4 => "DISM necesita que Overhaul se ejecute como administrador.",
        0x80070005 => "Windows no ha dejado a DISM acceder a la imagen (acceso denegado).",
        _ => $"DISM no ha podido terminar: {ex.Message} (0x{ex.HResult:X8}).",
    };

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void ProgressCallback(uint current, uint total, IntPtr userData);

    [DllImport("dismapi.dll", CharSet = CharSet.Unicode)]
    private static extern int DismInitialize(int logLevel, string? logFilePath, string? scratchDirectory);

    [DllImport("dismapi.dll", CharSet = CharSet.Unicode)]
    private static extern int DismOpenSession(string imagePath, string? windowsDirectory, string? systemDrive, out uint session);

    [DllImport("dismapi.dll")]
    private static extern int DismCloseSession(uint session);

    [DllImport("dismapi.dll")]
    private static extern int DismCheckImageHealth(uint session, [MarshalAs(UnmanagedType.Bool)] bool scanImage, IntPtr cancelEvent,
        ProgressCallback? progress, IntPtr userData, out HealthState imageHealth);

    [DllImport("dismapi.dll")]
    private static extern int DismRestoreImageHealth(uint session, IntPtr sourcePaths, uint sourcePathCount,
        [MarshalAs(UnmanagedType.Bool)] bool limitAccess, IntPtr cancelEvent, ProgressCallback? progress, IntPtr userData);

    [DllImport("dismapi.dll")]
    private static extern int DismGetLastErrorMessage(out IntPtr errorMessage);

    [DllImport("dismapi.dll")]
    private static extern int DismDelete(IntPtr structure);
}
