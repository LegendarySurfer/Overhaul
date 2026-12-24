using System.ComponentModel;
using System.IO;
using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Text;
using System.Windows.Media.Imaging;

namespace Overhaul.Services.Ebook;

/// <summary>Cómo se pasa un libro al lector.</summary>
public enum OutputFormat
{
    /// <summary>AZW3 como libro (EBOK): sale en la biblioteca con su portada.</summary>
    Azw3,

    /// <summary>AZW3 como documento personal (PDOC).</summary>
    Azw3Personal,

    Epub,
    Kepub,

    /// <summary>El archivo tal cual (en Kindle, los AZW3 y MOBI con sus datos de identidad ajustados).</summary>
    AsIs,
}

/// <summary>A qué lector van los libros (para elegir el formato): su tipo y si va por MTP.</summary>
public sealed record ReaderTarget(ReaderKind Kind, bool IsMtp);

/// <summary>Una opción de formato para un libro, con su consejo.</summary>
public sealed record FormatChoice(OutputFormat Format, string Label, string Tip, bool Recommended)
{
    public string DisplayName => Recommended ? $"{Label} · recomendado" : Label;
    public override string ToString() => DisplayName;
}

public enum PendingState { Analyzing, Ready, Working, Done, Failed }

/// <summary>Un archivo que se va a añadir al lector: lo que es, cómo se va a pasar y en qué va.</summary>
public sealed class PendingBook : INotifyPropertyChanged
{
    public required string SourcePath { get; init; }
    public string FileName => Path.GetFileName(SourcePath);
    public string SourceFormat => ReaderLibrary.FormatOf(SourcePath);
    public long Size { get; init; }
    public string SizeText => ByteSize.FileSize(Size);

    public string Title { get; set => Set(ref field, value); } = "";
    public string Author { get; set => Set(ref field, value); } = "";

    /// <summary>Lo leído del archivo: si se cambia el título o el autor, hay que rehacer el libro (no basta con copiarlo).</summary>
    public string OriginalTitle { get; set; } = "";
    public string OriginalAuthor { get; set; } = "";

    /// <summary>El autor en forma «Apellidos, Nombre», si el libro lo trae (para la carpeta del autor).</summary>
    public string? AuthorSort { get; set; }
    public bool MetadataEdited => Title.Trim() != OriginalTitle || Author.Trim() != OriginalAuthor;

    public byte[]? CoverData { get; set; }
    public BitmapSource? Cover { get; set => Set(ref field, value); }
    public bool HasDrm { get; set; }

    /// <summary>El archivo no se ha podido leer (dañado, no es lo que dice ser…).</summary>
    public bool Unreadable { get; set; }

    /// <summary>MOBI antiguo (sin parte KF8): se puede copiar a un Kindle, pero no convertir.</summary>
    public bool IsOldMobi { get; set; }

    /// <summary>
    /// Lo que se convirtió al analizarlo (Word, FB2, TXT, HTML) y la fecha del archivo entonces: al enviarlo se usa en vez de
    /// convertirlo otra vez. Se suelta al usarlo o al quitar el libro de la lista.
    /// </summary>
    internal BookContent? Analyzed { get; set; }
    internal DateTime AnalyzedWriteTime { get; set; }

    public IReadOnlyList<FormatChoice> Choices
    {
        get;
        set
        {
            Set(ref field, value);
            OnPropertyChanged(nameof(HasChoices));
        }
    } = [];

    public bool HasChoices => Choices.Count > 1;

    public FormatChoice? Selected
    {
        get;
        set
        {
            Set(ref field, value);
            OnPropertyChanged(nameof(Tip));
        }
    }

    public string Tip => Selected?.Tip ?? "";

    public PendingState State
    {
        get;
        set
        {
            Set(ref field, value);
            OnPropertyChanged(nameof(IsReady));
            OnPropertyChanged(nameof(IsBusy));
            OnPropertyChanged(nameof(IsDone));
            OnPropertyChanged(nameof(IsFailed));
            OnPropertyChanged(nameof(CanEdit));
            OnPropertyChanged(nameof(CanRemove));
            OnPropertyChanged(nameof(IsFinished));
            OnPropertyChanged(nameof(ShortName));
            OnPropertyChanged(nameof(Outcome));
        }
    }

    public bool CanRemove => !IsBusy;

    public bool IsReady => State == PendingState.Ready;
    public bool IsBusy => State is PendingState.Analyzing or PendingState.Working;
    public bool IsDone => State == PendingState.Done;
    public bool IsFailed => State == PendingState.Failed;
    public bool CanEdit => State == PendingState.Ready;

    /// <summary>Añadido (o guardado) o fallido: se enseña en una línea, sin las cajas.</summary>
    public bool IsFinished => IsDone || IsFailed;

    /// <summary>El título o, si no se ha podido leer, el nombre del archivo.</summary>
    public string ShortName => Unreadable || Title.Trim().Length == 0 ? FileName : Title.Trim();

    /// <summary>Lo que sigue al nombre en la línea de un libro terminado: dónde ha quedado, o por qué ha fallado.</summary>
    public string Outcome => IsDone ? $" → {Status}" : $" · {Status}";

    public string Status
    {
        get;
        set
        {
            Set(ref field, value);
            OnPropertyChanged(nameof(Outcome));
        }
    } = "Leyendo el archivo…";

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    private void Set<T>(ref T field, T value, [CallerMemberName] string name = "")
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        OnPropertyChanged(name);
    }
}

/// <summary>Prepara los libros que se añaden (qué son y en qué formato conviene pasarlos) y los convierte y copia.</summary>
public static class BookImport
{
    // ---- Análisis ----

    /// <summary>Lee título, autor y portada del archivo (en segundo plano) y elige los formatos posibles para el lector.</summary>
    public static void Analyze(PendingBook pending, ReaderTarget? target)
    {
        var path = pending.SourcePath;
        var (fileTitle, fileAuthor) = ReaderLibrary.FromFileName(Path.GetFileName(path));
        string title = "", author = "";
        byte[]? cover = null;
        try
        {
            switch (Path.GetExtension(path).ToLowerInvariant())
            {
                case ".epub" or ".kepub":
                {
                    using var stream = File.OpenRead(path);
                    if (EpubReader.ReadInfo(stream, out cover) is { } info)
                    {
                        title = info.Metadata.Title;
                        author = info.Metadata.AuthorText;
                        pending.AuthorSort = info.Metadata.AuthorSort;
                        pending.HasDrm = info.HasDrm;
                    }
                    else throw new BookFormatException("No es un EPUB válido.");
                    break;
                }
                case ".azw3" or ".mobi" or ".azw" or ".prc":
                {
                    using var stream = File.OpenRead(path);
                    var info = MobiReader.ReadInfo(stream, out cover) ?? throw new BookFormatException("No es un libro de Kindle válido.");
                    title = info.Title;
                    author = string.Join(" & ", info.Authors);
                    pending.HasDrm = info.HasDrm;
                    pending.IsOldMobi = !info.IsKf8;
                    break;
                }
                case ".pdf":
                {
                    using var stream = File.OpenRead(path);
                    cover = PdfCover.Render(stream, 600);
                    break;
                }
                case ".cbz":
                {
                    // Cómic: un zip de imágenes, una por página. La portada es la primera.
                    using var zip = ZipFile.OpenRead(path);
                    var first = zip.Entries.Where(e => BookPath.MediaTypeOf(e.Name).StartsWith("image/", StringComparison.Ordinal))
                        .OrderBy(e => e.FullName, StringComparer.OrdinalIgnoreCase).FirstOrDefault()
                        ?? throw new BookFormatException("No es un cómic CBZ: no tiene imágenes dentro.");
                    cover = BookZip.Read(first);
                    break;
                }
                default:
                {
                    var writeTime = File.GetLastWriteTimeUtc(path);
                    var book = BookSources.Load(path);
                    pending.Analyzed = book;
                    pending.AnalyzedWriteTime = writeTime;
                    title = book.Metadata.Title;
                    author = book.Metadata.AuthorText;
                    pending.AuthorSort = book.Metadata.AuthorSort;
                    cover = book.CoverImage is not null ? book.Get(book.CoverImage)?.Data : null;
                    break;
                }
            }
        }
        catch (Exception ex) when (ex is BookFormatException or IOException or UnauthorizedAccessException or InvalidDataException or System.Xml.XmlException
                                       or NotSupportedException)
        {
            pending.Status = ex is BookFormatException ? ex.Message : $"No se puede leer: {ex.Message}";
            pending.Unreadable = true;
            pending.State = PendingState.Failed;
            return;
        }

        pending.Title = pending.OriginalTitle = (title.Length > 0 ? title : fileTitle).Trim();
        pending.Author = pending.OriginalAuthor = (author.Length > 0 ? author : fileAuthor).Trim();
        pending.CoverData = cover;
        pending.Cover = BookImages.ForDisplay(cover, 200);
        UpdateChoices(pending, target);
    }

    /// <summary>Los formatos posibles para el lector conectado (o sin lector, para guardar en el equipo), con el recomendado primero.</summary>
    public static void UpdateChoices(PendingBook pending, ReaderTarget? target)
    {
        var kind = target?.Kind;
        if (pending.Unreadable) return;
        var choices = Choices(pending, target);
        // Si se había quedado en el recomendado, pasa al recomendado del nuevo lector; si lo cambió la persona, se respeta.
        var previous = pending.Selected is { Recommended: false } selected ? selected.Format : (OutputFormat?)null;
        pending.Choices = choices;
        pending.Selected = choices.FirstOrDefault(c => c.Format == previous) ?? choices.FirstOrDefault();
        if (choices.Count == 0)
        {
            pending.State = PendingState.Failed;
            pending.Status = NoChoiceReason(pending, kind);
        }
        else
        {
            pending.State = PendingState.Ready;
            pending.Status = pending.HasDrm ? "Tiene DRM: solo se puede copiar tal cual." : kind is null ? "Listo para convertir." : "Listo para añadir.";
        }
    }

    private static string NoChoiceReason(PendingBook pending, ReaderKind? kind)
    {
        if (pending.HasDrm)
        {
            return kind is null
                ? "Tiene DRM (protección anticopia): no se puede convertir, solo copiar tal cual a un lector que lo abra (conecta uno para añadirlo)."
                : "Tiene DRM (protección anticopia): este lector no lo puede abrir y no se puede convertir.";
        }
        if (pending.IsOldMobi) return "Es un MOBI antiguo: solo lo leen los Kindle, y no se puede convertir a otros formatos.";
        if (IsComic(pending.SourcePath))
        {
            return kind switch
            {
                null => "Los cómics CBZ no se convierten: se pasan tal cual a un Kobo o un PocketBook (conecta uno para añadirlo).",
                ReaderKind.Kindle => "Los Kindle no leen cómics CBZ y no se convierten: se pueden pasar tal cual a un Kobo o un PocketBook.",
                _ => "Este lector no lee cómics CBZ: se pueden pasar tal cual a un Kobo o un PocketBook.",
            };
        }
        return kind == ReaderKind.Kindle ? "Los Kindle no leen este formato y no se puede convertir." : "Este lector no lee este formato y no se puede convertir.";
    }

    private const string Azw3Tip =
        "El formato propio del Kindle: se ve con su portada en la biblioteca, el índice funciona y se puede cambiar la letra y el tamaño. Es el que mejor va para libros pasados por cable.";

    private const string Azw3PersonalTip =
        "El mismo AZW3, pero el Kindle lo guarda como documento personal (sale en «Documentos»). Úsalo si como libro no te enseña la portada.";

    private const string Azw3PersonalMtpTip =
        "El formato propio del Kindle, guardado como documento personal (sale en «Documentos»). En los Kindle de 2024 en adelante es lo más fiable para que salga con su portada: el Kindle la saca del propio libro.";

    private const string Azw3MtpTip =
        "Como libro normal de la biblioteca. En los Kindle de 2024 en adelante puede salir sin portada: por este tipo de conexión no se le puede poner.";

    private const string KepubTip =
        "El formato propio de Kobo: pasa las páginas más rápido y muestra el tiempo que te queda del capítulo y del libro, con estadísticas de lectura.";

    private const string EpubTip =
        "El estándar de los libros electrónicos: lo leen Kobo, PocketBook, Tolino y casi todos los lectores (menos Kindle). En Kobo lo abre su lector «clásico», más lento y sin estadísticas.";

    private const string PdfTip =
        "Los PDF se copian tal cual: la página se ve igual que en papel, pero la letra no se puede agrandar y en pantallas de 6\" se lee pequeño. Bien para manuales, cómics o documentos con dibujos; para novelas, mejor el original (Word, EPUB…) convertido.";

    private const string CbzTip = "Cómic en imágenes, una por página: este lector lo abre tal cual, sin convertir.";

    private static bool IsComic(string path) => Path.GetExtension(path).Equals(".cbz", StringComparison.OrdinalIgnoreCase);

    /// <summary>Los libros de Kindle (extensión en minúsculas, con el punto).</summary>
    private static bool IsKindleExtension(string extension) => extension is ".azw3" or ".mobi" or ".azw" or ".prc";

    private static List<FormatChoice> Choices(PendingBook pending, ReaderTarget? target)
    {
        var kind = target?.Kind;
        var extension = Path.GetExtension(pending.SourcePath).ToLowerInvariant();
        var isKindleFile = IsKindleExtension(extension);
        var isEpub = extension is ".epub" or ".kepub";
        var convertible = BookSources.IsConvertible(pending.SourcePath) && !pending.HasDrm && !pending.IsOldMobi;
        var choices = new List<FormatChoice>();

        if (extension == ".pdf")
        {
            choices.Add(new FormatChoice(OutputFormat.AsIs, "PDF tal cual", PdfTip, true));
            return choices;
        }
        if (IsComic(pending.SourcePath))
        {
            // Kobo y PocketBook leen los CBZ; no se convierten a nada.
            if (kind is ReaderKind.Kobo or ReaderKind.PocketBook) choices.Add(new FormatChoice(OutputFormat.AsIs, "CBZ tal cual", CbzTip, true));
            return choices;
        }

        switch (kind)
        {
            case ReaderKind.Kindle:
                if (isKindleFile)
                {
                    choices.Add(new FormatChoice(OutputFormat.AsIs, $"{pending.SourceFormat} tal cual",
                        pending.HasDrm
                            ? "Tiene DRM: solo lo abre el Kindle de la cuenta con la que se compró."
                            : "Ya es un libro de Kindle: se copia sin convertir (solo se ajustan sus datos para que el Kindle muestre la portada).",
                        true));
                    if (convertible && extension != ".azw3")
                    {
                        choices.Add(new FormatChoice(OutputFormat.Azw3, "AZW3", "Lo rehace en AZW3, el formato actual: útil si el MOBI se ve mal o no tiene índice.", false));
                    }
                }
                else if (convertible && target?.IsMtp == true)
                {
                    // Kindle de 2024 en adelante: por MTP no se puede poner la miniatura de la portada.
                    choices.Add(new FormatChoice(OutputFormat.Azw3Personal, "AZW3 como documento personal", Azw3PersonalMtpTip, true));
                    choices.Add(new FormatChoice(OutputFormat.Azw3, "AZW3", Azw3MtpTip, false));
                }
                else if (convertible)
                {
                    choices.Add(new FormatChoice(OutputFormat.Azw3, "AZW3", Azw3Tip, true));
                    choices.Add(new FormatChoice(OutputFormat.Azw3Personal, "AZW3 como documento personal", Azw3PersonalTip, false));
                }
                break;

            case ReaderKind.Kobo:
                if (convertible)
                {
                    choices.Add(new FormatChoice(OutputFormat.Kepub, "KEPUB", KepubTip, true));
                    choices.Add(new FormatChoice(isEpub ? OutputFormat.AsIs : OutputFormat.Epub, isEpub ? "EPUB tal cual" : "EPUB", EpubTip, false));
                }
                else if (isEpub) choices.Add(new FormatChoice(OutputFormat.AsIs, "EPUB tal cual", "Tiene DRM de Adobe: el Kobo lo abre si está autorizado con la misma cuenta.", true));
                break;

            case ReaderKind.PocketBook:
            {
                // PocketBook lee casi todo sin convertir: EPUB, FB2, MOBI y AZW3 (sin DRM), DOCX, TXT…
                var asIs = new FormatChoice(OutputFormat.AsIs, $"{pending.SourceFormat} tal cual", "PocketBook lo lee directamente, sin convertir.", true);
                if (isEpub || extension == ".fb2" || (isKindleFile && !pending.HasDrm))
                {
                    choices.Add(asIs);
                    if (convertible && !isEpub) choices.Add(new FormatChoice(OutputFormat.Epub, "EPUB", EpubTip, false));
                }
                else if (convertible)
                {
                    choices.Add(new FormatChoice(OutputFormat.Epub, "EPUB", EpubTip, true));
                    if (extension is ".docx" or ".txt") choices.Add(asIs with { Recommended = false, Tip = "PocketBook lo abre tal cual, pero sin índice ni el formato de libro." });
                }
                break;
            }

            case ReaderKind.Tolino:
            case ReaderKind.Other:
                if (isEpub) choices.Add(new FormatChoice(OutputFormat.AsIs, "EPUB tal cual", "Ya es EPUB: se copia sin convertir.", true));
                else if (convertible) choices.Add(new FormatChoice(OutputFormat.Epub, "EPUB", EpubTip, true));
                if (extension == ".txt") choices.Add(new FormatChoice(OutputFormat.AsIs, "TXT tal cual", "Texto sin formato: sin índice ni capítulos.", false));
                break;

            default:
                // Sin lector: convertir y guardar en el equipo.
                if (convertible)
                {
                    choices.Add(new FormatChoice(OutputFormat.Azw3, "AZW3 para Kindle", Azw3Tip, isEpub || !isKindleFile));
                    choices.Add(new FormatChoice(OutputFormat.Epub, "EPUB", EpubTip, isKindleFile));
                    choices.Add(new FormatChoice(OutputFormat.Kepub, "KEPUB para Kobo", KepubTip, false));
                    choices.Sort((a, b) => b.Recommended.CompareTo(a.Recommended));
                }
                break;
        }
        return choices;
    }

    // ---- Conversión y copia ----

    /// <summary>
    /// El resultado de preparar un libro: el archivo y su extensión, su identidad para los Kindle (ASIN y tipo) y la portada
    /// (para la miniatura del Kindle y para comprobarla al convertir).
    /// </summary>
    public sealed record Prepared(byte[] Data, string Extension, string? Asin, string? CdeType, byte[]? Cover);

    /// <summary>Convierte (o prepara) el libro en el formato elegido.</summary>
    public static Prepared Prepare(PendingBook pending, ReaderKind? kind, CancellationToken token)
    {
        var source = pending.SourcePath;
        var extension = Path.GetExtension(source).ToLowerInvariant();
        var format = pending.Selected?.Format ?? OutputFormat.AsIs;
        var title = pending.Title.Trim();
        var author = pending.Author.Trim();

        if (format == OutputFormat.AsIs && !(extension is ".epub" && pending.MetadataEdited && !pending.HasDrm))
        {
            var data = File.ReadAllBytes(source);
            // A un Kindle, con su identidad (ASIN y tipo) para que muestre la portada; a otros lectores, sin tocar.
            if (kind == ReaderKind.Kindle && IsKindleExtension(extension) && !pending.HasDrm && MobiPatcher.EnsureIdentity(data) is { } patched)
            {
                return new Prepared(patched.Data, extension == ".prc" ? ".mobi" : extension, patched.Asin, patched.CdeType, pending.CoverData);
            }
            if (IsKindleExtension(extension))
            {
                using var stream = new MemoryStream(data);
                var info = MobiReader.ReadInfo(stream, out _, withCover: false);
                return new Prepared(data, extension, info?.Asin, info?.CdeType, pending.CoverData);
            }
            return new Prepared(data, extension == ".kepub" ? ".kepub.epub" : extension, null, null, null);
        }

        token.ThrowIfCancellationRequested();
        var book = TakeAnalyzed(pending) ?? BookSources.Load(source, token);
        token.ThrowIfCancellationRequested();
        if (title.Length > 0) book.Metadata.Title = title;
        if (author.Length > 0 && author != book.Metadata.AuthorText)
        {
            book.Metadata.Authors.Clear();
            book.Metadata.Authors.AddRange(author.Split([" & ", ";"], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
            book.Metadata.AuthorSort = null;
        }
        book.Metadata.AuthorSort ??= SortName(book.Metadata.Authors.FirstOrDefault() ?? "");

        // Sin portada (o con una que no se puede leer, como un SVG o una imagen dañada), una sencilla con el título y el autor:
        // así no sale en blanco en la biblioteca.
        if (book.CoverImage is null || book.Get(book.CoverImage) is not { IsImage: true } coverResource || !BookImages.CanDecode(coverResource.Data))
        {
            var generated = BookImages.GenerateCover(book.Metadata.Title, book.Metadata.AuthorText);
            book.Add(new BookResource("images/overhaul-portada.jpg", "image/jpeg", generated));
            book.CoverImage = "images/overhaul-portada.jpg";
        }
        var cover = book.Get(book.CoverImage)!.Data;

        switch (format)
        {
            case OutputFormat.Epub or OutputFormat.Kepub or OutputFormat.AsIs:
                var kepub = format == OutputFormat.Kepub;
                return new Prepared(EpubWriter.Write(book, kepub, token), kepub ? ".kepub.epub" : ".epub", null, null, cover);
            default:
                var cdeType = format == OutputFormat.Azw3Personal ? "PDOC" : "EBOK";
                var asin = StableAsin(book, source);
                return new Prepared(Kf8Writer.Write(book, asin, cdeType, token), ".azw3", asin, cdeType, cover);
        }
    }

    // Lo convertido al analizarlo, si el archivo no ha cambiado desde entonces. Solo vale una vez: lo de abajo lo modifica
    // (título, autor, portada), y si el envío falla y se reintenta, se vuelve a leer del archivo.
    private static BookContent? TakeAnalyzed(PendingBook pending)
    {
        var book = pending.Analyzed;
        pending.Analyzed = null;
        return book is not null && File.GetLastWriteTimeUtc(pending.SourcePath) == pending.AnalyzedWriteTime ? book : null;
    }

    // El mismo libro da siempre el mismo identificador: si se vuelve a enviar, el Kindle lo trata como el mismo.
    private static string StableAsin(BookContent book, string source)
    {
        var key = book.Metadata.Identifier.Length > 0
            ? book.Metadata.Identifier
            : $"{book.Metadata.Title}|{book.Metadata.AuthorText}|{Path.GetFileName(source)}";
        return MobiPatcher.HashAsin(Encoding.UTF8.GetBytes(key));
    }

    /// <summary>Dónde va el libro en el lector: carpeta del autor y «Título - Autor».</summary>
    public static string Destination(EbookReader reader, PendingBook pending, string extension)
    {
        var firstAuthor = pending.Author.Split([" & ", ";"], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim() ?? "";
        var folder = Sanitize(pending.AuthorSort is { Length: > 0 } sort && pending.Author.Trim() == pending.OriginalAuthor ? sort : SortName(firstAuthor));
        var parts = new List<string>();
        if (reader.BooksFolder.Length > 0) parts.Add(reader.BooksFolder);
        if (folder.Length > 0) parts.Add(folder);
        parts.Add(FileName(pending) + extension);
        return string.Join('/', parts);
    }

    /// <summary>
    /// «Título - Autor» (sin extensión), válido como nombre de archivo. Sin título, el que se saca del nombre del archivo,
    /// con la misma regla que al analizarlo (ReaderLibrary.FromFileName: sin «.kepub.epub» ni el ASIN de Amazon).
    /// </summary>
    private static string FileName(PendingBook pending)
    {
        var title = Sanitize(pending.Title);
        if (title.Length == 0) title = Sanitize(ReaderLibrary.FromFileName(pending.FileName).Title);
        if (title.Length == 0) title = "Libro";
        var author = Sanitize(pending.Author);
        var name = author.Length > 0 ? $"{title} - {author}" : title;
        return name.Length > 120 ? name[..120].TrimEnd() : name;
    }

    /// <summary>Lo convierte y lo copia al lector (con su miniatura de portada, en los Kindle). Devuelve dónde ha quedado.</summary>
    public static string SendToReader(PendingBook pending, EbookReader reader, TaskContext context, int index, int total)
    {
        var step = 100.0 / total;
        var start = step * index;
        context.Report($"Preparando «{pending.Title}» ({index + 1} de {total})…", start);
        var prepared = Prepare(pending, reader.Kind, context.Token);
        context.Token.ThrowIfCancellationRequested();

        reader.RefreshSpace();
        if (reader.Free > 0 && prepared.Data.Length + 5_000_000 > reader.Free)
        {
            throw new IOException($"No cabe: el lector tiene {ByteSize.FileSize(reader.Free)} libres y el libro ocupa {ByteSize.FileSize(prepared.Data.Length)}. " +
                                  "Libera espacio (en «Ver qué ocupa más»).");
        }
        var destination = Destination(reader, pending, prepared.Extension);
        context.Report($"Copiando «{pending.Title}» al {reader.Name} ({index + 1} de {total})…", start + step / 2);
        reader.Write(destination, prepared.Data, p => context.Report($"Copiando «{pending.Title}» al {reader.Name} ({index + 1} de {total})…", start + step / 2 + step / 2 * p),
            context.Token);

        // Kindle con unidad: la portada que enseña es una miniatura aparte (si falta, saca la genérica de Amazon).
        if (reader.CanWriteThumbnails && prepared.Asin is not null && prepared.Cover is not null)
        {
            // Si la portada no se puede leer, el libro ya está copiado: se avisa sin darlo por fallido.
            try { ReaderLibrary.WriteKindleThumbnail(reader, prepared.Asin, prepared.CdeType ?? "EBOK", prepared.Cover); }
            catch (Exception ex) when (BookImages.IsUnreadable(ex))
            {
                Log.Warning($"No se ha podido poner la portada de «{pending.Title}» en el Kindle: {ex.Message}");
            }
        }
        Log.Success($"«{pending.Title}» copiado al {reader.Name} como {destination}.");
        return destination;
    }

    /// <summary>Lo convierte y lo guarda en una carpeta del equipo. Devuelve la ruta.</summary>
    public static string SaveToFolder(PendingBook pending, string folder, TaskContext context, int index, int total)
    {
        context.Report($"Convirtiendo «{pending.Title}» ({index + 1} de {total})…", 100.0 * index / total);
        var prepared = Prepare(pending, null, context.Token);
        // Nunca se sobrescribe nada (ni el original, si está en la misma carpeta): «Título - Autor (2).epub», como Windows.
        var name = FileName(pending);
        var path = Path.Combine(folder, name + prepared.Extension);
        for (var n = 2; File.Exists(path) || Directory.Exists(path); n++) path = Path.Combine(folder, $"{name} ({n}){prepared.Extension}");
        using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write)) output.Write(prepared.Data);
        Log.Success($"«{pending.Title}» guardado en {path}.");
        return path;
    }


    // ---- Nombres ----

    /// <summary>
    /// «Brandon Sanderson» → «Sanderson, Brandon»; con tres palabras o más, dos apellidos («Luis García Pérez» →
    /// «García Pérez, Luis»), salvo que la penúltima sea una inicial («George R. R. Martin»). Lo que ya tiene coma se deja.
    /// </summary>
    public static string SortName(string name)
    {
        name = name.Trim();
        if (name.Length == 0 || name.Contains(',')) return name;
        var parts = name.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2) return name;
        var surnames = parts.Length >= 3 && !parts[^2].EndsWith('.') && parts[^2].Length > 1 ? 2 : 1;
        return $"{string.Join(' ', parts[^surnames..])}, {string.Join(' ', parts[..^surnames])}";
    }

    /// <summary>Un nombre válido para archivo o carpeta (en FAT32, exFAT y MTP).</summary>
    public static string Sanitize(string text)
    {
        var invalid = Path.GetInvalidFileNameChars().Concat(['<', '>', ':', '"', '/', '\\', '|', '?', '*']).ToHashSet();
        var clean = new StringBuilder();
        foreach (var c in text.Trim())
        {
            if (char.IsControl(c)) continue;
            clean.Append(c == ':' ? '-' : invalid.Contains(c) ? '_' : c);
        }
        var result = clean.ToString().Trim().TrimEnd('.').Trim();
        return result.Length > 100 ? result[..100].Trim() : result;
    }
}
