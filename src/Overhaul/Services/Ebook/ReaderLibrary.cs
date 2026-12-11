using System.Collections.Concurrent;
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Windows.Media.Imaging;
using Overhaul.Services.Usb;

namespace Overhaul.Services.Ebook;

/// <summary>Cómo está la portada de un libro en un Kindle (que no la lee del libro, sino de una miniatura aparte).</summary>
public enum KindleCover { Ok, Missing, Placeholder }

/// <summary>Un libro del lector, como se muestra en la biblioteca.</summary>
public sealed class ReaderBook : INotifyPropertyChanged
{
    public required ReaderFile File { get; init; }
    public required string Format { get; init; }

    public string Title { get; set => Set(ref field, value); } = "";
    public string Author { get; set => Set(ref field, value); } = "";
    public string? Asin { get; set; }
    public string? CdeType { get; set; }
    public bool HasDrm { get; set => Set(ref field, value); }
    public BitmapSource? Cover { get; set => Set(ref field, value); }
    public bool DetailsLoaded { get; set; }

    /// <summary>Los diccionarios del Kindle: no se enseñan (son del sistema).</summary>
    public bool IsDictionary { get; set; }

    /// <summary>Kindle: si su miniatura falta o es la genérica de Amazon (el libro sale sin portada).</summary>
    public KindleCover KindleCover
    {
        get;
        set
        {
            Set(ref field, value);
            OnPropertyChanged(nameof(CoverBroken));
        }
    }

    public bool CoverBroken => KindleCover != KindleCover.Ok;

    public string SizeText => FormatSize(File.Size);

    // (Lo que no llega a 1 KB cuenta como 1 KB; solo lo vacío sale como 0 KB.)
    public static string FormatSize(long bytes) => bytes >= 1_000_000
        ? ByteSize.Capacity(bytes)
        : (bytes <= 0 ? 0 : Math.Max(1, bytes / 1000)).ToString(System.Globalization.CultureInfo.GetCultureInfo("es-ES")) + " KB";
    public string Details => $"{Format} · {SizeText}";
    public string FileName => File.Name;
    public string Initial => Title.Length > 0 ? char.ToUpperInvariant(Title[0]).ToString() : "?";

    // Sin distinguir mayúsculas ni tildes: «perez» encuentra «Pérez».
    private static readonly System.Globalization.CompareInfo SearchCompare = System.Globalization.CultureInfo.GetCultureInfo("es-ES").CompareInfo;
    private const System.Globalization.CompareOptions SearchOptions =
        System.Globalization.CompareOptions.IgnoreCase | System.Globalization.CompareOptions.IgnoreNonSpace;

    public bool Matches(string query) =>
        SearchCompare.IndexOf(Title, query, SearchOptions) >= 0 || SearchCompare.IndexOf(Author, query, SearchOptions) >= 0 ||
        SearchCompare.IndexOf(File.Name, query, SearchOptions) >= 0;

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    private void Set<T>(ref T field, T value, [CallerMemberName] string name = "")
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        OnPropertyChanged(name);
        if (name == nameof(Title)) OnPropertyChanged(nameof(Initial));
    }
}

/// <summary>Lee la biblioteca de un lector: qué libros tiene, con sus datos y portadas, y la borra o arregla.</summary>
public static partial class ReaderLibrary
{
    private const int CoverWidth = 240;
    public const int KindleThumbnailHeight = 500;

    private sealed record CachedInfo(string Title, string Author, string? Asin, string? CdeType, bool HasDrm, byte[]? Cover, bool IsDictionary = false);

    // Lo ya leído en esta sesión (sobre todo para MTP, donde leer un libro es lento): por lector, ruta, tamaño y fecha.
    private static readonly ConcurrentDictionary<string, CachedInfo> Cache = new();

    // Para no repetirlo en cada recarga: si cada miniatura del Kindle (por nombre y tamaño) es la genérica de Amazon, y cada
    // portada ya preparada para la pantalla.
    private static readonly ConcurrentDictionary<string, bool> Placeholders = new();
    private static readonly ConcurrentDictionary<string, BitmapSource?> Displayed = new();

    /// <summary>Los libros del lector, con el título sacado del nombre del archivo (los datos de verdad, con LoadDetails).</summary>
    public static List<ReaderBook> List(EbookReader reader)
    {
        var books = new List<ReaderBook>();
        foreach (var file in reader.ListBooks())
        {
            var (title, author) = FromFileName(file.Name);
            books.Add(new ReaderBook { File = file, Format = FormatOf(file.Name), Title = title, Author = author });
        }
        return books;
    }

    /// <summary>Lee los datos y la portada de cada libro (y, en los Kindle, cómo están sus miniaturas).</summary>
    public static void LoadDetails(EbookReader reader, IReadOnlyList<ReaderBook> books, CancellationToken token, Action<int>? progress = null)
    {
        var thumbnails = reader.CanWriteThumbnails ? KindleThumbnails((DriveReader)reader) : null;
        var done = 0;
        foreach (var book in books)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                LoadDetails(reader, book, thumbnails);
            }
            // Un libro raro o dañado se queda con su nombre de archivo, sin cortar la lectura de los demás.
            catch (Exception ex) when (ex is UnauthorizedAccessException or BookFormatException || BookImages.IsUnreadable(ex))
            {
                Log.Debug($"No se han podido leer los datos de {book.File.Path}: {ex.Message}");
            }
            progress?.Invoke(++done);
        }
    }

    private static void LoadDetails(EbookReader reader, ReaderBook book, Dictionary<string, long>? thumbnails)
    {
        var key = $"{reader.Key}|{book.File.Path}|{book.File.Size}|{book.File.Modified.Ticks}";
        if (!Cache.TryGetValue(key, out var info))
        {
            info = ReadInfo(reader, book);
            Cache[key] = info;
        }
        if (info.Title.Length > 0) book.Title = info.Title;
        if (info.Author.Length > 0) book.Author = info.Author;
        book.Asin = info.Asin;
        book.CdeType = info.CdeType;
        book.HasDrm = info.HasDrm;
        book.IsDictionary = info.IsDictionary;

        // La portada que se enseña: la del libro o, si no tiene, la miniatura del Kindle.
        var coverKey = info.Cover is null ? null : key;
        Func<byte[]?> coverData = () => info.Cover;
        if (thumbnails is not null && book.Asin is not null && book.Format is "AZW3" or "AZW" or "MOBI" or "KFX")
        {
            // El Kindle enseña la miniatura de system\thumbnails, no la portada del libro.
            var name = ThumbnailName(book.Asin, book.CdeType ?? "EBOK");
            if (!thumbnails.TryGetValue(name, out var length)) book.KindleCover = book.CdeType == "PDOC" ? KindleCover.Ok : KindleCover.Missing;
            else
            {
                var thumbnailKey = $"{reader.Key}|{name}|{length}";
                byte[]? data = null;
                byte[]? Data() => data ??= length < 200_000 ? reader.ReadFile($"system/thumbnails/{name}") : null;
                var placeholder = Placeholders.GetOrAdd(thumbnailKey, _ => Data() is { } read && BookImages.Size(read) is { } size && size.Width < 100);
                book.KindleCover = placeholder ? KindleCover.Placeholder : KindleCover.Ok;
                if (coverKey is null && !placeholder)
                {
                    coverKey = thumbnailKey;
                    coverData = Data;
                }
            }
            // Un libro sin portada propia no se puede arreglar: no se marca.
            if (info.Cover is null && book.KindleCover != KindleCover.Ok) book.KindleCover = KindleCover.Ok;
        }
        book.Cover = coverKey is null ? null : Displayed.GetOrAdd(coverKey, _ => BookImages.ForDisplay(coverData(), CoverWidth));
        book.DetailsLoaded = true;
    }

    private static CachedInfo ReadInfo(EbookReader reader, ReaderBook book)
    {
        switch (book.Format)
        {
            case "AZW3" or "AZW" or "MOBI":
            {
                using var stream = Open(reader, book.File);
                var info = MobiReader.ReadInfo(stream, out var cover);
                if (info is null) return new CachedInfo("", "", null, null, false, null);
                return new CachedInfo(info.Title, string.Join(", ", info.Authors), info.Asin, info.CdeType, info.HasDrm, Shrink(cover), info.IsDictionary);
            }
            case "EPUB" or "KEPUB":
            {
                using var stream = Open(reader, book.File);
                var result = EpubReader.ReadInfo(stream, out var cover);
                if (result is not { } r) return new CachedInfo("", "", null, null, false, null);
                return new CachedInfo(r.Metadata.Title, string.Join(", ", r.Metadata.Authors), null, null, r.HasDrm, Shrink(cover));
            }
            case "PDF":
            {
                using var stream = Open(reader, book.File);
                return new CachedInfo("", "", null, null, false, PdfCover.Render(stream, 360));
            }
            case "KFX":
            {
                // Los KFX de Amazon llevan el ASIN en el nombre (…_B0XXXXXXXX.kfx); su portada es la miniatura del Kindle.
                var asin = AsinInName().Match(Path.GetFileNameWithoutExtension(book.File.Name));
                return new CachedInfo("", "", asin.Success ? asin.Groups[1].Value : null, "EBOK", false, null);
            }
            default:
                return new CachedInfo("", "", null, null, false, null);
        }
    }

    // En unidad, el archivo tal cual (se lee solo lo que hace falta); por MTP hay que traerlo entero.
    private static Stream Open(EbookReader reader, ReaderFile file) =>
        reader is DriveReader drive ? drive.OpenRead(file) : new MemoryStream(reader.Read(file));

    // La portada se guarda pequeña: solo es para la biblioteca. (Si no se puede leer, tal cual: ForDisplay dirá.)
    private static byte[]? Shrink(byte[]? cover)
    {
        if (cover is null) return null;
        try { return cover.Length > 150_000 ? BookImages.Thumbnail(cover, 360, 85) : cover; }
        catch (Exception ex) when (BookImages.IsUnreadable(ex))
        {
            return cover;
        }
    }

    // ---- Kindle: miniaturas ----

    public static string ThumbnailName(string asin, string cdeType) => $"thumbnail_{asin}_{cdeType}_portrait.jpg";

    private static Dictionary<string, long> KindleThumbnails(DriveReader reader)
    {
        var result = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        var folder = Path.Combine(reader.Root, "system", "thumbnails");
        try
        {
            if (!Directory.Exists(folder)) return result;
            foreach (var file in new DirectoryInfo(folder).EnumerateFiles("thumbnail_*.jpg")) result[file.Name] = file.Length;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return result;
    }

    /// <summary>Escribe la miniatura que el Kindle usa como portada de un libro.</summary>
    public static void WriteKindleThumbnail(EbookReader reader, string asin, string cdeType, byte[] cover)
    {
        if (!reader.CanWriteThumbnails) return;
        reader.Write($"system/thumbnails/{ThumbnailName(asin, cdeType)}", BookImages.Thumbnail(cover, KindleThumbnailHeight));
    }

    /// <summary>
    /// Vuelve a poner la portada de los libros que el Kindle enseña sin ella (miniatura que falta o la genérica de Amazon),
    /// sacándola de cada libro. Un libro que no se puede leer se salta (y se cuenta) sin parar los demás.
    /// </summary>
    public static (int Repaired, List<string> Failed) RepairCovers(EbookReader reader, IEnumerable<ReaderBook> books, TaskContext ctx)
    {
        var failed = new List<string>();
        if (!reader.CanWriteThumbnails) return (0, failed);
        var broken = books.Where(b => b.CoverBroken && b.Asin is not null).ToList();
        var repaired = 0;
        for (var i = 0; i < broken.Count; i++)
        {
            ctx.Token.ThrowIfCancellationRequested();
            var book = broken[i];
            ctx.Report($"Portada de «{book.Title}» ({i + 1} de {broken.Count})…", 100.0 * i / broken.Count);
            try
            {
                using var stream = Open(reader, book.File);
                if (MobiReader.ReadInfo(stream, out var cover) is null || cover is null)
                {
                    Log.Warning($"«{book.Title}»: no se ha encontrado su portada dentro del libro ({book.File.Path}).");
                    failed.Add(book.Title);
                    continue;
                }
                WriteKindleThumbnail(reader, book.Asin!, book.CdeType ?? "EBOK", cover);
                book.KindleCover = KindleCover.Ok;
                repaired++;
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or BookFormatException || BookImages.IsUnreadable(ex))
            {
                // Si el que falla es el Kindle (desconectado), no tiene sentido seguir con los demás.
                if (!reader.IsConnected()) throw;
                Log.Warning($"«{book.Title}»: no se ha podido reparar su portada ({ex.Message.TrimEnd('.')}).");
                failed.Add(book.Title);
            }
        }
        return (repaired, failed);
    }

    // ---- Borrar ----

    /// <summary>Borra un libro con lo que el lector guarda de él: sus notas y marcas (.sdr) y, en un Kindle, su miniatura.</summary>
    public static void Delete(EbookReader reader, ReaderBook book)
    {
        // Las notas (.sdr) las dejan junto al libro los Kindle y también KOReader en Kobo o PocketBook. Si otro libro se
        // llama igual («Libro.pdf» y «Libro.azw3» comparten «Libro.sdr»), son también suyas y se quedan.
        var stem = Stem(book.File.Path);
        var folder = book.File.Path.Contains('/') ? book.File.Path[..book.File.Path.LastIndexOf('/')] : "";
        var shared = reader.ListFolder(folder).Any(f => f.Key != book.File.Key && EbookReader.IsBook(f.Name) &&
                                                         Stem(f.Path).Equals(stem, StringComparison.OrdinalIgnoreCase));
        reader.Delete(book.File);
        if (!shared) reader.Delete(stem + ".sdr");
        if (reader.CanWriteThumbnails && book.Asin is not null) reader.Delete($"system/thumbnails/{ThumbnailName(book.Asin, book.CdeType ?? "EBOK")}");
        // La carpeta del autor, si se ha quedado vacía (solo la del libro, y nunca la de todos los libros ni la raíz).
        if (folder.Length > 0 && !folder.Equals(reader.BooksFolder, StringComparison.OrdinalIgnoreCase)) reader.DeleteFolderIfEmpty(folder);
    }

    /// <summary>
    /// «documents/Libro.azw3» → «documents/Libro»: el nombre de su carpeta de notas sin «.sdr». Solo se quita la última
    /// extensión, como hace KOReader («Libro.kepub.epub» → «Libro.kepub.sdr»).
    /// </summary>
    public static string Stem(string path) => path[..^Path.GetExtension(path).Length];

    // ---- Nombres ----

    public static string FormatOf(string name)
    {
        var lower = name.ToLowerInvariant();
        if (lower.EndsWith(".kepub.epub", StringComparison.Ordinal) || lower.EndsWith(".kepub", StringComparison.Ordinal)) return "KEPUB";
        return Path.GetExtension(lower) switch
        {
            ".mobi" or ".prc" => "MOBI",
            ".azw8" => "KFX",
            ".htm" => "HTML",
            var e => e.TrimStart('.').ToUpperInvariant(),
        };
    }

    /// <summary>Título y autor a partir del nombre del archivo («Título - Autor.azw3»).</summary>
    public static (string Title, string Author) FromFileName(string name)
    {
        var stem = name;
        if (stem.EndsWith(".kepub.epub", StringComparison.OrdinalIgnoreCase)) stem = stem[..^11];
        else stem = Path.GetFileNameWithoutExtension(stem);
        stem = AsinInName().Replace(stem, "").Replace('_', ' ').Trim();
        var dash = stem.LastIndexOf(" - ", StringComparison.Ordinal);
        return dash > 0 ? (stem[..dash].Trim(), stem[(dash + 3)..].Trim()) : (stem, "");
    }

    [GeneratedRegex(@"[_ ](B[0-9A-Z]{9})(?:_EBOK|_PDOC)?$")]
    private static partial Regex AsinInName();
}
