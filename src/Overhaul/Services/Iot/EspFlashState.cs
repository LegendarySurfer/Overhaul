using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using Overhaul.Services.Serial;

namespace Overhaul.Services.Iot;

/// <summary>
/// Estado de Red e IoT › Grabar placas › ESP32: el puerto, el chip de la placa, el firmware elegido y el resultado.
/// Nada se ejecuta al abrir la pestaña: esptool se usa al pulsar «Ver la placa» o «Grabar».
/// </summary>
public sealed class EspFlashState : INotifyPropertyChanged
{
    public static EspFlashState Current { get; } = new();

    private string _port = "";
    private EspChip? _chip;
    private string _chipPort = "";
    private EspFirmwareKind _kind = EspFirmwareKind.Tasmota;
    private string _customFile = "";
    private string _customOffset = "0x0";
    private bool _eraseAll = true;
    private bool _busy;
    private string _result = "";
    private string _error = "";

    private EspFlashState()
    {
        Firmwares = Enum.GetValues<EspFirmwareKind>().Select(kind => new Choice(Title(kind), Detail(kind), "", "", NoteKind.Info, true, kind,
            FirmwareSelected)).ToList();
        Firmwares[0].IsSelected = true;
        BoardsState.Current.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName != nameof(BoardsState.Ports)) return;
            if (_port.Length == 0 || BoardsState.Current.Ports.All(p => p.Name != _port)) SelectedPort = SuggestedPort();
            Notify(nameof(Ports));
        };
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public static IReadOnlyList<string> Offsets { get; } = ["0x0", "0x1000", "0x2000", "0x10000"];

    public IReadOnlyList<SerialPortInfo> Ports => BoardsState.Current.Ports;

    public string SelectedPort
    {
        get => _port;
        set
        {
            value ??= "";
            if (_port == value) return;
            _port = value;
            Notify();
            Notify(nameof(CanRun), nameof(CanDetect), nameof(HasChip), nameof(ChipText));
        }
    }

    public IReadOnlyList<Choice> Firmwares { get; }

    public bool IsCustom => _kind == EspFirmwareKind.Custom;

    public string CustomFile
    {
        get => _customFile;
        set
        {
            _customFile = value ?? "";
            Notify();
            Notify(nameof(CustomFileText), nameof(CanRun));
        }
    }

    public string CustomFileText => _customFile.Length > 0 ? Path.GetFileName(_customFile) : "Ningún archivo elegido";

    public string CustomOffset
    {
        get => _customOffset;
        set
        {
            _customOffset = value ?? "0x0";
            // Solo la aplicación: borrar toda la memoria dejaría la placa sin arranque. Se desmarca (y se avisa si se vuelve a marcar).
            if (TryParseOffset(_customOffset, out var offset) && offset >= 0x10000 && _eraseAll)
            {
                _eraseAll = false;
                Notify(nameof(EraseAll));
            }
            Notify();
            Notify(nameof(CanRun), nameof(MissingText), nameof(HasMissing), nameof(EraseWarning), nameof(HasEraseWarning));
        }
    }

    public bool EraseAll
    {
        get => _eraseAll;
        set
        {
            _eraseAll = value;
            Notify();
            Notify(nameof(EraseWarning), nameof(HasEraseWarning));
        }
    }

    /// <summary>
    /// Con un .bin propio en la dirección de la aplicación (0x10000 o más), borrar toda la memoria quita también el arranque
    /// y la tabla de particiones, y la placa no arranca: se avisa.
    /// </summary>
    public string EraseWarning => IsCustom && _eraseAll && TryParseOffset(_customOffset, out var offset) && offset >= 0x10000
        ? "Con esta dirección solo grabas la aplicación: si borras toda la memoria, la placa se queda sin su arranque y no funciona. Desmarca «Borrar antes» o usa la imagen completa (factory o merged) en 0x0."
        : "";
    public bool HasEraseWarning => EraseWarning.Length > 0;

    /// <summary>Lo que falta para poder grabar el archivo propio, o vacío.</summary>
    public string MissingText => IsCustom && !TryParseOffset(_customOffset, out _)
        ? "La dirección va en hexadecimal y es múltiplo de 0x1000 (por ejemplo 0x0, 0x1000 o 0x10000)."
        : "";
    public bool HasMissing => MissingText.Length > 0;

    public bool IsBusy => _busy;
    public bool IsIdle => !_busy;
    public bool CanDetect => !_busy && _port.Length > 0;
    public bool CanRun => !_busy && _port.Length > 0 && (!IsCustom || _customFile.Length > 0 && MissingText.Length == 0) && SelectedSupported;

    /// <summary>Lo que se sabe de la placa del puerto elegido (si se ha preguntado a esa).</summary>
    public bool HasChip => _chip is not null && _chipPort == _port;
    public string ChipText => HasChip ? $"{_chip!.Family} · {_chip.Text}" : "";

    public string EspToolText => EspTool.FindLocal() is { } local
        ? $"esptool {local.Version}, la herramienta oficial de Espressif, ya está descargado."
        : "La primera vez se descarga esptool, la herramienta oficial de Espressif (unos 15 MB), en la carpeta datos.";

    public string ResultText => _result;
    public bool HasResult => _result.Length > 0;
    public string Error => _error;
    public bool HasError => _error.Length > 0;

    private bool SelectedSupported => !HasChip || EspFirmwares.Supports(_kind, _chip!.Family);

    /// <summary>El puerto de la primera placa lista con puerto serie (lo normal: solo hay una enchufada).</summary>
    private static string SuggestedPort() =>
        BoardsState.Current.Boards.FirstOrDefault(b => b.HasPort && b.State == BoardState.Ready)?.Port
        ?? BoardsState.Current.Ports.FirstOrDefault()?.Name ?? "";

    /// <summary>Al ver la pestaña: si no hay puerto elegido, el de la placa enchufada.</summary>
    public void OnShown()
    {
        if (_port.Length == 0) SelectedPort = SuggestedPort();
        Notify(nameof(Ports), nameof(EspToolText));
    }

    /// <summary>Pregunta a la placa qué chip es (no cambia nada en ella) y marca qué firmwares tiene.</summary>
    public async Task DetectAsync()
    {
        if (_busy || _port.Length == 0) return;
        var port = _port;
        await RunAsync("Ver la placa ESP32", needsInternet: EspTool.FindLocal() is null, async context =>
        {
            var exe = await EspTool.EnsureAsync(context);
            FreePort(port);
            context.Report($"Preguntando a la placa de {port}…");
            var chip = await EspTool.DetectAsync(exe, port, context.Token);
            SetChip(chip, port);
            Log.Info($"Placa en {port}: {chip.Family} · {chip.Text}.");
        });
    }

    /// <summary>Graba el firmware elegido: descarga esptool y el firmware si hace falta, mira el chip y graba.</summary>
    public async Task FlashAsync()
    {
        if (!CanRun) return;
        var port = _port;
        var kind = _kind;
        var customFile = _customFile;
        TryParseOffset(_customOffset, out var offset);
        var eraseAll = _eraseAll;
        var online = kind != EspFirmwareKind.Custom || EspTool.FindLocal() is null;
        var work = Path.Combine(Path.GetTempPath(), "Overhaul", "firmware");

        await RunAsync($"Grabar {EspFirmwares.Name(kind)} en la placa", online, async context =>
        {
            var exe = await EspTool.EnsureAsync(context);
            FreePort(port);
            context.Report($"Preguntando a la placa de {port}…");
            var chip = await EspTool.DetectAsync(exe, port, context.Token);
            SetChip(chip, port);

            EspFirmwareBuild build;
            List<FlashPart> parts;
            if (kind == EspFirmwareKind.Custom)
            {
                if (!File.Exists(customFile)) throw new FileNotFoundException($"Ya no está el archivo {customFile}.");
                build = new EspFirmwareBuild(Path.GetFileName(customFile), "", [], "Si es una imagen completa y no arranca, prueba a grabarla en otra dirección (0x1000 en el ESP32 clásico y el S2).");
                parts = [new FlashPart(customFile, offset)];
            }
            else
            {
                if (!EspFirmwares.Supports(kind, chip.Family)) throw new InvalidOperationException($"No hay {EspFirmwares.Name(kind)} para {chip.Family}.");
                context.Report($"Buscando la última versión de {EspFirmwares.Name(kind)}…");
                build = await EspFirmwares.ResolveAsync(kind, chip.Family, context.Token);
                parts = await DownloadAsync(build, work, context);
            }

            Log.Info($"Grabando {build.Text} en la placa {chip.Family} de {port}{(eraseAll ? ", borrando antes toda la memoria" : "")}…");
            await EspTool.FlashAsync(exe, port, parts, eraseAll, (text, percent) => context.Report(text, percent), context.Token);
            Log.Success($"{build.Text} grabado en la placa {chip.Family} de {port}.");
            SetResult($"Grabado {build.Text}. {build.NextSteps}");
        });

        TryDeleteFolder(work);
    }

    private static async Task<List<FlashPart>> DownloadAsync(EspFirmwareBuild build, string folder, TaskContext context)
    {
        Directory.CreateDirectory(folder);
        var parts = new List<FlashPart>();
        foreach (var part in build.Parts)
        {
            var file = Path.Combine(folder, Path.GetFileName(new Uri(part.Url).LocalPath));
            var hash = await Web.DownloadAsync(part.Url, file, (done, total) =>
                context.Report($"Descargando {build.Text}… {ByteSize.Amount(done)}", total is > 0 ? done * 100.0 / total.Value : null), context.Token);
            if (part.Sha256 is { } expected && hash != expected)
            {
                throw new InvalidDataException($"La descarga de {build.Text} no coincide con su huella SHA-256: se ha descartado.");
            }
            parts.Add(new FlashPart(file, part.Offset));
        }
        return parts;
    }

    /// <summary>Si el monitor serie tiene ese puerto (o espera a que vuelva), lo suelta: esptool lo necesita para él solo.</summary>
    private static void FreePort(string port) =>
        System.Windows.Application.Current.Dispatcher.Invoke(() => SerialMonitor.Current.Release(port));

    private async Task RunAsync(string name, bool needsInternet, Func<TaskContext, Task> work)
    {
        _busy = true;
        _error = "";
        _result = "";
        NotifyAll();
        try
        {
            var task = needsInternet ? TaskManager.Current.RunOnlineAsync(name, Wrap, cancellable: true)
                                     : TaskManager.Current.RunAsync(name, Wrap, cancellable: true);
            var outcome = await task;
            if (outcome == TaskOutcome.Rejected && _error.Length == 0)
            {
                _error = needsInternet && !NetworkStatus.Current.HasInternet
                    ? "Hace falta internet para descargar esptool y el firmware."
                    : "Hay otra tarea en marcha: espera a que termine.";
            }
            else if (outcome == TaskOutcome.Cancelled)
            {
                _error = name.StartsWith("Grabar", StringComparison.Ordinal)
                    ? "Cancelado. Si ya había empezado a grabar, la placa se ha quedado a medias: vuelve a grabarla."
                    : "Cancelado.";
            }
        }
        finally
        {
            _busy = false;
            NotifyAll();
        }

        async Task Wrap(TaskContext context)
        {
            try
            {
                await work(context);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _error = ex.Message;
                throw;
            }
        }
    }

    private void SetChip(EspChip chip, string port)
    {
        _chip = chip;
        _chipPort = port;
        System.Windows.Application.Current.Dispatcher.Invoke(() =>
        {
            UpdateFirmwareNotes();
            NotifyAll();
        });
    }

    private void SetResult(string text)
    {
        _result = text;
        System.Windows.Application.Current.Dispatcher.Invoke(NotifyAll);
    }

    /// <summary>Con el chip ya conocido, cada firmware dice si lo hay para él.</summary>
    private void UpdateFirmwareNotes()
    {
        foreach (var choice in Firmwares)
        {
            var kind = (EspFirmwareKind)choice.Source;
            choice.SetNote(_chip is { } chip && !EspFirmwares.Supports(kind, chip.Family) ? $"No hay versión para {chip.Family}." : "",
                NoteKind.Danger);
        }
    }

    private void FirmwareSelected(Choice choice)
    {
        _kind = (EspFirmwareKind)choice.Source;
        foreach (var other in Firmwares.Where(f => f != choice)) other.IsSelected = false;
        Notify(nameof(IsCustom), nameof(CanRun), nameof(MissingText), nameof(HasMissing), nameof(EraseWarning), nameof(HasEraseWarning));
    }

    private static string Title(EspFirmwareKind kind) => kind switch
    {
        EspFirmwareKind.Tasmota => "Tasmota",
        EspFirmwareKind.EspHome => "ESPHome",
        EspFirmwareKind.MicroPython => "MicroPython",
        _ => "Un archivo .bin tuyo",
    };

    private static string Detail(EspFirmwareKind kind) => kind switch
    {
        EspFirmwareKind.Tasmota => "Para enchufes, relés y sensores, con su propia web para configurarlo. En español en el ESP32 y el ESP8266.",
        EspFirmwareKind.EspHome => "Para Home Assistant: graba su firmware inicial y después lo configuras desde Home Assistant.",
        EspFirmwareKind.MicroPython => "Para programar la placa en Python, desde el monitor serie.",
        _ => "Un firmware que ya tengas (el que genera Arduino IDE o PlatformIO, por ejemplo).",
    };

    /// <summary>Una dirección de la memoria: en hexadecimal (con o sin 0x), múltiplo de 0x1000 y como mucho 128 MB.</summary>
    internal static bool TryParseOffset(string text, out long offset)
    {
        var value = text.Trim();
        if (value.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) value = value[2..];
        return long.TryParse(value, System.Globalization.NumberStyles.AllowHexSpecifier, System.Globalization.CultureInfo.InvariantCulture, out offset)
               && offset is >= 0 and < 0x8000000 && offset % 0x1000 == 0;
    }

    private static void TryDeleteFolder(string folder)
    {
        try { if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Log.Debug($"No se ha podido borrar {folder}: {ex.Message}"); }
    }

    private void NotifyAll() => Notify("");

    private void Notify([CallerMemberName] string name = "") => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    private void Notify(params string[] names)
    {
        foreach (var name in names) PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
