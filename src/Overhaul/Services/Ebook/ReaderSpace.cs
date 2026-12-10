using System.ComponentModel;
using System.IO;

namespace Overhaul.Services.Ebook;

public enum SpaceKind { Book, Dictionary, Audiobook, OrphanNotes, Screenshots, Update }

/// <summary>Algo del lector que ocupa espacio y se puede borrar: un libro (con sus notas), un diccionario, un audiolibro…</summary>
public sealed class SpaceItem : INotifyPropertyChanged
{
    public required string Title { get; init; }
    public required string Detail { get; init; }
    public required SpaceKind Kind { get; init; }
    public required long Size { get; init; }

    /// <summary>Los archivos que se borran (si es un libro de la biblioteca, se borra con ReaderLibrary.Delete).</summary>
    public IReadOnlyList<ReaderFile> Files { get; init; } = [];

    /// <summary>Las carpetas que se borran enteras (las .sdr de notas).</summary>
    public IReadOnlyList<string> Folders { get; init; } = [];

    public ReaderBook? Book { get; init; }

    /// <summary>Lo que conviene saber antes de borrarlo (null si nada).</summary>
    public string? Warning { get; init; }

    /// <summary>Lo que ocupa comparado con lo que más ocupa (0 a 1), para la barrita.</summary>
    public double Share { get; set; }

    public string SizeText => ReaderBook.FormatSize(Size);
    public bool HasWarning => Warning is not null;

    public string KindText => Kind switch
    {
        SpaceKind.Book => "Libro",
        SpaceKind.Dictionary => "Diccionario",
        SpaceKind.Audiobook => "Audiolibro",
        SpaceKind.OrphanNotes => "Notas sueltas",
        SpaceKind.Screenshots => "Capturas",
        _ => "Actualización",
    };

    public string Glyph => Kind switch
    {
        SpaceKind.Book => "",
        SpaceKind.Dictionary => "",
        SpaceKind.Audiobook => "",
        SpaceKind.OrphanNotes => "",
        SpaceKind.Screenshots => "",
        _ => "",
    };

    public bool IsSelected
    {
        get;
        set
        {
            if (field == value) return;
            field = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected)));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}

public enum SpaceSegmentKind { Books, Extras, System, Other, Free }

/// <summary>Una parte de la barra de espacio del lector.</summary>
public sealed record SpaceSegment(SpaceSegmentKind Kind, string Name, long Size)
{
    public string SizeText => ReaderBook.FormatSize(Size);
    public double Weight => Size;
    public string ToolTip => $"{Name}: {SizeText}";
}

/// <summary>El resultado de mirar qué ocupa el lector.</summary>
public sealed record SpaceReport(
    IReadOnlyList<SpaceItem> Items,
    long Books,
    long Extras,
    long System,
    long Other,
    int Files);

/// <summary>
/// Qué ocupa el lector: recorre todos sus archivos y los agrupa en lo que se puede borrar (libros con sus notas,
/// diccionarios, audiolibros, notas de libros que ya no están, capturas, actualizaciones ya instaladas) y lo que no
/// (el sistema del lector y lo demás).
/// </summary>
public static class ReaderSpace
{
    // Carpetas del sistema de cada lector: no se ofrecen para borrar.
    private static readonly string[] SystemFolders =
    [
        "system", "voice", ".active_content_sandbox", ".hidden", ".kobo", ".kobo-images", ".adobe-digital-editions",
        "android", "lost.dir", "$recycle.bin", ".trashes", ".spotlight-v100", ".fseventsd",
    ];

    public static SpaceReport Analyze(EbookReader reader, IReadOnlyList<ReaderBook> library, string installedVersion,
        Action<int>? progress, CancellationToken token)
    {
        var files = reader.ListAll(progress, token);
        // Por la clave de cada archivo (por MTP puede haber dos con la misma ruta).
        var byKey = new Dictionary<string, ReaderBook>(StringComparer.Ordinal);
        foreach (var book in library) byKey.TryAdd(book.File.Key, book);

        // Cada libro con lo suyo: su carpeta .sdr (notas, subrayados, páginas y, en los KFX, el propio contenido).
        var bookFiles = new Dictionary<string, (ReaderFile File, ReaderBook? Book)>(StringComparer.Ordinal); // clave → libro
        var stems = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);    // «documents/Libro» → clave del libro
        var sharedStems = new HashSet<string>(StringComparer.OrdinalIgnoreCase);         // dos libros con el mismo nombre
        var otherStems = new HashSet<string>(StringComparer.OrdinalIgnoreCase);          // archivos que no se cuentan como libros
        foreach (var file in files)
        {
            if (IsSystem(file.Path) || file.Path.Contains(".sdr/", StringComparison.OrdinalIgnoreCase)) continue;
            var stem = ReaderLibrary.Stem(file.Path);
            var inBooks = byKey.TryGetValue(file.Key, out var book);
            if (!inBooks && !(EbookReader.IsBook(file.Name) && !IsSpecialFolder(file.Path)))
            {
                otherStems.Add(stem);
                continue;
            }
            bookFiles[file.Key] = (file, book);
            if (!stems.TryAdd(stem, file.Key)) sharedStems.Add(stem);
        }

        var sidecars = new Dictionary<string, long>(StringComparer.Ordinal);             // clave del libro → lo que ocupan sus notas
        var orphans = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);    // carpeta .sdr sin libro → lo que ocupa
        var updates = new List<ReaderFile>();
        var screenshots = new List<ReaderFile>();
        var dictionaries = new List<ReaderFile>();
        var audiobooks = new List<ReaderFile>();
        long system = 0, other = 0;

        foreach (var file in files)
        {
            token.ThrowIfCancellationRequested();
            var path = file.Path;
            var top = path.Contains('/') ? path[..path.IndexOf('/')] : "";
            if (IsSystem(path))
            {
                system += file.Size;
            }
            else if (path.IndexOf(".sdr/", StringComparison.OrdinalIgnoreCase) is var sdr and > 0)
            {
                var folder = path[..(sdr + 4)];
                var stem = folder[..^4];
                // Solo son «de libros que ya no están» si no queda ningún archivo con su nombre: las de dos libros que se
                // llaman igual, o las de un archivo que no se cuenta como libro, se quedan (y cuentan en «Otros»).
                if (sharedStems.Contains(stem) || otherStems.Contains(stem)) other += file.Size;
                else if (stems.TryGetValue(stem, out var bookKey)) sidecars[bookKey] = sidecars.GetValueOrDefault(bookKey) + file.Size;
                else orphans[folder] = orphans.GetValueOrDefault(folder) + file.Size;
            }
            else if (bookFiles.ContainsKey(file.Key))
            {
                // Se cuenta abajo, con sus notas.
            }
            else if (top.Length == 0 && KindleFirmware.IsUpdateFile(path))
            {
                updates.Add(file);
            }
            else if (top.Equals("screenshots", StringComparison.OrdinalIgnoreCase) ||
                     (top.Length == 0 && path.StartsWith("screenshot", StringComparison.OrdinalIgnoreCase)))
            {
                screenshots.Add(file);
            }
            else if (path.StartsWith("documents/dictionaries/", StringComparison.OrdinalIgnoreCase))
            {
                dictionaries.Add(file);
            }
            else if (top.Equals("audible", StringComparison.OrdinalIgnoreCase) && file.Size >= 1_000_000)
            {
                audiobooks.Add(file);
            }
            else
            {
                other += file.Size;
            }
        }

        var items = new List<SpaceItem>();
        long books = 0, extras = 0;
        foreach (var (key, (file, book)) in bookFiles)
        {
            var size = file.Size + sidecars.GetValueOrDefault(key);
            var isDictionary = book?.IsDictionary == true;
            if (isDictionary) extras += size;
            else books += size;
            var (title, author) = book is not null ? (book.Title, book.Author) : ReaderLibrary.FromFileName(file.Name);
            var format = book?.Format ?? ReaderLibrary.FormatOf(file.Name);
            items.Add(new SpaceItem
            {
                Kind = isDictionary ? SpaceKind.Dictionary : SpaceKind.Book,
                Title = title,
                Detail = author.Length > 0 ? $"{author} · {format}" : format,
                Size = size,
                Book = book,
                Files = book is not null ? [] : [file],
                Folders = book is null && sidecars.ContainsKey(key) ? [ReaderLibrary.Stem(file.Path) + ".sdr"] : [],
                Warning = isDictionary ? DictionaryWarning : null,
            });
        }
        foreach (var file in dictionaries)
        {
            extras += file.Size;
            items.Add(new SpaceItem
            {
                Kind = SpaceKind.Dictionary, Title = Path.GetFileNameWithoutExtension(file.Name), Detail = "Diccionario del Kindle",
                Size = file.Size, Files = [file], Warning = DictionaryWarning,
            });
        }
        foreach (var file in audiobooks)
        {
            extras += file.Size;
            items.Add(new SpaceItem
            {
                Kind = SpaceKind.Audiobook, Title = Path.GetFileNameWithoutExtension(file.Name), Detail = "Audiolibro de Audible",
                Size = file.Size, Files = [file],
                Warning = "Si es tuyo, se puede volver a descargar desde el Kindle (con wifi).",
            });
        }
        if (orphans.Count > 0)
        {
            var size = orphans.Values.Sum();
            other += size;
            items.Add(new SpaceItem
            {
                Kind = SpaceKind.OrphanNotes,
                Title = "Notas de libros que ya no están",
                Detail = orphans.Count == 1 ? "Una carpeta .sdr que dejó un libro borrado" : $"{orphans.Count} carpetas .sdr que dejaron libros borrados",
                Size = size, Folders = orphans.Keys.ToList(), IsSelected = true,
            });
        }
        if (screenshots.Count > 0)
        {
            var size = screenshots.Sum(f => f.Size);
            other += size;
            items.Add(new SpaceItem
            {
                Kind = SpaceKind.Screenshots, Title = "Capturas de pantalla",
                Detail = screenshots.Count == 1 ? "1 imagen" : $"{screenshots.Count} imágenes",
                Size = size, Files = screenshots,
            });
        }
        foreach (var file in updates)
        {
            other += file.Size;
            var version = KindleFirmware.VersionOf(file.Name);
            var installed = version is not null && installedVersion.Length > 0 && KindleFirmware.Compare(version, installedVersion) <= 0;
            items.Add(new SpaceItem
            {
                Kind = SpaceKind.Update,
                Title = version is null ? file.Name : $"Actualización del Kindle {version}",
                Detail = installed ? "Ya está instalada: sobra" : "Copiada y todavía sin instalar",
                Size = file.Size, Files = [file], IsSelected = installed,
                Warning = installed ? null : "Si la borras, no se podrá instalar desde el Kindle hasta volver a copiarla.",
            });
        }

        items.Sort((a, b) => b.Size.CompareTo(a.Size));
        var largest = Math.Max(1, items.Count > 0 ? items[0].Size : 1);
        foreach (var item in items) item.Share = (double)item.Size / largest;
        return new SpaceReport(items, books, extras, system, other, files.Count);
    }

    private const string DictionaryWarning = "Si lo borras, el Kindle lo puede volver a descargar (con wifi) al buscar una palabra.";

    private static bool IsSystem(string path)
    {
        var top = path.Contains('/') ? path[..path.IndexOf('/')] : "";
        return top.Length > 0 && SystemFolders.Contains(top, StringComparer.OrdinalIgnoreCase);
    }

    // Carpetas que no son de libros aunque tengan archivos que lo parezcan (los diccionarios se cuentan aparte).
    private static bool IsSpecialFolder(string path) =>
        path.StartsWith("documents/dictionaries/", StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith("audible/", StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith("screenshots/", StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith("fonts/", StringComparison.OrdinalIgnoreCase) ||
        path.Equals("documents/My Clippings.txt", StringComparison.OrdinalIgnoreCase) ||
        !path.Contains('/') && KindleFirmware.IsUpdateFile(path);

    /// <summary>Borra un elemento: los libros de la biblioteca, con su portada guardada y sus notas.</summary>
    public static void Delete(EbookReader reader, SpaceItem item)
    {
        if (item.Book is not null) ReaderLibrary.Delete(reader, item.Book);
        foreach (var file in item.Files) reader.Delete(file);
        foreach (var folder in item.Folders) reader.Delete(folder);
    }
}
