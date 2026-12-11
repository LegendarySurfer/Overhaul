using System.IO;
using Overhaul.Services.Usb;

namespace Overhaul.Services.Ebook;

public enum ReaderKind { Kindle, Kobo, PocketBook, Tolino, Other }

/// <summary>Un archivo del lector. Path es relativo a la raíz del lector, con «/».</summary>
public sealed record ReaderFile(string Path, long Size, DateTime Modified, string? MtpId = null)
{
    public string Name => System.IO.Path.GetFileName(Path);

    /// <summary>Lo que distingue a un archivo de otro: por MTP, su id (puede haber dos con el mismo nombre); si no, la ruta.</summary>
    public string Key => MtpId is { } id ? "mtp:" + id : Path.ToUpperInvariant();
}

/// <summary>
/// Un lector de libros conectado: por USB como una unidad más (Kindle hasta 2023, Kobo, PocketBook, Tolino…) o por MTP
/// (Kindle desde 2024 y algunos otros). Da igual cuál: se listan, leen, escriben y borran archivos igual.
/// </summary>
public abstract class EbookReader
{
    public required string Key { get; init; }
    public required ReaderKind Kind { get; init; }
    public required string Name { get; init; }
    public string Software { get; init; } = "";
    public long Capacity { get; protected set; }
    public long Free { get; protected set; }

    /// <summary>La carpeta de los libros («documents» en los Kindle; vacía es la raíz).</summary>
    public required string BooksFolder { get; init; }

    /// <summary>El disco USB del lector (para expulsarlo), si es una unidad.</summary>
    public UsbDisk? Disk { get; init; }

    /// <summary>El número de serie del aparato (en los Kindle dice qué modelo es).</summary>
    public string SerialNumber { get; init; } = "";

    public abstract bool IsMtp { get; }

    public ReaderTarget Target => new(Kind, IsMtp);

    /// <summary>Solo los Kindle con unidad dejan escribir en system\thumbnails, de donde salen las portadas.</summary>
    public bool CanWriteThumbnails => Kind == ReaderKind.Kindle && !IsMtp;

    /// <summary>Los libros: todos los archivos de la carpeta de libros (y sus subcarpetas) que son libros.</summary>
    public abstract List<ReaderFile> ListBooks();

    /// <summary>Todos los archivos del lector, también los del sistema (para ver qué ocupa más). Avisa cada pocos cientos.</summary>
    public abstract List<ReaderFile> ListAll(Action<int>? progress, CancellationToken token);

    /// <summary>Los archivos de una carpeta, sin entrar en sus subcarpetas («» es la raíz).</summary>
    public abstract List<ReaderFile> ListFolder(string folder);

    public abstract bool Exists(string path);
    public abstract byte[] Read(ReaderFile file);
    public abstract byte[]? ReadFile(string path);

    public void Write(string path, byte[] data, Action<double>? progress = null, CancellationToken token = default)
    {
        using var source = new MemoryStream(data, writable: false);
        WriteFrom(path, source, data.Length, progress, token);
    }

    /// <summary>
    /// Escribe un archivo leyendo de un flujo: para los grandes (una actualización del Kindle pasa de 500 MB). Si se cancela
    /// a medias, no queda nada escrito.
    /// </summary>
    public abstract void WriteFrom(string path, Stream source, long length, Action<double>? progress = null, CancellationToken token = default);

    /// <summary>Borra un archivo o una carpeta entera. No pasa nada si no existe.</summary>
    public abstract void Delete(string path);

    /// <summary>Borra un archivo ya listado (por MTP puede haber dos con el mismo nombre: se borra justo ese).</summary>
    public virtual void Delete(ReaderFile file) => Delete(file.Path);

    /// <summary>Borra una carpeta solo si está vacía (sin archivos ni carpetas dentro). No pasa nada si no existe.</summary>
    public abstract void DeleteFolderIfEmpty(string folder);

    /// <summary>Si el lector sigue conectado (para no seguir intentándolo cuando se ha desenchufado).</summary>
    public abstract bool IsConnected();

    public abstract void RefreshSpace();

    /// <summary>Para elegir entre varios lectores: «Kindle (F:)» o «Kindle (MTP)».</summary>
    public string DisplayName => this is DriveReader drive ? $"{Name} ({drive.Root.TrimEnd('\\')})" : $"{Name} (MTP)";

    public string FreeText => $"{ByteSize.Capacity(Free)} libres de {ByteSize.Capacity(Capacity)}";

    // ---- Qué es un libro ----

    private static readonly string[] BookExtensions =
    [
        ".azw3", ".azw", ".mobi", ".prc", ".kfx", ".azw8", ".azw4", ".azw1", ".tpz", ".pdf", ".epub", ".txt", ".fb2", ".cbz", ".cbr",
        ".djvu", ".rtf", ".doc", ".docx", ".html", ".htm",
    ];

    // Carpetas del sistema de cada lector y las de notas de Kindle (.sdr), que nunca tienen libros.
    private static readonly string[] SkippedFolders =
    [
        "system", ".kobo", ".kobo-images", ".adobe-digital-editions", "dictionaries", "System Volume Information", "$RECYCLE.BIN",
        ".Trashes", ".Spotlight-V100", ".fseventsd", "fonts", "screenshots", "audible", "voice", ".active_content_sandbox", ".hidden",
        "amazon-cover-bug", "Digital Editions", "LOST.DIR", ".thumbnails", "Android", "dict", "Dictionary",
    ];

    public static bool IsBook(string name) =>
        BookExtensions.Any(e => name.EndsWith(e, StringComparison.OrdinalIgnoreCase)) &&
        !name.Equals("My Clippings.txt", StringComparison.OrdinalIgnoreCase) && !name.StartsWith("._", StringComparison.Ordinal);

    public static bool IsSkippedFolder(string name) =>
        name.EndsWith(".sdr", StringComparison.OrdinalIgnoreCase) || name.StartsWith('.') ||
        SkippedFolders.Contains(name, StringComparer.OrdinalIgnoreCase);
}

/// <summary>Un lector que aparece como unidad (F:\…).</summary>
public sealed class DriveReader : EbookReader
{
    public required string Root { get; init; }

    public override bool IsMtp => false;

    private string Full(string path) => Path.Combine(Root, path.Replace('/', '\\'));

    public override List<ReaderFile> ListBooks()
    {
        var result = new List<ReaderFile>();
        if (!Directory.Exists(Root)) throw new DirectoryNotFoundException($"El lector ya no está en {Root.TrimEnd('\\')}");
        var start = Full(BooksFolder);
        if (!Directory.Exists(start)) return result;
        var pending = new Stack<string>([start]);
        while (pending.Count > 0)
        {
            var folder = pending.Pop();
            try
            {
                foreach (var file in Directory.EnumerateFiles(folder))
                {
                    var name = Path.GetFileName(file);
                    if (!IsBook(name)) continue;
                    var info = new FileInfo(file);
                    result.Add(new ReaderFile(Path.GetRelativePath(Root, file).Replace('\\', '/'), info.Length, info.LastWriteTime));
                }
                foreach (var sub in Directory.EnumerateDirectories(folder))
                {
                    if (!IsSkippedFolder(Path.GetFileName(sub))) pending.Push(sub);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return result;
    }

    public override List<ReaderFile> ListAll(Action<int>? progress, CancellationToken token)
    {
        var result = new List<ReaderFile>();
        var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = 0 };
        foreach (var info in new DirectoryInfo(Root).EnumerateFiles("*", options))
        {
            token.ThrowIfCancellationRequested();
            var path = Path.GetRelativePath(Root, info.FullName).Replace('\\', '/');
            if (path.StartsWith("System Volume Information/", StringComparison.OrdinalIgnoreCase)) continue;
            result.Add(new ReaderFile(path, info.Length, info.LastWriteTime));
            if (result.Count % 250 == 0) progress?.Invoke(result.Count);
        }
        return result;
    }

    public override List<ReaderFile> ListFolder(string folder)
    {
        var full = Full(folder);
        if (!Directory.Exists(full)) return [];
        return new DirectoryInfo(full).EnumerateFiles()
            .Select(f => new ReaderFile(Path.GetRelativePath(Root, f.FullName).Replace('\\', '/'), f.Length, f.LastWriteTime))
            .ToList();
    }

    public override bool Exists(string path) => File.Exists(Full(path)) || Directory.Exists(Full(path));

    public override byte[] Read(ReaderFile file) => File.ReadAllBytes(Full(file.Path));

    public FileStream OpenRead(ReaderFile file) => File.OpenRead(Full(file.Path));

    public override byte[]? ReadFile(string path) => File.Exists(Full(path)) ? File.ReadAllBytes(Full(path)) : null;

    public override void WriteFrom(string path, Stream source, long length, Action<double>? progress = null, CancellationToken token = default)
    {
        var target = Full(path);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        // Primero a un temporal y luego se renombra: si se desconecta o se cancela a medias, no queda un archivo roto con su nombre.
        var temporary = target + ".overhaul-tmp";
        try
        {
            using (var output = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, FileOptions.WriteThrough))
            {
                var buffer = new byte[1 << 20];
                long done = 0;
                int read;
                while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
                {
                    token.ThrowIfCancellationRequested();
                    output.Write(buffer, 0, read);
                    done += read;
                    progress?.Invoke(length > 0 ? (double)done / length : 1);
                }
                if (done != length) throw new IOException($"Se esperaban {length} bytes y se han leído {done}.");
            }
            File.Move(temporary, target, overwrite: true);
        }
        catch
        {
            try { File.Delete(temporary); } catch (Exception) { /* Si se ha desconectado, no se puede. */ }
            throw;
        }
    }

    public override void Delete(string path)
    {
        var full = Full(path);
        if (File.Exists(full)) File.Delete(full);
        else if (Directory.Exists(full)) Directory.Delete(full, recursive: true);
    }

    public override void DeleteFolderIfEmpty(string folder)
    {
        var full = Full(folder);
        if (Directory.Exists(full) && !Directory.EnumerateFileSystemEntries(full).Any()) Directory.Delete(full);
    }

    public override bool IsConnected() => Directory.Exists(Root);

    public override void RefreshSpace()
    {
        try
        {
            var drive = new DriveInfo(Root);
            Capacity = drive.TotalSize;
            Free = drive.AvailableFreeSpace;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}

/// <summary>Un lector MTP (sin letra de unidad).</summary>
public sealed class MtpReader : EbookReader
{
    public required string PnpId { get; init; }

    /// <summary>El almacenamiento donde están los libros («Internal Storage» en los Kindle).</summary>
    public required string Storage { get; init; }

    public override bool IsMtp => true;

    private string Full(string path) => path.Length == 0 ? Storage : $"{Storage}/{path}";

    public override List<ReaderFile> ListBooks()
    {
        var result = new List<ReaderFile>();
        using var session = Mtp.Open(PnpId);
        var start = session.Find(Full(BooksFolder));
        if (start is null) return result;
        var pending = new Stack<(string Id, string Path)>([(start.Id, BooksFolder)]);
        while (pending.Count > 0)
        {
            var (id, path) = pending.Pop();
            foreach (var item in session.List(id))
            {
                var itemPath = path.Length == 0 ? item.Name : $"{path}/{item.Name}";
                if (item.IsFolder)
                {
                    if (!IsSkippedFolder(item.Name)) pending.Push((item.Id, itemPath));
                }
                else if (IsBook(item.Name)) result.Add(new ReaderFile(itemPath, item.Size, item.Modified, item.Id));
            }
        }
        return result;
    }

    public override List<ReaderFile> ListAll(Action<int>? progress, CancellationToken token)
    {
        var result = new List<ReaderFile>();
        using var session = Mtp.Open(PnpId);
        var start = session.Find(Storage);
        if (start is null) return result;
        var pending = new Stack<(string Id, string Path)>([(start.Id, "")]);
        var count = 0;
        while (pending.Count > 0)
        {
            token.ThrowIfCancellationRequested();
            var (id, path) = pending.Pop();
            foreach (var item in session.List(id))
            {
                var itemPath = path.Length == 0 ? item.Name : $"{path}/{item.Name}";
                if (item.IsFolder) pending.Push((item.Id, itemPath));
                else result.Add(new ReaderFile(itemPath, item.Size, item.Modified, item.Id));
                if (++count % 100 == 0) progress?.Invoke(result.Count);
            }
        }
        return result;
    }

    public override List<ReaderFile> ListFolder(string folder)
    {
        using var session = Mtp.Open(PnpId);
        if (session.Find(Full(folder)) is not { IsFolder: true } start) return [];
        return session.List(start.Id).Where(o => !o.IsFolder)
            .Select(o => new ReaderFile(folder.Length == 0 ? o.Name : $"{folder}/{o.Name}", o.Size, o.Modified, o.Id))
            .ToList();
    }

    public override bool Exists(string path)
    {
        using var session = Mtp.Open(PnpId);
        return session.Find(Full(path)) is not null;
    }

    public override byte[] Read(ReaderFile file)
    {
        using var session = Mtp.Open(PnpId);
        var id = file.MtpId ?? session.Find(Full(file.Path))?.Id ?? throw new FileNotFoundException(file.Path);
        return session.Read(id);
    }

    public override byte[]? ReadFile(string path)
    {
        using var session = Mtp.Open(PnpId);
        return session.Find(Full(path)) is { IsFolder: false } item ? session.Read(item.Id) : null;
    }

    public override void WriteFrom(string path, Stream source, long length, Action<double>? progress = null, CancellationToken token = default)
    {
        using var session = Mtp.Open(PnpId);
        var parts = Full(path).Split('/');
        var parent = session.Find(parts[0])?.Id ?? throw new IOException($"No se encuentra {parts[0]} en el lector.");
        foreach (var folder in parts[1..^1]) parent = session.EnsureFolder(parent, folder);
        session.Write(parent, parts[^1], source, length, progress, token);
    }

    public override void Delete(string path)
    {
        using var session = Mtp.Open(PnpId);
        if (session.Find(Full(path)) is { } item) session.Delete(item.Id);
    }

    public override void DeleteFolderIfEmpty(string folder)
    {
        using var session = Mtp.Open(PnpId);
        if (session.Find(Full(folder)) is { IsFolder: true } item && session.List(item.Id).Count == 0) session.Delete(item.Id);
    }

    public override void Delete(ReaderFile file)
    {
        if (file.MtpId is null)
        {
            Delete(file.Path);
            return;
        }
        using var session = Mtp.Open(PnpId);
        session.Delete(file.MtpId);
    }

    public override bool IsConnected()
    {
        try { return Mtp.Devices().Any(d => d.PnpId == PnpId); }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidCastException or UnauthorizedAccessException)
        {
            return true; // Si no se puede saber, se da por conectado: el siguiente intento lo dirá.
        }
    }

    public override void RefreshSpace()
    {
        try
        {
            using var session = Mtp.Open(PnpId);
            if (session.Find(Storage) is { } storage) (Capacity, Free) = session.StorageSpace(storage.Id);
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or IOException or UnauthorizedAccessException) { }
    }
}

/// <summary>Busca los lectores conectados.</summary>
public static class EbookReaders
{
    // Nombres que delatan un lector en el nombre del disco, su etiqueta o el aparato MTP.
    private static readonly (string Text, ReaderKind Kind, string Name)[] Brands =
    [
        ("kindle", ReaderKind.Kindle, "Kindle"),
        ("kobo", ReaderKind.Kobo, "Kobo"),
        ("pocketbook", ReaderKind.PocketBook, "PocketBook"),
        ("tolino", ReaderKind.Tolino, "Tolino"),
        ("nook", ReaderKind.Other, "Nook"),
        ("boox", ReaderKind.Other, "BOOX"),
        ("onyx", ReaderKind.Other, "Onyx BOOX"),
        ("inkbook", ReaderKind.Other, "inkBOOK"),
        ("vivlio", ReaderKind.Other, "Vivlio"),
        ("cybook", ReaderKind.Other, "Cybook"),
        ("bookeen", ReaderKind.Other, "Bookeen"),
        ("sony reader", ReaderKind.Other, "Sony Reader"),
        ("ereader", ReaderKind.Other, "Lector de libros"),
        ("e-reader", ReaderKind.Other, "Lector de libros"),
        ("energy", ReaderKind.Other, "Energy eReader"),
        ("woxter", ReaderKind.Other, "Woxter"),
        ("meebook", ReaderKind.Other, "Meebook"),
        ("hisense", ReaderKind.Other, "Lector de libros"),
    ];

    public static List<EbookReader> Detect()
    {
        var readers = new List<EbookReader>();
        var seenLetters = new HashSet<char>();
        foreach (var disk in UsbDisks.Detect())
        {
            foreach (var partition in disk.Partitions)
            {
                if (partition.Letter is not { } letter) continue;
                var reader = FromDrive($"{letter}:\\", disk, partition);
                if (reader is null) continue;
#if DEBUG
                // Con OVERHAUL_EBOOK_MTP=1, un Kindle antiguo se ve solo por MTP, como uno de 2024 (ver FromMtp).
                if (reader.Kind == ReaderKind.Kindle && Environment.GetEnvironmentVariable("OVERHAUL_EBOOK_MTP") == "1") continue;
#endif
                seenLetters.Add(letter);
                reader.RefreshSpace();
                readers.Add(reader);
            }
        }

        List<MtpDeviceInfo> devices;
        try { devices = Mtp.Devices(); }
        catch (Exception ex) when (IsMtpError(ex))
        {
            Log.Debug($"No se han podido buscar aparatos MTP: {ex.Message}");
            return readers;
        }
        // Cada aparato por separado: uno que no se deja abrir (bloqueado, en «solo carga»…) no deja sin ver a los demás.
        foreach (var device in devices)
        {
            try
            {
                if (FromMtp(device) is not { } reader) continue;
                reader.RefreshSpace();
                readers.Add(reader);
            }
            catch (Exception ex) when (IsMtpError(ex))
            {
                Log.Debug($"No se ha podido abrir el aparato MTP «{device.FriendlyName}»: {ex.Message}");
            }
        }
        return readers;
    }

    // Lo que puede dar un aparato MTP que no responde, está bloqueado o se ha desconectado (E_ACCESSDENIED llega como
    // UnauthorizedAccessException, E_INVALIDARG como ArgumentException y «no encontrado» como FileNotFoundException).
    private static bool IsMtpError(Exception ex) =>
        ex is System.Runtime.InteropServices.COMException or InvalidCastException or UnauthorizedAccessException or IOException or ArgumentException;

    private static EbookReader? FromDrive(string root, UsbDisk disk, UsbPartition partition)
    {
        bool Has(string path) => Directory.Exists(Path.Combine(root, path)) || File.Exists(Path.Combine(root, path));
        var names = $"{disk.Name} {partition.Label}".ToLowerInvariant();

        // Kindle: carpetas documents y system (con su versión)
        if (Has("documents") && (Has(@"system\version.txt") || names.Contains("kindle")))
        {
            return new DriveReader
            {
                Key = root, Root = root, Kind = ReaderKind.Kindle, Name = "Kindle", Disk = disk, BooksFolder = "documents", SerialNumber = disk.SerialNumber.Trim(),
                Software = KindleVersion(ReadText(Path.Combine(root, @"system\version.txt"))),
            };
        }
        // Kobo: carpeta .kobo
        if (Has(".kobo"))
        {
            var version = ReadText(Path.Combine(root, @".kobo\version")).Split(',');
            return new DriveReader
            {
                Key = root, Root = root, Kind = ReaderKind.Kobo, Name = "Kobo", Disk = disk, BooksFolder = "",
                Software = version.Length > 2 ? version[2].Trim() : "",
            };
        }
        foreach (var (text, kind, name) in Brands)
        {
            if (!names.Contains(text)) continue;
            return new DriveReader
            {
                Key = root, Root = root, Kind = kind, Name = name, Disk = disk,
                BooksFolder = Has("Books") ? "Books" : Has("books") ? "books" : "",
            };
        }
        return null;
    }

    private static EbookReader? FromMtp(MtpDeviceInfo device)
    {
        // Los discos USB también salen como aparatos WPD («wpdbusenum»): esos ya se han visto como unidad.
        var isUsbMass = device.PnpId.Contains("wpdbusenum", StringComparison.OrdinalIgnoreCase);
#if DEBUG
        // Para probar el camino MTP con un Kindle antiguo: OVERHAUL_EBOOK_MTP=1 lo trata también como aparato MTP.
        if (isUsbMass && Environment.GetEnvironmentVariable("OVERHAUL_EBOOK_MTP") == "1" &&
            device.FriendlyName.Contains("Kindle", StringComparison.OrdinalIgnoreCase)) isUsbMass = false;
#endif
        if (isUsbMass) return null;

        var names = $"{device.FriendlyName} {device.Manufacturer} {device.Description}".ToLowerInvariant();
        var brand = Brands.FirstOrDefault(b => names.Contains(b.Text));
        // Si solo dice «Amazon», puede ser una tablet Fire: es un Kindle solo si tiene sus carpetas (abajo).
        var onlyAmazon = brand.Text is null && names.Contains("amazon");
        if (onlyAmazon) brand = Brands.First(b => b.Kind == ReaderKind.Kindle);
        if (brand.Text is null) return null;

        using var session = Mtp.Open(device.PnpId);
        var storages = session.List("DEVICE");
        var storage = storages.FirstOrDefault(s => s.Name.Contains("Internal", StringComparison.OrdinalIgnoreCase)) ?? storages.FirstOrDefault();
        if (storage is null) return null;
        if (onlyAmazon && (session.Find($"{storage.Name}/documents") is not { IsFolder: true } ||
                           session.Find($"{storage.Name}/system/version.txt") is not { IsFolder: false }))
        {
            return null;
        }
        var books = brand.Kind == ReaderKind.Kindle ? "documents"
            : session.List(storage.Id).FirstOrDefault(o => o.IsFolder && o.Name.Equals("Books", StringComparison.OrdinalIgnoreCase))?.Name ?? "";
        var software = "";
        var serial = "";
        if (brand.Kind == ReaderKind.Kindle)
        {
            if (session.Find($"{storage.Name}/system/version.txt") is { } version)
            {
                software = KindleVersion(System.Text.Encoding.UTF8.GetString(session.Read(version.Id)));
            }
            serial = KindleModels.FindSerial(session.SerialNumber()) ?? KindleModels.FindSerial(device.PnpId) ?? "";
        }
        return new MtpReader
        {
            Key = device.PnpId, PnpId = device.PnpId, Storage = storage.Name, Kind = brand.Kind,
            Name = brand.Kind == ReaderKind.Kindle ? "Kindle" : device.FriendlyName.Length > 0 ? device.FriendlyName : brand.Name,
            BooksFolder = books, Software = software, SerialNumber = serial,
        };
    }

    // «Kindle 5.18.1.1.1 (476967 023)» → «5.18.1.1.1»
    private static string KindleVersion(string text)
    {
        var parts = text.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length > 1 && char.IsDigit(parts[1][0]) ? parts[1] : "";
    }

    private static string ReadText(string path)
    {
        try { return File.Exists(path) ? File.ReadAllText(path) : ""; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return ""; }
    }
}
