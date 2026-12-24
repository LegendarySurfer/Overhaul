using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using Overhaul.Services.Serial;

namespace Overhaul.Services.Iot;

/// <summary>Una Raspberry Pi Pico en modo de carga: la unidad que aparece al enchufarla con BOOTSEL pulsado.</summary>
/// <param name="Chip">«RP2040» (Pico y Pico W) o «RP2350» (Pico 2 y Pico 2 W).</param>
public sealed record PicoDrive(string Root, string Chip)
{
    public string Text => $"Pico en modo de carga en {Root.TrimEnd('\\')} (chip {Chip})";
}

/// <summary>Un modelo de Pico y su placa en la web de MicroPython.</summary>
public sealed record PicoModel(string Name, string Chip, string Board);

/// <summary>
/// Estado de Red e IoT › Grabar placas › Raspberry Pi Pico. Una Pico enchufada con el botón BOOTSEL pulsado aparece como
/// una unidad (RPI-RP2 o RP2350): para grabarla basta copiar en ella un archivo .uf2, y se reinicia sola. Se busca al ver
/// la pestaña y cada vez que se enchufa algo.
/// </summary>
public sealed class PicoFlashState : INotifyPropertyChanged
{
    // Antes que Current: el constructor ya la usa.
    private static readonly IReadOnlyList<PicoModel> AllModels =
    [
        new("Raspberry Pi Pico", "RP2040", "RPI_PICO"),
        new("Raspberry Pi Pico W (con Wi-Fi)", "RP2040", "RPI_PICO_W"),
        new("Raspberry Pi Pico 2", "RP2350", "RPI_PICO2"),
        new("Raspberry Pi Pico 2 W (con Wi-Fi)", "RP2350", "RPI_PICO2_W"),
    ];

    public static PicoFlashState Current { get; } = new();

    private PicoDrive? _drive;
    private PicoModel? _model;
    private bool _useCustom;
    private string _customFile = "";
    private bool _busy;
    private string _result = "";
    private string _error = "";

    private PicoFlashState()
    {
        _model = AllModels[0];
        BoardsState.Current.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(BoardsState.Boards)) Refresh();
        };
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public bool HasDrive => _drive is not null;
    public bool NoDrive => _drive is null;
    public string DriveText => _drive?.Text ?? "";

    /// <summary>Los modelos con el chip de la Pico enchufada (sin Pico, todos).</summary>
    public IReadOnlyList<PicoModel> Models { get; private set; } = AllModels;

    public PicoModel? SelectedModel
    {
        get => _model;
        set
        {
            // Al cambiar la lista, el ComboBox puede mandar null un momento: se ignora para no quedarse sin modelo.
            if (value is null || value == _model) return;
            _model = value;
            Notify();
            Notify(nameof(CanFlash));
        }
    }

    public bool UseMicroPython
    {
        get => !_useCustom;
        set
        {
            _useCustom = !value;
            Notify();
            Notify(nameof(UseCustom), nameof(CanFlash));
        }
    }

    public bool UseCustom
    {
        get => _useCustom;
        set => UseMicroPython = !value;
    }

    public string CustomFile
    {
        get => _customFile;
        set
        {
            _customFile = value ?? "";
            Notify();
            Notify(nameof(CustomFileText), nameof(CanFlash));
        }
    }

    public string CustomFileText => _customFile.Length > 0 ? Path.GetFileName(_customFile) : "Ningún archivo elegido";

    public bool IsBusy => _busy;
    public bool IsIdle => !_busy;
    public bool CanFlash => !_busy && _drive is not null && (_useCustom ? _customFile.Length > 0 : _model is not null);

    public string ResultText => _result;
    public bool HasResult => _result.Length > 0;
    public string Error => _error;
    public bool HasError => _error.Length > 0;

    /// <summary>Busca una Pico en modo de carga entre las unidades extraíbles (solo lee su INFO_UF2.TXT).</summary>
    public void Refresh()
    {
        var drive = Find();
        if (drive != _drive) SetDrive(drive);
    }

    /// <summary>La Pico enchufada (o ninguna): los modelos pasan a ser los de su chip.</summary>
    internal void SetDrive(PicoDrive? drive)
    {
        _drive = drive;
        Models = drive is not null ? AllModels.Where(m => m.Chip == drive.Chip).ToList() : AllModels;
        if (_model is null || !Models.Contains(_model)) _model = Models.FirstOrDefault();
        Notify(nameof(Models), nameof(SelectedModel));
        if (drive is not null) Log.Info($"Raspberry Pi Pico en modo de carga en {drive.Root} ({drive.Chip}).");
        NotifyAll();
    }

    private static PicoDrive? Find()
    {
        foreach (var drive in DriveInfo.GetDrives())
        {
            try
            {
                if (drive.DriveType != DriveType.Removable || !drive.IsReady) continue;
                var label = drive.VolumeLabel;
                if (!label.Equals("RPI-RP2", StringComparison.OrdinalIgnoreCase) && !label.Equals("RP2350", StringComparison.OrdinalIgnoreCase)) continue;
                var info = Path.Combine(drive.RootDirectory.FullName, "INFO_UF2.TXT");
                var text = File.Exists(info) ? File.ReadAllText(info) : "";
                var chip = text.Contains("RP2350", StringComparison.OrdinalIgnoreCase) || label.Equals("RP2350", StringComparison.OrdinalIgnoreCase)
                    ? "RP2350" : "RP2040";
                return new PicoDrive(drive.RootDirectory.FullName, chip);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Una unidad que se está quitando: se pasa a la siguiente.
            }
        }
        return null;
    }

    /// <summary>Descarga MicroPython (o usa el .uf2 elegido) y lo copia en la Pico, que se reinicia sola al terminar.</summary>
    public async Task FlashAsync()
    {
        if (!CanFlash) return;
        var drive = _drive!;
        var model = _model;
        var custom = _useCustom ? _customFile : null;
        var work = Path.Combine(Path.GetTempPath(), "Overhaul", "pico");

        _busy = true;
        _error = "";
        _result = "";
        NotifyAll();
        try
        {
            var name = custom is null ? $"Grabar MicroPython en la {model!.Name}" : "Grabar la Raspberry Pi Pico";
            Func<TaskContext, Task> run = async context =>
            {
                try
                {
                    string file, text;
                    if (custom is null)
                    {
                        context.Report("Buscando la última versión de MicroPython…");
                        var (url, version) = await EspFirmwares.MicroPythonFileAsync(model!.Board, ".uf2", context.Token);
                        Directory.CreateDirectory(work);
                        file = Path.Combine(work, Path.GetFileName(new Uri(url).LocalPath));
                        await Web.DownloadAsync(url, file, (done, total) =>
                            context.Report($"Descargando MicroPython {version}… {ByteSize.Amount(done)}", total is > 0 ? done * 100.0 / total.Value : null),
                            context.Token);
                        text = $"MicroPython {version}";
                    }
                    else
                    {
                        if (!File.Exists(custom)) throw new FileNotFoundException($"Ya no está el archivo {custom}.");
                        file = custom;
                        text = Path.GetFileName(custom);
                    }

                    context.Report($"Copiando {text} en la Pico…");
                    await CopyAsync(file, drive, context.Token);
                    Log.Success($"{text} grabado en la Raspberry Pi Pico ({drive.Root}).");
                    _result = custom is null
                        ? $"Grabado {text}. La Pico se ha reiniciado: en la pestaña «Placas USB», pulsa «Abrir el monitor serie» en su fila y después Intro para ver >>>."
                        : $"Grabado {text}. La Pico se ha reiniciado con tu programa.";
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _error = ex.Message;
                    throw;
                }
            };
            var outcome = custom is null ? await TaskManager.Current.RunOnlineAsync(name, run) : await TaskManager.Current.RunAsync(name, run);
            if (outcome == TaskOutcome.Rejected && _error.Length == 0)
            {
                _error = custom is null && !NetworkStatus.Current.HasInternet ? "Hace falta internet para descargar MicroPython." : "Hay otra tarea en marcha: espera a que termine.";
            }
            else if (outcome == TaskOutcome.Cancelled)
            {
                _error = "Cancelado. Si ya había empezado a copiar, vuelve a grabarla (la Pico sigue en modo de carga).";
            }
        }
        finally
        {
            _busy = false;
            try { if (Directory.Exists(work)) Directory.Delete(work, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Log.Debug($"No se ha podido borrar {work}: {ex.Message}"); }
            Refresh();
            NotifyAll();
        }
    }

    /// <summary>
    /// Copia el .uf2 en la Pico. Al recibir el último trozo se reinicia y la unidad desaparece, a veces antes de que Windows
    /// dé la copia por terminada: si falla pero la unidad ya no está, ha ido bien.
    /// </summary>
    private static async Task CopyAsync(string file, PicoDrive drive, CancellationToken token)
    {
        var target = Path.Combine(drive.Root, Path.GetFileName(file));
        try
        {
            await using var input = File.OpenRead(file);
            await using var output = new FileStream(target, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, FileOptions.WriteThrough);
            await input.CopyToAsync(output, token);
        }
        catch (IOException) when (!Directory.Exists(drive.Root))
        {
            return;
        }
        // La Pico tarda un momento en reiniciarse: se espera a que desaparezca la unidad para dar el resultado. Si sigue ahí,
        // no ha aceptado el archivo (un .uf2 de otro chip, o algo que no es un .uf2) y lo ha ignorado.
        for (var i = 0; i < 40 && Directory.Exists(drive.Root) && Find() is not null; i++) await Task.Delay(250, token);
        if (Directory.Exists(drive.Root) && Find() is not null)
        {
            throw new InvalidOperationException($"La Pico no ha aceptado el archivo y sigue esperando: ¿es un .uf2 para otro chip? Esta Pico lleva un {drive.Chip}.");
        }
    }

    private void NotifyAll() => Notify("");

    private void Notify([CallerMemberName] string name = "") => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    private void Notify(params string[] names)
    {
        foreach (var name in names) PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
