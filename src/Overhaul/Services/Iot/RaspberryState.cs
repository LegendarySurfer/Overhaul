using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Overhaul.Services.Backup;

namespace Overhaul.Services.Iot;

/// <summary>
/// Estado de Red e IoT › Raspberry Pi: grabar el sistema en una tarjeta microSD, como Raspberry Pi Imager. Nada se carga
/// al abrir la pestaña: la lista de sistemas y las tarjetas se leen al pulsar «Ver los sistemas».
/// </summary>
public sealed partial class RaspberryState : INotifyPropertyChanged
{
    public static RaspberryState Current { get; } = new();

    /// <summary>Lo más grande que se ofrece sin aviso: una microSD rara vez pasa de esto; un disco externo, sí.</summary>
    private const long LargeCard = 256_000_000_000;

    private bool _loading;
    private bool _loaded;
    private bool _busy;
    private WritePhase _phase;
    private string _error = "";
    private string _result = "";
    private IReadOnlyList<PiImage> _allImages = [];
    private PiModel? _model;
    private string _category = "";
    private PiImage? _image;
    private List<BackupDisk> _disks = [];
    private BackupDisk? _card;
    private bool _customize = true;
    private string _hostname = "raspberrypi";
    private string _user = "pi";
    private string _wifiName = "";
    private string _wifiCountry = "ES";
    private bool _ssh = true;
    private string _timeZone = "Europe/Madrid";
    private string _keyboard = "es";
    private string _confirm = "";

    private RaspberryState()
    {
        LoadSaved();
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public bool IsLoading => _loading;
    public bool IsLoaded => _loaded;
    public bool NeedsLoad => !_loaded && !_loading;
    public bool IsBusy => _busy;
    public bool IsIdle => !_busy && !_loading;
    public string Error => _error;
    public bool HasError => _error.Length > 0;

    /// <summary>El error, para la cabecera, cuando no se ve «4. Grabar» (donde sale si se ve): al leer la lista, por ejemplo.</summary>
    public string HeaderError => HasBoth ? "" : _error;

    public string ResultText => _result;
    public bool HasResult => _result.Length > 0;
    public bool IsAdministrator { get; } = Elevation.IsAdministrator();
    public bool NotAdministrator => !IsAdministrator;

    public IReadOnlyList<PiModel> Models { get; private set; } = [];

    public PiModel? SelectedModel
    {
        get => _model;
        set
        {
            if (_model == value || value is null) return;
            _model = value;
            Notify();
            RebuildCategories();
        }
    }

    public IReadOnlyList<string> Categories { get; private set; } = [];

    public string SelectedCategory
    {
        get => _category;
        set
        {
            if (_category == value || value is null) return;
            _category = value;
            Notify();
            RebuildImages();
        }
    }

    public IReadOnlyList<Choice> Images { get; private set; } = [];
    public bool HasImage => _image is not null;
    public IReadOnlyList<Choice> Cards { get; private set; } = [];
    public bool HasCards => Cards.Count > 0;
    public bool NoCards => _loaded && Cards.Count == 0;

    /// <summary>Si el sistema elegido se puede dejar configurado (usuario, Wi-Fi, SSH) antes del primer arranque.</summary>
    public bool CanCustomize => _image?.CanCustomize ?? false;
    public bool CannotCustomize => _image is not null && !_image.CanCustomize;

    public bool Customize
    {
        get => _customize;
        set
        {
            _customize = value;
            Notify();
            Notify(nameof(ShowSettings), nameof(CanWrite), nameof(SummaryText));
        }
    }

    public bool ShowSettings => _customize && CanCustomize;

    public string Hostname { get => _hostname; set => SetField(ref _hostname, value?.Trim() ?? ""); }
    public string User { get => _user; set => SetField(ref _user, value?.Trim() ?? ""); }

    /// <summary>La contraseña del usuario. No se guarda ni se notifica: la pone la vista desde su PasswordBox.</summary>
    public string Password { get; set; } = "";

    public string WifiName { get => _wifiName; set => SetField(ref _wifiName, value ?? ""); }

    /// <summary>La contraseña del Wi-Fi. Como Password: ni se guarda ni se muestra.</summary>
    public string WifiPassword { get; set; } = "";

    public string WifiCountry { get => _wifiCountry; set => SetField(ref _wifiCountry, value?.Trim().ToUpperInvariant() ?? ""); }
    public bool Ssh { get => _ssh; set => SetField(ref _ssh, value); }
    public string TimeZone { get => _timeZone; set => SetField(ref _timeZone, value?.Trim() ?? ""); }
    public string Keyboard { get => _keyboard; set => SetField(ref _keyboard, value?.Trim() ?? ""); }

    public string ConfirmText
    {
        get => _confirm;
        set
        {
            _confirm = value ?? "";
            Notify();
            Notify(nameof(CanWrite));
        }
    }

    public bool HasBoth => _image is not null && _card is not null;

    public string SummaryText
    {
        get
        {
            if (_image is not { } image || _card is not { } card) return "";
            var text = $"Se grabará {image.Name} ({image.Released}) en el disco {card.Number} ({card.Name}, {ByteSize.Amount(card.Size)}). " +
                       $"Se descargan {ByteSize.Amount(image.DownloadSize)} y se graban {ByteSize.Amount(image.ExtractSize)}; después se lee la tarjeta para comprobarla.";
            if (ShowSettings)
            {
                var wifi = _wifiName.Trim().Length > 0;
                text += " Antes del primer arranque quedarán puestos el usuario" +
                        (wifi && _ssh ? ", el Wi-Fi y el SSH" : wifi ? " y el Wi-Fi" : _ssh ? " y el SSH" : "") + ".";
            }
            return text + $" Todo lo que hay ahora en el disco {card.Number} se borrará.";
        }
    }

    /// <summary>Lo que falta para poder grabar, o vacío si está todo.</summary>
    public string MissingText
    {
        get
        {
            if (_image is null || _card is null) return "";
            if (ShowSettings)
            {
                if (!HostnameRule().IsMatch(_hostname)) return "El nombre del equipo solo puede llevar letras sin acentos, números y guiones (ni al principio ni al final).";
                if (!UserRule().IsMatch(_user)) return "El usuario va en minúsculas, sin espacios ni acentos, y empieza por una letra.";
                if (_user == "root") return "El usuario no puede ser «root»: elige otro nombre.";
                if (Password.Length == 0) return "Escribe una contraseña para el usuario.";
                if (_wifiName.Trim().Length > 0)
                {
                    if (_wifiName.Any(char.IsControl) || System.Text.Encoding.UTF8.GetByteCount(_wifiName.Trim()) > 32)
                        return "El nombre del Wi-Fi tiene como mucho 32 caracteres.";
                    if (!CountryRule().IsMatch(_wifiCountry)) return "El país del Wi-Fi son dos letras (ES para España).";
                    if (WifiPassword.Length > 0 && !PiCustomization.IsValidWifiPassword(WifiPassword))
                        return "La contraseña del Wi-Fi tiene de 8 a 63 caracteres, sin acentos ni eñes.";
                }
            }
            return "";
        }
    }

    public bool CanWrite => !_busy && !_loading && IsAdministrator && HasBoth && MissingText.Length == 0 &&
                            string.Equals(_confirm.Trim(), "BORRAR", StringComparison.Ordinal);

    /// <summary>La vista avisa de que ha cambiado una contraseña, para recalcular lo que falta.</summary>
    public void PasswordsChanged() => Notify(nameof(MissingText), nameof(CanWrite));

    /// <summary>Lee la lista oficial de sistemas y las tarjetas conectadas («Ver los sistemas»).</summary>
    public async Task LoadAsync()
    {
        if (_loading || _busy) return;
        _loading = true;
        _error = "";
        NotifyAll();
        try
        {
            var listTask = RaspberryImages.LoadAsync(CancellationToken.None);
            var disksTask = Task.Run(BackupDisks.Detect);
            var (models, images) = await listTask;
            try
            {
                _disks = await disksTask;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Log.Warning($"Raspberry Pi: no se han podido leer los discos: {ex.Message}");
                _disks = [];
                _error = "No se han podido leer las tarjetas conectadas: pulsa «Buscar otra vez» en «2. Tarjeta».";
            }
            _allImages = images;
            Models = models;
            _model = models.FirstOrDefault(m => m.Name == _model?.Name) ?? models.FirstOrDefault(m => m.Tags.Count > 0) ?? models.FirstOrDefault();
            _loaded = true;
            Log.Info($"Raspberry Pi: {images.Count} sistemas en la lista oficial, {MachineInfo.Plural(Candidates().Count(), "tarjeta o USB conectado", "tarjetas o USB conectados")}.");
            RebuildCategories();
            RebuildCards();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Warning($"Raspberry Pi: no se ha podido leer la lista de sistemas: {ex.Message}");
            _error = NetworkStatus.Current.HasInternet
                ? $"No se ha podido leer la lista oficial de sistemas: {ex.Message.TrimEnd('.')}."
                : "Hace falta internet para ver la lista de sistemas.";
        }
        finally
        {
            _loading = false;
        }
        NotifyAll();
    }

    /// <summary>Vuelve a mirar las tarjetas (al meter una), sin volver a descargar la lista.</summary>
    public async Task RefreshCardsAsync()
    {
        if (_busy) return;
        try
        {
            _disks = await Task.Run(BackupDisks.Detect);
            if (_error.StartsWith("No se han podido leer las tarjetas", StringComparison.Ordinal)) _error = "";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Warning($"Raspberry Pi: no se han podido leer los discos: {ex.Message}");
        }
        RebuildCards();
        NotifyAll();
    }

    private void RebuildCategories()
    {
        var fitting = _allImages.Where(i => _model?.Fits(i) ?? true).ToList();
        Categories = fitting.Select(i => i.Category).Distinct().ToList();
        if (!Categories.Contains(_category)) _category = Categories.FirstOrDefault() ?? "";
        Notify(nameof(Categories), nameof(SelectedCategory));
        RebuildImages();
    }

    private void RebuildImages()
    {
        var images = _allImages.Where(i => i.Category == _category && (_model?.Fits(i) ?? true)).ToList();
        var recommended = _category == RaspberryImages.RaspberryPiOs ? images.FirstOrDefault() : null;
        Images = images.Select(i => new Choice(i.Name,
            MachineInfo.JoinParts(i.Group, i.Released, $"descarga de {ByteSize.Amount(i.DownloadSize)}"),
            i == recommended ? "Recomendado" : "", i.Description, NoteKind.Info, true, i, ImageSelected)).ToList();
        var keep = Images.FirstOrDefault(c => Equals(c.Source, _image));
        if (keep is not null) keep.IsSelected = true;
        else
        {
            _image = null;
            if (recommended is not null) Images[0].IsSelected = true;
        }
        Notify(nameof(Images));
        AfterImageChanged();
    }

    private void ImageSelected(Choice choice)
    {
        _image = (PiImage)choice.Source;
        foreach (var other in Images.Where(i => i != choice)) other.IsSelected = false;
        AfterImageChanged();
    }

    private void AfterImageChanged()
    {
        RebuildCards();
        Notify(nameof(HasImage), nameof(CanCustomize), nameof(CannotCustomize), nameof(ShowSettings));
        NotifyChoice();
    }

    /// <summary>Las tarjetas y USB conectados (nunca el disco de Windows).</summary>
    private IEnumerable<BackupDisk> Candidates() =>
        _disks.Where(d => !d.HasWindows && d.Bus is "USB" or "tarjeta SD" or "tarjeta MMC");

    private void RebuildCards()
    {
        var needed = _image?.ExtractSize ?? 0;
        Cards = Candidates().Select(d =>
        {
            var (note, kind, canSelect) =
                d.HostsOverhaul ? ("Aquí está Overhaul: no se puede borrar.", NoteKind.Danger, false)
                : d.IsReadOnly ? ("Está protegida contra escritura: mira la pestañita del lateral de la tarjeta o del adaptador.", NoteKind.Danger, false)
                : needed > 0 && d.Size < needed ? ($"No cabe: el sistema ocupa {ByteSize.Amount(needed)}.", NoteKind.Danger, false)
                : d.Size > LargeCard ? ($"Es muy grande para una tarjeta: comprueba que no es un disco con tus cosas. {Contents(d)}", NoteKind.Warning, true)
                : d.Partitions.Count > 0 ? ($"Se borrará entera. {Contents(d)}", NoteKind.Warning, true)
                : ("Está vacía.", NoteKind.Info, true);
            return new Choice($"Disco {d.Number} · {d.Name}", MachineInfo.JoinParts(d.Bus, ByteSize.Amount(d.Size)), "", note, kind, canSelect, d, CardSelected);
        }).ToList();
        var keep = _card is null ? null : Cards.FirstOrDefault(c => c.CanSelect && c.Source is BackupDisk d && SameDisk(d, _card));
        _card = null;
        if (keep is not null) keep.IsSelected = true;
        else if (Cards.Count(c => c.CanSelect) == 1 && Cards.First(c => c.CanSelect).Source is BackupDisk { Partitions.Count: 0 })
        {
            // Solo se elige sola si está vacía: una con datos la tiene que elegir el usuario, como en Raspberry Pi Imager.
            Cards.First(c => c.CanSelect).IsSelected = true;
        }
        Notify(nameof(Cards), nameof(HasCards), nameof(NoCards));
        NotifyChoice();
    }

    private static string Contents(BackupDisk disk) =>
        disk.Partitions.Count > 0 ? "Ahora tiene: " + string.Join(", ", disk.Partitions.Select(p => p.Text)) + "." : "";

    private void CardSelected(Choice choice)
    {
        _card = (BackupDisk)choice.Source;
        foreach (var other in Cards.Where(c => c != choice)) other.IsSelected = false;
        ConfirmText = "";
        NotifyChoice();
    }

    /// <summary>El mismo disco y sin cambios: misma serie, misma tabla de particiones y mismas particiones.</summary>
    private static bool SameDisk(BackupDisk a, BackupDisk b) => a.Number == b.Number && a.Identity == b.Identity;

    private enum WritePhase { Download, Write, Customize }

    /// <summary>Descarga el sistema, lo graba en la tarjeta, lo comprueba y, si se ha pedido, lo deja configurado.</summary>
    public async Task WriteAsync()
    {
        if (!CanWrite) return;
        var image = _image!;
        var card = _card!;
        var settings = ShowSettings
            ? new PiSettings(_hostname, _user, Password, _wifiName.Trim(), _wifiName.Trim().Length > 0 ? WifiPassword : "",
                _wifiCountry, _ssh, _timeZone, _keyboard)
            : null;
        Save();

        _busy = true;
        _phase = WritePhase.Download;
        _error = "";
        _result = "";
        ConfirmText = "";
        NotifyAll();
        try
        {
            var outcome = await TaskManager.Current.RunOnlineAsync($"Grabar {image.Name} en la tarjeta", async context =>
            {
                try
                {
                    await RunWriteAsync(image, card, settings, context);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _error = ex.Message;
                    throw;
                }
            });
            if (outcome == TaskOutcome.Rejected && _error.Length == 0)
            {
                _error = NetworkStatus.Current.HasInternet ? "Hay otra tarea en marcha: espera a que termine." : "Hace falta internet para descargar el sistema.";
            }
            else if (outcome == TaskOutcome.Cancelled)
            {
                _error = _phase switch
                {
                    WritePhase.Download => "Cancelado. La tarjeta no se ha tocado; lo descargado se aprovecha la próxima vez.",
                    WritePhase.Write => "Cancelado. La tarjeta se ha quedado a medias: vuelve a grabarla antes de usarla.",
                    _ => "Cancelado. El sistema está grabado y comprobado, pero sin configurar: se configurará en su primer arranque, con pantalla y teclado.",
                };
            }
        }
        finally
        {
            _busy = false;
            await RefreshCardsAsync();
        }
    }

    private async Task RunWriteAsync(PiImage image, BackupDisk card, PiSettings? settings, TaskContext context)
    {
        var file = await DownloadAsync(image, context);

        // La tarjeta puede haber cambiado desde que se eligió (otra igual en el mismo lector, o alguien la ha tocado): se
        // comprueba otra vez su serie y sus particiones, y si algo no cuadra no se toca.
        context.Report("Comprobando la tarjeta…");
        var now = (await Task.Run(BackupDisks.Detect)).FirstOrDefault(d => d.Number == card.Number);
        if (now is null || !SameDisk(now, card))
        {
            throw new InvalidOperationException("La tarjeta ha cambiado desde que la elegiste (otra tarjeta, o la han sacado o tocado): no se ha borrado nada. Pulsa «Buscar otra vez» en «2. Tarjeta» y vuelve a elegirla.");
        }
        if (now.HostsOverhaul || now.HasWindows || now.Bus is not ("USB" or "tarjeta SD" or "tarjeta MMC")) throw new InvalidOperationException("Ese disco no se puede borrar.");
        if (now.IsReadOnly) throw new InvalidOperationException("La tarjeta está protegida contra escritura: mira la pestañita del lateral de la tarjeta o del adaptador.");

        Log.Info($"Grabando {image.Name} en el disco {card.Number} ({card.Name}, {ByteSize.Amount(card.Size)})…");
        _phase = WritePhase.Write;
        try
        {
            await Task.Run(() => SdCardWriter.Write(now.Number, now.Size, file, image.ExtractSha256,
                (text, percent) => context.Report(text, percent), context.Token), context.Token);
        }
        catch (InvalidDataException)
        {
            // La descarga está dañada (no da la huella al descomprimirla): se borra para que la próxima vez se baje de nuevo.
            try { File.Delete(file); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            throw;
        }

        var configured = false;
        _phase = WritePhase.Customize;
        if (settings is not null)
        {
            context.Report("Dejando puesto el usuario y el Wi-Fi…");
            var boot = await FindBootFolderAsync(card.Number, context.Token);
            PiCustomization.Apply(boot, image.InitFormat, settings, image.Released);
            SdCardWriter.FlushVolume(boot);
            configured = true;
        }

        Log.Success($"{image.Name} grabado y comprobado en el disco {card.Number}.");
        var access = configured && settings!.Ssh
            ? $" Para entrar desde este PC: ssh {settings.User}@{settings.Hostname}.local (o búscala en el escáner de red)."
            : "";
        _result = $"Listo: {image.Name} grabado y comprobado. Ya puedes quitar la tarjeta y ponerla en la Raspberry Pi." +
                  (configured ? " El primer arranque tarda unos minutos y se reinicia una vez mientras se configura." + access : "");
    }

    /// <summary>
    /// Descarga la imagen a datos\descargas\raspberry (o a la carpeta temporal si no cabe), continuando si se cortó, y la
    /// comprueba con su huella. Se queda solo la última: así se puede grabar otra tarjeta sin volver a descargarla.
    /// </summary>
    private static async Task<string> DownloadAsync(PiImage image, TaskContext context)
    {
        var local = Path.Combine(AppPaths.Tools, "raspberry");
        var temp = Path.Combine(Path.GetTempPath(), "Overhaul", "raspberry");

        // Primero se borran los sistemas de antes (en las dos carpetas), para que no quiten el sitio al nuevo.
        DeleteOthers(local, image.FileName);
        DeleteOthers(temp, image.FileName);

        // Junto a Overhaul si cabe; si no, en la carpeta temporal. Si ya estaba (entera o a medias) en la temporal, se sigue ahí.
        (string Folder, string Drive)[] places = File.Exists(Path.Combine(temp, image.FileName)) && !File.Exists(Path.Combine(local, image.FileName))
            ? [(temp, Path.GetTempPath()), (local, AppPaths.Data)]
            : [(local, AppPaths.Data), (temp, Path.GetTempPath())];
        var folder = places.FirstOrDefault(p => HasRoom(p.Drive, image.DownloadSize, p.Folder, image.FileName)).Folder
                     ?? throw new IOException($"No hay sitio para descargar el sistema ({ByteSize.Amount(image.DownloadSize)}), ni junto a Overhaul ni en este equipo.");
        DeleteOthers(folder == local ? temp : local, "");
        Directory.CreateDirectory(folder);

        var file = Path.Combine(folder, image.FileName);
        Log.Info($"Descargando {image.FileName} ({ByteSize.Amount(image.DownloadSize)})…");
        var hash = await Web.DownloadResumableAsync(image.Url, file,
            (done, total) => context.Report($"Descargando {image.Name}… {ByteSize.Amount(done)} de {ByteSize.Amount(total ?? image.DownloadSize)}",
                (total ?? image.DownloadSize) > 0 ? done * 100.0 / (total ?? image.DownloadSize) : null),
            (done, total) => context.Report($"Comprobando lo ya descargado… {ByteSize.Amount(done)}", total > 0 ? done * 100.0 / total : null),
            context.Token);
        if (image.DownloadSha256 is { } expected && hash != expected)
        {
            try { File.Delete(file); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            throw new InvalidDataException("La descarga no coincide con su huella oficial: se ha descartado. Vuelve a intentarlo.");
        }
        Log.Info(image.DownloadSha256 is not null ? "Descarga comprobada con su huella oficial." : "Descarga terminada (esta imagen no publica huella de la descarga; se comprueba lo descomprimido).");
        return file;
    }

    /// <summary>Borra lo que haya en la carpeta menos el archivo que se va a usar (vacío: todo).</summary>
    private static void DeleteOthers(string folder, string keep)
    {
        if (!Directory.Exists(folder)) return;
        foreach (var old in Directory.EnumerateFiles(folder).Where(f => keep.Length == 0 || !Path.GetFileName(f).Equals(keep, StringComparison.OrdinalIgnoreCase)))
        {
            try { File.Delete(old); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Log.Debug($"No se ha podido borrar {old}: {ex.Message}"); }
        }
    }

    private static bool HasRoom(string path, long size, string folder, string fileName)
    {
        try
        {
            var existing = File.Exists(Path.Combine(folder, fileName)) ? new FileInfo(Path.Combine(folder, fileName)).Length : 0;
            var free = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(path))!).AvailableFreeSpace;
            return free > size - existing + 200_000_000;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// La partición de arranque (FAT) recién grabada, con su letra. Windows la monta sola al releer la tarjeta; si a los
    /// pocos segundos no tiene letra, se le pone una.
    /// </summary>
    private static async Task<string> FindBootFolderAsync(int diskNumber, CancellationToken token)
    {
        for (var attempt = 0; attempt < 40; attempt++)
        {
            if (BootLetter(diskNumber) is { } letter && File.Exists($@"{letter}:\cmdline.txt")) return $@"{letter}:\";
            if (attempt == 12)
            {
                var info = new ProcessStartInfo("powershell.exe")
                {
                    ArgumentList = { "-NoProfile", "-NonInteractive", "-Command", $"Add-PartitionAccessPath -DiskNumber {diskNumber} -PartitionNumber 1 -AssignDriveLetter" },
                };
                try { await ProcessRunner.RunAsync(info, token, TimeSpan.FromSeconds(30)); }
                catch (Exception ex) when (ex is not OperationCanceledException) { Log.Debug($"No se ha podido poner letra a la partición de arranque: {ex.Message}"); }
            }
            await Task.Delay(500, token);
        }
        throw new IOException("Está grabada y comprobada, pero Windows no deja ver su partición de arranque y no se ha podido configurar: se configurará en su primer arranque, con pantalla y teclado. Para dejarla configurada, sácala, vuelve a meterla y grábala otra vez.");
    }

    private static char? BootLetter(int diskNumber)
    {
        var partition = Wmi.Query($"SELECT DriveLetter FROM MSFT_Partition WHERE DiskNumber = {diskNumber} AND PartitionNumber = 1",
            @"root\Microsoft\Windows\Storage").FirstOrDefault();
        return partition?.Value("DriveLetter") is char c && char.IsLetter(c) ? c : null;
    }

    private sealed record Saved(bool Customize, string Hostname, string User, string WifiName, string WifiCountry, bool Ssh, string TimeZone, string Keyboard);

    /// <summary>Lo que se recuerda para la próxima tarjeta (en datos\ajustes.json). Las contraseñas no se guardan nunca.</summary>
    private void Save()
    {
        try
        {
            Settings.Write(Settings.Raspberry, new Saved(_customize, _hostname, _user, _wifiName, _wifiCountry, _ssh, _timeZone, _keyboard));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Debug($"No se ha podido guardar la configuración de la Raspberry Pi: {ex.Message}");
        }
    }

    private void LoadSaved()
    {
        try
        {
            if (Settings.Read<Saved>(Settings.Raspberry) is not { } saved) return;
            _customize = saved.Customize;
            _hostname = saved.Hostname ?? _hostname;
            _user = saved.User ?? _user;
            _wifiName = saved.WifiName ?? "";
            _wifiCountry = saved.WifiCountry ?? _wifiCountry;
            _ssh = saved.Ssh;
            _timeZone = saved.TimeZone ?? _timeZone;
            _keyboard = saved.Keyboard ?? _keyboard;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            Log.Debug($"No se ha podido leer la configuración guardada de la Raspberry Pi: {ex.Message}");
        }
    }

    private void NotifyChoice() => Notify(nameof(HasBoth), nameof(HeaderError), nameof(SummaryText), nameof(MissingText), nameof(CanWrite));

    private void SetField<T>(ref T field, T value, [CallerMemberName] string name = "")
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        Notify(name);
        Notify(nameof(SummaryText), nameof(MissingText), nameof(CanWrite));
    }

    private void NotifyAll() => Notify("");

    private void Notify([CallerMemberName] string name = "") => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    private void Notify(params string[] names)
    {
        foreach (var name in names) PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    [GeneratedRegex(@"^[A-Za-z0-9]([A-Za-z0-9-]{0,61}[A-Za-z0-9])?$")]
    private static partial Regex HostnameRule();

    [GeneratedRegex(@"^[a-z][a-z0-9_-]{0,31}$")]
    private static partial Regex UserRule();

    [GeneratedRegex(@"^[A-Z]{2}$")]
    private static partial Regex CountryRule();
}
