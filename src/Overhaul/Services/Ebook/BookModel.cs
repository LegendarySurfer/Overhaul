namespace Overhaul.Services.Ebook;

/// <summary>Los datos de un libro: título, autores, idioma…</summary>
public sealed class BookMetadata
{
    public string Title { get; set; } = "";
    public List<string> Authors { get; } = [];

    /// <summary>El primer autor en forma «Apellidos, Nombre», si el libro lo trae.</summary>
    public string? AuthorSort { get; set; }

    public string Language { get; set; } = "";
    public string Publisher { get; set; } = "";
    public string Description { get; set; } = "";
    public List<string> Subjects { get; } = [];
    public string Date { get; set; } = "";
    public string Isbn { get; set; } = "";

    /// <summary>Identificador propio del libro (el de su OPF), si lo tiene.</summary>
    public string Identifier { get; set; } = "";

    public string AuthorText => Authors.Count == 0 ? "" : string.Join(" & ", Authors);
}

/// <summary>Un archivo del libro (capítulo, hoja de estilos, imagen o fuente). La ruta es la de dentro del libro.</summary>
public sealed class BookResource(string path, string mediaType, byte[] data)
{
    public string Path { get; } = path;
    public string MediaType { get; set; } = mediaType;
    public byte[] Data { get; set; } = data;

    public bool IsHtml => MediaType is "application/xhtml+xml" or "text/html";
    public bool IsImage => MediaType.StartsWith("image/", StringComparison.Ordinal);

    public bool IsFont => MediaType.Contains("font", StringComparison.Ordinal) || MediaType.Contains("opentype", StringComparison.Ordinal) ||
                          System.IO.Path.GetExtension(Path).ToLowerInvariant() is ".ttf" or ".otf" or ".woff" or ".woff2";
}

/// <summary>Una entrada del índice. Href es «capitulo.xhtml» o «capitulo.xhtml#seccion», con la ruta de dentro del libro.</summary>
public sealed class TocEntry(string title, string href)
{
    public string Title { get; set; } = title;
    public string Href { get; set; } = href;
    public List<TocEntry> Children { get; } = [];
}

/// <summary>Un punto de referencia del libro (portada, índice, comienzo del texto…). Type usa los nombres de la guía de EPUB 2.</summary>
public sealed record Landmark(string Type, string Title, string Href);

/// <summary>
/// Un libro listo para convertir: sus archivos, el orden de lectura (Spine), el índice y la portada. Lo llenan los
/// lectores de EPUB, TXT, HTML y DOCX, y lo usan los escritores de AZW3 y EPUB.
/// </summary>
public sealed class BookContent
{
    public BookMetadata Metadata { get; } = new();

    /// <summary>Los archivos del libro por su ruta (sin distinguir mayúsculas, como en los lectores).</summary>
    public Dictionary<string, BookResource> Resources { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Los capítulos en orden de lectura.</summary>
    public List<string> Spine { get; } = [];

    public List<TocEntry> Toc { get; } = [];
    public List<Landmark> Landmarks { get; } = [];

    /// <summary>La imagen de portada, si tiene.</summary>
    public string? CoverImage { get; set; }

    /// <summary>El capítulo que solo muestra la portada, si tiene.</summary>
    public string? CoverPage { get; set; }

    public bool RightToLeft { get; set; }

    public BookResource? Get(string path) => Resources.GetValueOrDefault(path);

    public void Add(BookResource resource) => Resources[resource.Path] = resource;
}

/// <summary>Un libro que no se puede convertir (dañado, con DRM…). El mensaje se muestra tal cual.</summary>
public sealed class BookFormatException(string message) : Exception(message);

/// <summary>Rutas dentro de un libro: relativas a un archivo, sin «..», con «/».</summary>
public static class BookPath
{
    /// <summary>Resuelve un enlace («../img/a.jpg#x») desde un archivo («OEBPS/text/c1.xhtml»). Devuelve la ruta y el fragmento.</summary>
    public static (string Path, string? Fragment) Resolve(string fromFile, string href)
    {
        var fragment = (string?)null;
        var hash = href.IndexOf('#');
        if (hash >= 0)
        {
            fragment = href[(hash + 1)..];
            href = href[..hash];
        }
        var query = href.IndexOf('?');
        if (query >= 0) href = href[..query];
        href = Unescape(href.Trim());
        if (href.Length == 0) return (fromFile, fragment);
        var folder = Folder(fromFile);
        return (Normalize(href.StartsWith('/') ? href[1..] : folder.Length == 0 ? href : folder + "/" + href), fragment);
    }

    public static string Folder(string path)
    {
        var slash = path.LastIndexOf('/');
        return slash < 0 ? "" : path[..slash];
    }

    public static string Normalize(string path)
    {
        var parts = new List<string>();
        foreach (var part in path.Replace('\\', '/').Split('/'))
        {
            if (part is "" or ".") continue;
            if (part == "..")
            {
                if (parts.Count > 0) parts.RemoveAt(parts.Count - 1);
                continue;
            }
            parts.Add(part);
        }
        return string.Join('/', parts);
    }

    /// <summary>La ruta de «to» vista desde el archivo «from» (para escribir enlaces relativos).</summary>
    public static string Relative(string from, string to)
    {
        var fromParts = Folder(from).Split('/', StringSplitOptions.RemoveEmptyEntries);
        var toParts = to.Split('/');
        var common = 0;
        while (common < fromParts.Length && common < toParts.Length - 1 &&
               string.Equals(fromParts[common], toParts[common], StringComparison.OrdinalIgnoreCase)) common++;
        var up = string.Concat(Enumerable.Repeat("../", fromParts.Length - common));
        return up + string.Join('/', toParts.Skip(common));
    }

    public static bool IsExternal(string href) =>
        href.Contains("://", StringComparison.Ordinal) || href.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase) ||
        href.StartsWith("tel:", StringComparison.OrdinalIgnoreCase) || href.StartsWith("data:", StringComparison.OrdinalIgnoreCase) ||
        href.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase);

    public static bool IsData(string href) => href.StartsWith("data:", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Lo que lleva dentro un «data:» («data:image/png;base64,…»: las imágenes metidas en el propio HTML o CSS). Null si
    /// no es uno o está mal.
    /// </summary>
    public static byte[]? DataContent(string href)
    {
        var comma = href.IndexOf(',');
        if (!IsData(href) || comma < 0) return null;
        var payload = Unescape(href[(comma + 1)..]);
        try
        {
            return href[..comma].EndsWith(";base64", StringComparison.OrdinalIgnoreCase)
                ? Convert.FromBase64String(payload.Trim())
                : System.Text.Encoding.UTF8.GetBytes(payload);
        }
        catch (FormatException) { return null; }
    }

    private static string Unescape(string href)
    {
        try { return Uri.UnescapeDataString(href); }
        catch (UriFormatException) { return href; }
    }

    /// <summary>El tipo de un archivo por su extensión, para los que no lo declaran.</summary>
    public static string MediaTypeOf(string path) => System.IO.Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".xhtml" or ".xht" => "application/xhtml+xml",
        ".html" or ".htm" => "text/html",
        ".css" => "text/css",
        ".jpg" or ".jpeg" or ".jpe" => "image/jpeg",
        ".png" => "image/png",
        ".gif" => "image/gif",
        ".bmp" => "image/bmp",
        ".webp" => "image/webp",
        ".tif" or ".tiff" => "image/tiff",
        ".svg" => "image/svg+xml",
        ".ttf" => "font/ttf",
        ".otf" => "font/otf",
        ".woff" => "font/woff",
        ".woff2" => "font/woff2",
        ".ncx" => "application/x-dtbncx+xml",
        ".opf" => "application/oebps-package+xml",
        ".js" => "text/javascript",
        _ => "application/octet-stream",
    };
}

/// <summary>Texto de los libros.</summary>
internal static class BookText
{
    /// <summary>Junta en un solo espacio los espacios, tabuladores y saltos de línea seguidos, y quita los de los extremos.</summary>
    public static string Collapse(string? text) => string.Join(' ', (text ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
}

/// <summary>Los libros que son zips (EPUB, Word, CBZ).</summary>
internal static class BookZip
{
    /// <summary>Lo que hay en una entrada del zip, o null si ocupa más de maxLength (un zip dañado o hecho para llenar la memoria).</summary>
    public static byte[]? Read(System.IO.Compression.ZipArchiveEntry entry, long maxLength = long.MaxValue)
    {
        if (entry.Length > maxLength) return null;
        using var stream = entry.Open();
        using var buffer = new System.IO.MemoryStream();
        stream.CopyTo(buffer);
        return buffer.ToArray();
    }
}
