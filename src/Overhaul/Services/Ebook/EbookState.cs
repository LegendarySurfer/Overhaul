using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Windows;
using Overhaul.Services.Usb;

namespace Overhaul.Services.Ebook;

/// <summary>
/// Estado de la sección Ebook: el lector conectado (Kindle, Kobo…), su biblioteca y los libros que se van a añadir.
/// </summary>
public sealed class EbookState : INotifyPropertyChanged
{
    public static EbookState Current { get; } = new();

    private List<ReaderBook> _books = [];
    private List<ReaderBook> _allBooks = []; // También los diccionarios, que no se enseñan en la biblioteca.
    private CancellationTokenSource? _details;
    private int _scan;
    private bool _opened;
    private bool _refreshPending, _reloadPending;

    private EbookState()
    {
        Pending.CollectionChanged += (_, _) => Notify(nameof(HasPending), nameof(SendText), nameof(CanSend), nameof(HasFinished), nameof(HasToSend));
        TaskManager.Current.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is not (nameof(TaskManager.IsBusy) or nameof(TaskManager.HasSolo))) return;
            Notify(nameof(CanSend), nameof(CanInstallFirmware), nameof(CanDeleteSpace));
            // Lo que no se buscó mientras había una tarea (un lector conectado o quitado entretanto) se busca ahora.
            if (!TaskManager.Current.HasSolo && _refreshPending) _ = RefreshReadersAsync(_reloadPending);
        };
        NetworkStatus.Current.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName != nameof(NetworkStatus.State)) return;
            Notify(nameof(CanInstallFirmware));
            if (FirmwareState == FirmwareState.Offline && NetworkStatus.Current.HasInternet) _ = CheckFirmwareAsync();
        };
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    // ---- Lectores ----

    public IReadOnlyList<EbookReader> Readers { get; private set; } = [];

    public EbookReader? Reader
    {
        get;
        set
        {
            if (field == value) return;
            field = value;
            ResetSpace();
            ResetFirmware();
            Notify(nameof(Reader), nameof(HasReader), nameof(ReaderTitle), nameof(ReaderDetails), nameof(HasReaderDetails), nameof(ReaderChips),
                nameof(CanEject), nameof(LibraryTitle), nameof(DropHint), nameof(SendText), nameof(CanRepairCovers), nameof(ShowConnectHelp),
                nameof(SpaceTitle));
            // Los formatos se rehacen para el nuevo lector; los ya añadidos se quedan como están (con dónde quedaron).
            foreach (var pending in Pending.Where(p => !p.IsDone && !p.IsBusy)) BookImport.UpdateChoices(pending, value?.Target);
            _ = LoadLibraryAsync();
            _ = CheckFirmwareAsync();
        }
    }

    public bool HasReader => Reader is not null;
    public bool HasSeveralReaders => Readers.Count > 1;
    public bool IsScanning { get; private set; }

    /// <summary>Buscando lectores, o esperando a que acabe la tarea en curso para buscarlos.</summary>
    public bool IsSearching => IsScanning || _refreshPending;

    public string SearchingText => IsScanning || !_refreshPending ? "Buscando lectores…" : "Se buscarán los lectores al acabar la tarea en curso…";

    /// <summary>Ya se han buscado los lectores alguna vez (al abrir la sección no se busca: se pulsa «Buscar lectores»).</summary>
    public bool HasSearched { get; private set; }

    public bool NeedsSearch => !HasSearched && !IsSearching;

    /// <summary>Sin buscar todavía: arriba sale «Buscar lectores» (en acento); después, «Buscar otra vez».</summary>
    public bool NotSearchedYet => !HasSearched;

    public bool ShowConnectHelp => HasSearched && !IsSearching && Reader is null;

    public string ReaderTitle => Reader switch
    {
        null => "",
        { Kind: ReaderKind.Kindle } => "Kindle",
        var r => r.Name,
    };

    /// <summary>Debajo del nombre: el modelo, si es un Kindle (el espacio va en su barra).</summary>
    public string ReaderDetails => Reader is { Kind: ReaderKind.Kindle } && KindleModel is not null ? KindleModel.Name : "";

    public bool HasReaderDetails => ReaderDetails.Length > 0;

    public IReadOnlyList<string> ReaderChips
    {
        get
        {
            if (Reader is not { } reader) return [];
            var chips = new List<string>
            {
                reader is DriveReader drive ? $"USB · unidad {drive.Root.TrimEnd('\\')}" : "USB · MTP (dispositivo multimedia)",
            };
            if (reader.Software.Length > 0) chips.Add($"Software {reader.Software}");
            if (reader.Kind == ReaderKind.Kindle) chips.Add(reader.IsMtp ? "Kindle de 2024 en adelante" : "Kindle hasta 2023");
            return chips;
        }
    }

    public bool CanEject => Reader is DriveReader { Disk: { HostsOverhaul: false } };

    /// <summary>Al abrir la sección. No busca los lectores: eso se hace al pulsar «Buscar lectores» o al enchufar uno.</summary>
    public void Open()
    {
        if (_opened) return;
        _opened = true;
#if DEBUG
        // Para probar la lista de libros por añadir sin arrastrar nada: rutas separadas por «|».
        if (Environment.GetEnvironmentVariable("OVERHAUL_EBOOK_ARCHIVOS") is { Length: > 0 } files) AddFiles(files.Split('|'));
#endif
    }

    /// <summary>
    /// Vuelve a buscar los lectores. Si sigue el mismo, no recarga su biblioteca (salvo que se pida). Con una tarea en marcha
    /// (que puede estar escribiendo en el lector) no se busca: se busca en cuanto acabe.
    /// </summary>
    public async Task RefreshReadersAsync(bool reloadLibrary = false)
    {
        // Las comprobaciones de Inicio no tocan los lectores: solo se espera a las que van solas (las de siempre, que pueden
        // estar escribiendo en el lector, y el chequeo del equipo, que está midiendo).
        if (TaskManager.Current.HasSolo)
        {
            _refreshPending = true;
            _reloadPending |= reloadLibrary;
            NotifySearching();
            return;
        }
        reloadLibrary |= _reloadPending;
        _refreshPending = _reloadPending = false;
        HasSearched = true;
        var scan = ++_scan;
        IsScanning = true;
        NotifySearching();
        try
        {
            var readers = await Task.Run(EbookReaders.Detect);
            if (scan != _scan) return;
#if DEBUG
            // Para probar la sección sin lector aunque haya uno conectado.
            if (Environment.GetEnvironmentVariable("OVERHAUL_EBOOK_SIN_LECTOR") == "1") readers = [];
#endif
            var previous = Reader;
            LogChanges(readers);
            var same = previous is null ? null : readers.FirstOrDefault(r => r.Key == previous.Key && r.Kind == previous.Kind);
            // El mismo lector se queda con el objeto de antes: así la lista de lectores lo sigue teniendo elegido.
            if (same is not null && !reloadLibrary) readers[readers.IndexOf(same)] = previous!;
            Readers = readers;
            Notify(nameof(Readers), nameof(HasSeveralReaders));
            if (same is not null && !reloadLibrary)
            {
                // El mismo lector: se actualiza el espacio libre sin recargar la biblioteca (fuera del hilo de la ventana: por MTP es lento).
                await Task.Run(previous!.RefreshSpace);
                NotifySpace();
                return;
            }
            if (same is not null) Reader = null;
            Reader = same ?? readers.FirstOrDefault();
        }
        catch (Exception ex)
        {
            Log.Error("No se han podido buscar los lectores de libros", ex);
        }
        finally
        {
            if (scan == _scan)
            {
                IsScanning = false;
                NotifySearching();
            }
        }
    }

    private void NotifySearching() => Notify(nameof(IsScanning), nameof(IsSearching), nameof(SearchingText), nameof(ShowConnectHelp),
        nameof(HasSearched), nameof(NeedsSearch), nameof(NotSearchedYet));

    private void LogChanges(List<EbookReader> readers)
    {
        foreach (var reader in readers.Where(r => !Readers.Any(o => o.Key == r.Key)))
        {
            Log.Info($"Lector conectado: {reader.Name}{(reader.Software.Length > 0 ? $" (software {reader.Software})" : "")}, " +
                     $"{(reader is DriveReader d ? $"unidad {d.Root.TrimEnd('\\')}" : "por MTP")}.");
        }
        foreach (var reader in Readers.Where(r => !readers.Any(n => n.Key == r.Key))) Log.Info($"Lector desconectado: {reader.Name}.");
    }

    public async Task EjectAsync()
    {
        if (Reader is not DriveReader { Disk: { } disk } || TaskManager.Current.IsBusy || disk.HostsOverhaul) return;
        await TaskManager.Current.RunAsync($"Expulsar el {ReaderTitle}", context => UsbEject.EjectAsync(disk, context), cancellable: false);
        await RefreshReadersAsync();
    }

    // ---- Biblioteca ----

    /// <summary>Los libros que se ven (los que coinciden con la búsqueda, en su orden). Se cambia lo justo: buscar no rehace las tarjetas.</summary>
    public ObservableCollection<ReaderBook> Books { get; } = [];
    public bool IsLoadingLibrary { get; private set; }
    public string LibraryStatus { get; private set; } = "";
    public string LibraryTitle => Reader is null ? "" : $"Libros en el {ReaderTitle}";

    /// <summary>Por qué no se ha podido leer la biblioteca (vacío si se ha leído bien).</summary>
    public string LibraryError { get; private set; } = "";

    public bool HasLibraryError => LibraryError.Length > 0;
    public bool ShowNoBooks => !IsLoadingLibrary && Reader is not null && _books.Count == 0 && !HasLibraryError;
    public bool ShowNoMatches => !IsLoadingLibrary && _books.Count > 0 && Books.Count == 0;

    public string Search
    {
        get;
        set
        {
            field = value;
            Notify(nameof(Search));
            ApplyFilter();
        }
    } = "";

    public static IReadOnlyList<string> SortOptions { get; } = ["Título", "Autor", "Añadidos recientemente", "Tamaño"];

    public int SortIndex
    {
        get;
        set
        {
            field = value;
            Notify(nameof(SortIndex));
            ApplyFilter();
        }
    }

    public int BrokenCovers => _books.Count(b => b.CoverBroken);
    public bool CanRepairCovers => Reader?.CanWriteThumbnails == true && BrokenCovers > 0 && !IsLoadingLibrary;

    public string BrokenCoversText => BrokenCovers == 1
        ? "Un libro sale sin portada en el Kindle"
        : $"{BrokenCovers} libros salen sin portada en el Kindle";

    public async Task LoadLibraryAsync()
    {
        _details?.Cancel();
        var reader = Reader;
        _books = [];
        _allBooks = [];
        LibraryError = "";
        if (reader is null)
        {
            // Sin lector: la carga que hubiera en marcha ya no es de nadie.
            _details = null;
            IsLoadingLibrary = false;
            LibraryStatus = "";
            ApplyFilter();
            return;
        }
        var cancellation = _details = new CancellationTokenSource();
        IsLoadingLibrary = true;
        LibraryStatus = "Leyendo la biblioteca…";
        NotifyLibrary();
        List<ReaderBook>? books = null;
        try
        {
            books = await Task.Run(() => ReaderLibrary.List(reader), cancellation.Token);
            if (cancellation.IsCancellationRequested) return;
            _books = books;
            ApplyFilter();
            LibraryStatus = $"Leyendo los datos de {MachineInfo.Plural(books.Count, "libro", "libros")}…";
            Notify(nameof(LibraryStatus));
            await Task.Run(() => ReaderLibrary.LoadDetails(reader, books, cancellation.Token, done =>
                Application.Current?.Dispatcher.BeginInvoke(() =>
                {
                    if (cancellation.IsCancellationRequested) return;
                    LibraryStatus = $"Leyendo los datos de los libros… {done} de {books.Count}";
                    Notify(nameof(LibraryStatus));
                })), cancellation.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            // Se llama sin esperar (al cambiar de lector), así que cualquier error se queda aquí y se enseña.
            if (ex is IOException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException)
            {
                Log.Warning($"No se ha podido leer la biblioteca del {ReaderTitle}: {ex.Message}");
            }
            else Log.Error($"No se ha podido leer la biblioteca del {ReaderTitle}", ex);
            if (cancellation == _details)
            {
                LibraryError = $"No se ha podido leer la biblioteca del {ReaderTitle} ({ex.Message.TrimEnd('.')}). Pulsa «Buscar otra vez» para volver a intentarlo.";
            }
        }
        finally
        {
            if (cancellation == _details)
            {
                // Los diccionarios del Kindle no se enseñan: son del sistema. (Si ha fallado a medias, con lo que se haya leído.)
                if (books is not null)
                {
                    _allBooks = books;
                    _books = books.Where(b => !b.IsDictionary).ToList();
                }
                IsLoadingLibrary = false;
                LibraryStatus = "";
                ApplyFilter();
                NotifySpace();
            }
        }
    }

    private void ApplyFilter()
    {
        IEnumerable<ReaderBook> books = _books;
        var query = Search.Trim();
        if (query.Length > 0) books = books.Where(b => b.Matches(query));
        var culture = StringComparer.Create(MachineInfo.Spanish, ignoreCase: true);
        books = SortIndex switch
        {
            // Los que no tienen autor, al final.
            1 => books.OrderBy(b => b.Author.Trim().Length == 0).ThenBy(b => b.Author, culture).ThenBy(b => b.Title, culture),
            2 => books.OrderByDescending(b => b.File.Modified),
            3 => books.OrderByDescending(b => b.File.Size),
            _ => books.OrderBy(b => TitleKey(b.Title), culture),
        };
        Sync(Books, books.ToList());
        NotifyLibrary();
    }

    // Deja la lista como «wanted» quitando, moviendo y añadiendo solo lo que cambia (las tarjetas que siguen no se rehacen).
    private static void Sync<T>(ObservableCollection<T> list, List<T> wanted) where T : class
    {
        var keep = wanted.ToHashSet(ReferenceEqualityComparer.Instance);
        for (var i = list.Count - 1; i >= 0; i--)
        {
            if (!keep.Contains(list[i])) list.RemoveAt(i);
        }
        for (var i = 0; i < wanted.Count; i++)
        {
            if (i < list.Count && ReferenceEquals(list[i], wanted[i])) continue;
            var at = list.IndexOf(wanted[i]);
            if (at >= 0) list.Move(at, i);
            else list.Insert(i, wanted[i]);
        }
    }

    // «El nombre del viento» se ordena por «nombre del viento», como en las librerías.
    private static string TitleKey(string title)
    {
        foreach (var article in new[] { "El ", "La ", "Los ", "Las ", "The ", "A ", "An " })
        {
            if (title.StartsWith(article, StringComparison.OrdinalIgnoreCase) && title.Length > article.Length) return title[article.Length..];
        }
        return title;
    }

    private void NotifyLibrary() => Notify(nameof(IsLoadingLibrary), nameof(LibraryStatus), nameof(ShowNoBooks), nameof(ShowNoMatches),
        nameof(BrokenCovers), nameof(BrokenCoversText), nameof(CanRepairCovers), nameof(BookCountText), nameof(LibraryError), nameof(HasLibraryError));

    public string BookCountText => _books.Count switch
    {
        0 => "",
        1 => "1 libro",
        var n when Books.Count != n => $"{Books.Count} de {n} libros",
        var n => $"{n} libros",
    };

    public async Task DeleteAsync(ReaderBook book)
    {
        if (Reader is not { } reader) return;
        var outcome = await TaskManager.Current.RunAsync($"Borrar «{book.Title}» del {ReaderTitle}", _ =>
        {
            ReaderLibrary.Delete(reader, book);
            return Task.CompletedTask;
        }, cancellable: false);
        if (outcome != TaskOutcome.Completed) return;
        Log.Success($"«{book.Title}» borrado del {ReaderTitle}.");
        _books.Remove(book);
        _allBooks.Remove(book);
        await Task.Run(reader.RefreshSpace);
        ApplyFilter();
        await SpaceChangedAsync();
    }

    public async Task RepairCoversAsync()
    {
        if (Reader is not { CanWriteThumbnails: true } reader) return;
        var books = _books.ToList();
        var repaired = 0;
        List<string> failed = [];
        var outcome = await TaskManager.Current.RunAsync("Reparar las portadas del Kindle", context =>
        {
            (repaired, failed) = ReaderLibrary.RepairCovers(reader, books, context);
            return Task.CompletedTask;
        });
        if (outcome == TaskOutcome.Completed)
        {
            var done = repaired == 1 ? "Portada reparada en 1 libro" : $"Portadas reparadas en {repaired} libros";
            if (failed.Count == 0) Log.Success(done + ".");
            else Log.Warning($"{done}; {(failed.Count == 1 ? "1 no se ha podido reparar" : $"{failed.Count} no se han podido reparar")}: " +
                             string.Join(", ", failed.Select(t => $"«{t}»")) + ".");
        }
        NotifyLibrary();
    }

    // ---- Añadir libros ----

    public ObservableCollection<PendingBook> Pending { get; } = [];
    public bool HasPending => Pending.Count > 0;
    public bool HasFinished => Pending.Any(p => p.IsFinished);

    /// <summary>Si queda alguno por añadir (listo o todavía leyéndose): si no, el botón de añadir no hace falta.</summary>
    public bool HasToSend => Pending.Any(p => !p.IsFinished);

    public string DropHint => Reader is null
        ? "Sin lector conectado, los libros se convierten y se guardan en una carpeta del equipo."
        : $"Se convierten al formato que mejor lee tu {ReaderTitle} y se copian con su portada.";

    public string SendText
    {
        get
        {
            var count = Pending.Count(p => p.IsReady);
            // Mientras se leen, sin número (no «Añadir 0 libros»).
            var books = count switch { 0 => "", 1 => " 1 libro", _ => $" {count} libros" };
            return Reader is null ? $"Convertir{books} y guardar…" : $"Añadir{books} al {ReaderTitle}";
        }
    }

    public bool CanSend => !TaskManager.Current.IsBusy && Pending.Any(p => p.IsReady);

    /// <summary>Añade archivos a la lista (los que no se pueden usar, se avisan en el registro) y los analiza.</summary>
    public void AddFiles(IEnumerable<string> paths)
    {
        foreach (var path in paths)
        {
            if (Directory.Exists(path))
            {
                AddFiles(Directory.EnumerateFiles(path).Where(BookSources.IsSupported));
                continue;
            }
            if (!File.Exists(path)) continue;
            if (!BookSources.IsSupported(path))
            {
                Log.Warning($"{Path.GetFileName(path)}: no es un formato de libro que se pueda añadir.");
                continue;
            }
            if (Pending.Any(p => string.Equals(p.SourcePath, path, StringComparison.OrdinalIgnoreCase) && !p.IsDone)) continue;
            var pending = new PendingBook { SourcePath = path, Size = new FileInfo(path).Length };
            pending.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(PendingBook.State)) Notify(nameof(SendText), nameof(CanSend), nameof(HasFinished), nameof(HasToSend));
            };
            Pending.Add(pending);
            _ = AnalyzeAsync(pending);
        }
    }

    private async Task AnalyzeAsync(PendingBook pending)
    {
        var target = Reader?.Target;
        try
        {
            await Task.Run(() => BookImport.Analyze(pending, target));
        }
        catch (Exception ex)
        {
            pending.Status = $"No se puede leer: {ex.Message}";
            pending.Unreadable = true;
            pending.State = PendingState.Failed;
            Log.Warning($"{pending.FileName}: {ex.Message}");
        }
        // Si mientras tanto ha cambiado el lector, las opciones se rehacen para el nuevo.
        if (Reader?.Target != target) BookImport.UpdateChoices(pending, Reader?.Target);
    }

    public void RemovePending(PendingBook pending)
    {
        if (!pending.IsBusy) Pending.Remove(pending);
    }

    public void ClearFinished()
    {
        foreach (var pending in Pending.Where(p => p.IsFinished).ToList()) Pending.Remove(pending);
    }

    /// <summary>Convierte y copia al lector los libros listos.</summary>
    public async Task SendAsync()
    {
        if (Reader is not { } reader) return;
        var books = Pending.Where(p => p.IsReady).ToList();
        if (books.Count == 0) return;
        var copied = 0;
        var disconnected = false;
        var name = ReaderTitle;
        var title = books.Count == 1 ? $"Añadir «{books[0].Title}» al {name}" : $"Añadir {books.Count} libros al {name}";
        await TaskManager.Current.RunAsync(title, async context =>
        {
            for (var i = 0; i < books.Count; i++)
            {
                context.Token.ThrowIfCancellationRequested();
                var pending = books[i];
                await OnUi(() =>
                {
                    pending.State = PendingState.Working;
                    pending.Status = "Convirtiendo y copiando…";
                });
                try
                {
                    var destination = BookImport.SendToReader(pending, reader, context, i, books.Count);
                    copied++;
                    await OnUi(() =>
                    {
                        pending.State = PendingState.Done;
                        pending.Status = destination.Replace('/', '\\');
                    });
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException &&
                                           !reader.IsConnected())
                {
                    // Desenchufado a medias: no se sigue convirtiendo para nada. Este y los que faltan se quedan listos.
                    Log.Warning($"Se ha desconectado el {name} mientras se añadían libros: se para ({ex.Message}).");
                    disconnected = true;
                    await OnUi(() =>
                    {
                        pending.State = PendingState.Ready;
                        pending.Status = $"Sin añadir: se ha desconectado el {name}.";
                    });
                    break;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Log.Error($"No se ha podido añadir «{pending.Title}»", ex);
                    await OnUi(() =>
                    {
                        pending.State = PendingState.Failed;
                        pending.Status = ex is BookFormatException or IOException ? ex.Message : $"No se ha podido añadir: {ex.Message}";
                    });
                }
            }
        });
        // Los que se quedaron a medias (cancelado) vuelven a estar listos.
        foreach (var pending in books.Where(p => p.State == PendingState.Working))
        {
            pending.State = PendingState.Ready;
            pending.Status = "Listo para añadir.";
        }
        if (disconnected)
        {
            // Ya no está: se vuelve a mirar qué hay conectado (sin esperar al aviso de Windows).
            await RefreshReadersAsync();
        }
        else if (copied > 0 && Reader == reader)
        {
            await Task.Run(reader.RefreshSpace);
            await LoadLibraryAsync();
            await SpaceChangedAsync();
        }
    }

    /// <summary>Sin lector: convierte los libros listos y los guarda en una carpeta.</summary>
    public async Task SaveToFolderAsync(string folder)
    {
        var books = Pending.Where(p => p.IsReady).ToList();
        if (books.Count == 0) return;
        await TaskManager.Current.RunAsync(books.Count == 1 ? $"Convertir «{books[0].Title}»" : $"Convertir {books.Count} libros", async context =>
        {
            for (var i = 0; i < books.Count; i++)
            {
                context.Token.ThrowIfCancellationRequested();
                var pending = books[i];
                await OnUi(() => pending.State = PendingState.Working);
                try
                {
                    var path = BookImport.SaveToFolder(pending, folder, context, i, books.Count);
                    await OnUi(() =>
                    {
                        pending.State = PendingState.Done;
                        pending.Status = path;
                    });
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Log.Error($"No se ha podido convertir «{pending.Title}»", ex);
                    await OnUi(() =>
                    {
                        pending.State = PendingState.Failed;
                        pending.Status = ex is BookFormatException or IOException ? ex.Message : $"No se ha podido convertir: {ex.Message}";
                    });
                }
            }
        });
        foreach (var pending in books.Where(p => p.State == PendingState.Working)) pending.State = PendingState.Ready;
    }

    // ---- Espacio: la barra y lo que más ocupa ----

    private SpaceReport? _spaceReport;
    private CancellationTokenSource? _spaceAnalysis;
    private const int VisibleSpaceItems = 40;

    /// <summary>
    /// Las partes de la barra de espacio (sin las que no ocupan nada): libros, diccionarios y audiolibros, sistema, otros y
    /// libre tras mirar qué ocupa; antes, solo libros, «Sistema y otros» y libre.
    /// </summary>
    public IReadOnlyList<SpaceSegment> SpaceSegments =>
        [.. AllSpaceSegments().Where(s => s.Size > 0 || s.Kind == SpaceSegmentKind.Free)];

    private IReadOnlyList<SpaceSegment> AllSpaceSegments()
    {
        if (Reader is not { Capacity: > 0 } reader) return [];
        var used = Math.Max(0, reader.Capacity - reader.Free);
        if (_spaceReport is { } report)
        {
            var other = Math.Max(0, used - report.Books - report.Extras - report.System);
            return
            [
                new(SpaceSegmentKind.Books, "Libros", report.Books),
                new(SpaceSegmentKind.Extras, "Diccionarios y audiolibros", report.Extras),
                new(SpaceSegmentKind.System, $"Sistema del {ReaderTitle}", report.System),
                new(SpaceSegmentKind.Other, "Otros", other),
                new(SpaceSegmentKind.Free, "Libre", reader.Free),
            ];
        }
        var books = Math.Min(used, _books.Sum(b => b.File.Size));
        return
        [
            new(SpaceSegmentKind.Books, "Libros", books),
            new(SpaceSegmentKind.Other, "Sistema y otros", used - books),
            new(SpaceSegmentKind.Free, "Libre", reader.Free),
        ];
    }

    public bool HasSpaceBar => Reader is { Capacity: > 0 };

    public string SpaceText => Reader is { Capacity: > 0 } reader
        ? $"Quedan {ByteSize.FileSize(reader.Free)} libres de {ByteSize.FileSize(reader.Capacity)}"
        : "";

    /// <summary>Poco sitio: menos del 10 % o de 300 MB.</summary>
    public bool IsSpaceLow => Reader is { Capacity: > 0 } reader && (reader.Free < reader.Capacity / 10 || reader.Free < 300_000_000);

    public string SpaceTitle => $"Qué ocupa más en el {ReaderTitle}";
    public bool IsSpaceOpen { get; private set; }
    public bool IsAnalyzingSpace { get; private set; }
    public string SpaceStatus { get; private set; } = "";
    public ObservableCollection<SpaceItem> SpaceItems { get; } = [];
    public string SpaceRestText { get; private set; } = "";
    public string SpaceSystemText { get; private set; } = "";
    public bool HasSpaceItems => SpaceItems.Count > 0;
    public bool ShowNothingToClean => !IsAnalyzingSpace && _spaceReport is not null && SpaceItems.Count == 0;

    /// <summary>Por qué no se ha podido mirar qué ocupa (vacío si se ha podido).</summary>
    public string SpaceError { get; private set; } = "";

    public bool HasSpaceError => SpaceError.Length > 0;

    private List<SpaceItem> SelectedSpaceItems => SpaceItems.Where(i => i.IsSelected).ToList();

    public string DeleteSpaceText
    {
        get
        {
            var selected = SelectedSpaceItems;
            return selected.Count == 0 ? "Borrar lo marcado"
                : $"Borrar {(selected.Count == 1 ? "1 elemento" : $"{selected.Count} elementos")} ({ByteSize.FileSize(selected.Sum(i => i.Size))})";
        }
    }

    public bool CanDeleteSpace => !TaskManager.Current.IsBusy && !IsAnalyzingSpace && SpaceItems.Any(i => i.IsSelected);

    private void NotifySpace() => Notify(nameof(SpaceSegments), nameof(HasSpaceBar), nameof(SpaceText), nameof(IsSpaceLow));

    private void ResetSpace()
    {
        _spaceAnalysis?.Cancel();
        _spaceReport = null;
        IsSpaceOpen = false;
        IsAnalyzingSpace = false;
        SpaceItems.Clear();
        SpaceRestText = SpaceSystemText = SpaceStatus = SpaceError = "";
        NotifySpaceList();
        NotifySpace();
    }

    private void NotifySpaceList() => Notify(nameof(IsSpaceOpen), nameof(IsAnalyzingSpace), nameof(SpaceStatus), nameof(SpaceRestText),
        nameof(SpaceSystemText), nameof(HasSpaceItems), nameof(ShowNothingToClean), nameof(DeleteSpaceText), nameof(CanDeleteSpace),
        nameof(SpaceError), nameof(HasSpaceError));

    public void CloseSpace()
    {
        _spaceAnalysis?.Cancel();
        IsSpaceOpen = false;
        IsAnalyzingSpace = false;
        SpaceError = "";
        NotifySpaceList();
    }

    /// <summary>
    /// Lo que ocupa el lector ha cambiado (se ha borrado o añadido algo): si se está viendo «Qué ocupa más», se vuelve a
    /// mirar; si está cerrado, no se abre, y la barra vuelve a la cuenta sencilla (la detallada ya no vale).
    /// </summary>
    private async Task SpaceChangedAsync()
    {
        if (IsSpaceOpen)
        {
            await AnalyzeSpaceAsync();
            return;
        }
        _spaceReport = null;
        NotifySpace();
    }

    /// <summary>Mira todo lo que hay en el lector y enseña lo que más ocupa (solo lee).</summary>
    public async Task AnalyzeSpaceAsync()
    {
        if (Reader is not { } reader) return;
        _spaceAnalysis?.Cancel();
        var cancellation = _spaceAnalysis = new CancellationTokenSource();
        IsSpaceOpen = true;
        IsAnalyzingSpace = true;
        SpaceStatus = $"Mirando todo lo que hay en el {ReaderTitle}…";
        SpaceError = "";
        NotifySpaceList();
        var library = _allBooks.ToList();
        var installed = reader.Software;
        try
        {
            var report = await Task.Run(() => ReaderSpace.Analyze(reader, library, installed, count =>
                Application.Current?.Dispatcher.BeginInvoke(() =>
                {
                    if (cancellation.IsCancellationRequested) return;
                    SpaceStatus = $"Mirando todo lo que hay en el {ReaderTitle}… {count} archivos";
                    Notify(nameof(SpaceStatus));
                }), cancellation.Token), cancellation.Token);
            if (cancellation.IsCancellationRequested || Reader != reader) return;
            await Task.Run(reader.RefreshSpace);
            if (cancellation.IsCancellationRequested || Reader != reader) return;
            _spaceReport = report;
            foreach (var item in SpaceItems) item.PropertyChanged -= SpaceItem_Changed;
            SpaceItems.Clear();
            foreach (var item in report.Items.Take(VisibleSpaceItems))
            {
                item.PropertyChanged += SpaceItem_Changed;
                SpaceItems.Add(item);
            }
            var rest = report.Items.Skip(VisibleSpaceItems).ToList();
            SpaceRestText = rest.Count == 0 ? ""
                : $"Y {rest.Count} más pequeños, que juntos ocupan {ByteSize.FileSize(rest.Sum(i => i.Size))}.";
            SpaceSystemText = report.System > 0
                ? $"El sistema del {ReaderTitle} ocupa {ByteSize.FileSize(report.System)} y no se puede borrar."
                : "";
            Log.Info($"Espacio del {ReaderTitle}: {report.Files} archivos; libros {ByteSize.FileSize(report.Books)}, " +
                     $"diccionarios y audiolibros {ByteSize.FileSize(report.Extras)}, sistema {ByteSize.FileSize(report.System)}.");
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            if (ex is IOException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException)
            {
                Log.Warning($"No se ha podido mirar qué ocupa el {ReaderTitle}: {ex.Message}");
            }
            else Log.Error($"No se ha podido mirar qué ocupa el {ReaderTitle}", ex);
            if (cancellation == _spaceAnalysis)
            {
                // Lo de antes ya no vale: se quita y se dice por qué no hay nada.
                _spaceReport = null;
                foreach (var item in SpaceItems) item.PropertyChanged -= SpaceItem_Changed;
                SpaceItems.Clear();
                SpaceRestText = SpaceSystemText = "";
                SpaceError = $"No se ha podido mirar qué hay en el {ReaderTitle} ({ex.Message.TrimEnd('.')}). Comprueba que sigue conectado y vuelve a intentarlo.";
            }
        }
        finally
        {
            if (cancellation == _spaceAnalysis)
            {
                IsAnalyzingSpace = false;
                NotifySpaceList();
                NotifySpace();
            }
        }
    }

    private void SpaceItem_Changed(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SpaceItem.IsSelected)) Notify(nameof(DeleteSpaceText), nameof(CanDeleteSpace));
    }

    /// <summary>El resumen de lo marcado, para confirmar antes de borrar.</summary>
    public (int Count, long Size, bool HasBooks, IReadOnlyList<string> Warnings) SpaceSelection
    {
        get
        {
            var selected = SelectedSpaceItems;
            return (selected.Count, selected.Sum(i => i.Size), selected.Any(i => i.Kind == SpaceKind.Book),
                selected.Where(i => i.Warning is not null).Select(i => i.Warning!).Distinct().ToList());
        }
    }

    public async Task DeleteSpaceAsync()
    {
        if (Reader is not { } reader) return;
        var selected = SelectedSpaceItems;
        if (selected.Count == 0) return;
        var deleted = new List<SpaceItem>();
        await TaskManager.Current.RunAsync($"Liberar espacio en el {ReaderTitle}", async context =>
        {
            for (var i = 0; i < selected.Count; i++)
            {
                context.Token.ThrowIfCancellationRequested();
                var item = selected[i];
                context.Report($"Borrando «{item.Title}»…", 100.0 * i / selected.Count);
                await Task.Run(() => ReaderSpace.Delete(reader, item));
                deleted.Add(item);
            }
        });
        if (deleted.Count == 0) return;
        Log.Success($"{(deleted.Count == 1 ? "Borrado 1 elemento" : $"Borrados {deleted.Count} elementos")} del {ReaderTitle}: {ByteSize.FileSize(deleted.Sum(i => i.Size))} libres más.");
        await Task.Run(reader.RefreshSpace);
        NotifySpace();
        if (deleted.Any(i => i.Book is not null || i.Kind == SpaceKind.Book)) await LoadLibraryAsync();
        if (deleted.Any(i => i.Kind == SpaceKind.Update)) _ = CheckFirmwareAsync();
        await SpaceChangedAsync();
    }

    // ---- Actualizar el Kindle ----

    private readonly Dictionary<string, KindleUpdate> _latest = [];
    private KindleUpdate? _update;
    private int _firmwareCheck;

    /// <summary>El modelo del Kindle conectado (por su número de serie, o el que se eligió a mano).</summary>
    public KindleModel? KindleModel { get; private set; }

    public static IReadOnlyList<KindleModel> KindleModelOptions => KindleModels.All;

    /// <summary>El modelo elegido a mano en la lista (se recuerda para ese Kindle).</summary>
    public KindleModel? PickedModel
    {
        get => KindleModel;
        set
        {
            if (value is null || Reader is not { Kind: ReaderKind.Kindle } reader) return;
            KindleModels.Remember(reader.SerialNumber, value);
            Log.Info($"Modelo del Kindle elegido a mano: {value.Name}.");
            KindleModel = value;
            ShowModelPicker = false;
            Notify(nameof(KindleModel), nameof(PickedModel), nameof(ShowModelPicker), nameof(ReaderDetails), nameof(HasReaderDetails));
            _ = CheckFirmwareAsync();
        }
    }

    public bool ShowModelPicker { get; private set; }
    public FirmwareState FirmwareState { get; private set; }
    public bool ShowFirmware => FirmwareState != FirmwareState.Hidden;
    public bool IsCheckingFirmware => FirmwareState == FirmwareState.Checking;
    public bool CanChangeModel => KindleModel is not null && !ShowModelPicker && FirmwareState != FirmwareState.Checking;
    public bool ShowInstallFirmware => FirmwareState == FirmwareState.Available;
    public bool CanInstallFirmware => FirmwareState == FirmwareState.Available && !TaskManager.Current.IsBusy && NetworkStatus.Current.HasInternet;
    public bool IsFirmwareCopied => FirmwareState == FirmwareState.Copied;
    public string FirmwareTitle { get; private set; } = "";
    public string FirmwareDetail { get; private set; } = "";
    public string InstallFirmwareText => _update is { Size: > 0 } update
        ? $"Descargar y copiar al Kindle ({ByteSize.FileSize(update.Size)})"
        : "Descargar y copiar al Kindle";

    /// <summary>Lo que se descarga, para confirmarlo antes.</summary>
    public KindleUpdate? AvailableUpdate => _update;

    /// <summary>Los pasos para instalar la actualización ya copiada, desde el propio Kindle.</summary>
    public string FirmwareSteps => Reader is DriveReader
        ? "1. Expulsa el Kindle (botón «Expulsar») y desconecta el cable.\n" +
          "2. En el Kindle, abre Configuración (o «Todos los ajustes»), toca el menú ⋮ de arriba a la derecha y elige «Actualizar tu Kindle». " +
          "Si no sale, está en Opciones del dispositivo › Opciones avanzadas.\n" +
          "3. Acepta. Tarda unos minutos y se reinicia solo: mejor con batería o enchufado."
        : "1. Desconecta el cable del Kindle (en el Scribe, toca antes «Desconectar» en su pantalla).\n" +
          "2. En el Kindle, abre Configuración (o «Todos los ajustes»), toca el menú ⋮ de arriba a la derecha y elige «Actualizar tu Kindle». " +
          "Si no sale, está en Opciones del dispositivo › Opciones avanzadas.\n" +
          "3. Acepta. Tarda unos minutos y se reinicia solo: mejor con batería o enchufado.";

    private void ResetFirmware()
    {
        _firmwareCheck++;
        _update = null;
        ShowModelPicker = false;
        KindleModel = Reader is { Kind: ReaderKind.Kindle } reader
            ? KindleModels.FromSerial(reader.SerialNumber) ?? KindleModels.Remembered(reader.SerialNumber)
            : null;
        SetFirmware(FirmwareState.Hidden, "", "");
    }

    public void ChangeModel()
    {
        ShowModelPicker = true;
        Notify(nameof(ShowModelPicker), nameof(CanChangeModel));
    }

    private void SetFirmware(FirmwareState state, string title, string detail)
    {
        FirmwareState = state;
        FirmwareTitle = title;
        FirmwareDetail = detail;
        Notify(nameof(FirmwareState), nameof(ShowFirmware), nameof(IsCheckingFirmware), nameof(CanChangeModel), nameof(ShowInstallFirmware),
            nameof(CanInstallFirmware), nameof(IsFirmwareCopied), nameof(FirmwareTitle), nameof(FirmwareDetail),
            nameof(InstallFirmwareText), nameof(FirmwareSteps), nameof(KindleModel), nameof(PickedModel), nameof(ShowModelPicker), nameof(ShowRetryFirmware),
            nameof(ReaderDetails), nameof(HasReaderDetails));
    }

    /// <summary>Busca la última versión para el modelo del Kindle y si ya hay una copiada esperando a instalarse.</summary>
    public async Task CheckFirmwareAsync()
    {
        if (Reader is not { Kind: ReaderKind.Kindle } reader) return;
        var check = ++_firmwareCheck;
        var installed = reader.Software;
        if (KindleModel is not { } model)
        {
            ShowModelPicker = true;
            SetFirmware(FirmwareState.NeedsModel, "¿Qué Kindle es?",
                "Por su número de serie no se sabe qué modelo es (los más nuevos aún no están en la lista que usa Overhaul). " +
                "Elígelo para buscar su actualización: se recordará para la próxima vez.");
            return;
        }
        SetFirmware(FirmwareState.Checking, "Buscando actualizaciones del Kindle…", "");

        // ¿Hay ya una copiada y sin instalar?
        string? pending = null;
        try
        {
            var copied = await Task.Run(() => KindleFirmware.OnReader(reader));
            pending = copied.Select(c => c.Version).Where(v => v is not null && (installed.Length == 0 || KindleFirmware.Compare(v, installed) > 0))
                .OrderDescending(Comparer<string?>.Create((a, b) => KindleFirmware.Compare(a!, b!))).FirstOrDefault();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException)
        {
            Log.Debug($"No se ha podido mirar si hay una actualización copiada en el Kindle: {ex.Message}");
        }
        if (check != _firmwareCheck) return;

        if (!NetworkStatus.Current.HasInternet)
        {
            if (KindleFirmware.LastKnown(model) is { } known) ShowLatest(model, known, installed, pending, KnownNote(known, "Sin internet"));
            else if (pending is not null) SetCopied(pending);
            else SetFirmware(FirmwareState.Offline, "Sin internet", "Conéctate a internet para buscar actualizaciones del Kindle.");
            return;
        }
        try
        {
            if (!_latest.TryGetValue(model.Key, out var latest))
            {
                latest = await KindleFirmware.LatestAsync(model, CancellationToken.None);
                _latest[model.Key] = latest;
                Log.Info($"Última versión de Amazon para el {model.Name}: {latest.Version} ({latest.FileName}).");
            }
            if (check != _firmwareCheck) return;
            ShowLatest(model, latest, installed, pending, "");
        }
        catch (Exception ex) when (ex is IOException or System.Net.Http.HttpRequestException or TaskCanceledException)
        {
            if (check != _firmwareCheck) return;
            Log.Warning($"No se ha podido buscar la actualización del {model.Name}: {ex.Message}");
            // Si ya se le preguntó otro día, vale lo que dijo entonces (las versiones salen cada pocos meses).
            if (KindleFirmware.LastKnown(model) is { } known) ShowLatest(model, known, installed, pending, KnownNote(known, "Amazon no contesta ahora"));
            else if (pending is not null) SetCopied(pending);
            else SetFirmware(FirmwareState.Failed, "No se ha podido buscar la actualización", ex.Message);
        }
    }

    private static string KnownNote(KindleUpdate known, string why) =>
        $" ({why}: es lo que dijo Amazon el {known.Checked.ToString("d", MachineInfo.Spanish)}.)";

    private void ShowLatest(KindleModel model, KindleUpdate latest, string installed, string? pending, string note)
    {
        _update = latest;
        if (installed.Length > 0 && KindleFirmware.Compare(latest.Version, installed) <= 0)
        {
            SetFirmware(FirmwareState.UpToDate, "Software al día", $"Tiene la {installed}, la última que hay para el {model.Name}.{note}");
        }
        else if (pending is not null && KindleFirmware.Compare(pending, latest.Version) >= 0)
        {
            SetCopied(pending);
        }
        else
        {
            SetFirmware(FirmwareState.Available, $"Hay una actualización: la {latest.Version}",
                (installed.Length > 0 ? $"Tiene la {installed}. " : "") +
                $"Se descarga la oficial de Amazon y se copia al Kindle; después se instala desde el propio Kindle.{note}");
        }
    }

    public bool ShowRetryFirmware => FirmwareState == FirmwareState.Failed;

    /// <summary>Si se abrió la lista de modelos y no se cambió nada, se vuelve a cerrar.</summary>
    public void HideModelPicker()
    {
        if (KindleModel is null || !ShowModelPicker) return;
        ShowModelPicker = false;
        Notify(nameof(ShowModelPicker), nameof(CanChangeModel));
    }

    private void SetCopied(string version)
    {
        SetFirmware(FirmwareState.Copied, $"La actualización {version} ya está en el Kindle: falta instalarla", "");
    }

    /// <summary>Descarga la actualización de Amazon y la copia al Kindle.</summary>
    public async Task InstallFirmwareAsync()
    {
        if (Reader is not { Kind: ReaderKind.Kindle } reader || _update is not { } update) return;
        string? error = null;
        var outcome = await TaskManager.Current.RunAsync($"Copiar la actualización {update.Version} al Kindle", async context =>
        {
            try { await KindleFirmware.CopyToReaderAsync(reader, update, context); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                error = ex.Message;
                throw;
            }
        });
        if (Reader != reader) return;
        await Task.Run(reader.RefreshSpace);
        // Si entretanto se ha elegido otro modelo, lo copiado era para el anterior: se vuelve a mirar qué hay.
        if (KindleModel?.Key != update.Model.Key) _ = CheckFirmwareAsync();
        else if (outcome == TaskOutcome.Completed) SetCopied(update.Version);
        else if (error is not null) SetFirmware(FirmwareState.Available, $"Hay una actualización: la {update.Version}", $"No se ha podido copiar: {error}");
        await SpaceChangedAsync();
    }

    private static Task OnUi(Action action) => Application.Current.Dispatcher.InvokeAsync(action).Task;

    private void Notify(params string[] names)
    {
        foreach (var name in names) PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
