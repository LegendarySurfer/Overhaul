using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Overhaul.Services.Ebook;

/// <summary>Abre cualquier documento que se pueda convertir y lo deja como libro (BookContent).</summary>
public static partial class BookSources
{
    /// <summary>Lo que se puede añadir al lector (convertido o tal cual).</summary>
    public static readonly string[] Extensions =
        [".epub", ".kepub", ".azw3", ".mobi", ".azw", ".prc", ".pdf", ".docx", ".txt", ".md", ".html", ".htm", ".xhtml", ".fb2", ".cbz"];

    public static bool IsSupported(string path)
    {
        var name = Path.GetFileName(path).ToLowerInvariant();
        return Extensions.Any(e => name.EndsWith(e, StringComparison.Ordinal));
    }

    /// <summary>Los que se pueden convertir (leer como libro y volver a escribir en otro formato).</summary>
    public static bool IsConvertible(string path) =>
        Path.GetExtension(path).ToLowerInvariant() is not (".pdf" or ".cbz");

    public static BookContent Load(string path, CancellationToken token = default)
    {
        var extension = Path.GetExtension(path).ToLowerInvariant();
        var book = extension switch
        {
            ".epub" or ".kepub" => EpubReader.Read(path),
            ".azw3" or ".mobi" or ".azw" or ".prc" => KindleToBook.Read(path, token),
            ".docx" => DocxReader.Read(path, token),
            ".fb2" => Fb2Reader.Read(path),
            ".html" or ".htm" or ".xhtml" => FromHtml(path),
            ".txt" or ".md" => FromText(path),
            _ => throw new BookFormatException($"No se pueden convertir archivos {extension}."),
        };
        if (book.Metadata.Title.Length == 0) book.Metadata.Title = ReaderLibrary.FromFileName(Path.GetFileName(path)).Title;
        if (book.Metadata.Authors.Count == 0 && ReaderLibrary.FromFileName(Path.GetFileName(path)).Author is { Length: > 0 } author)
        {
            book.Metadata.Authors.Add(author);
        }
        return book;
    }

    // ---- Texto ----

    // Líneas que son títulos de capítulo: «Capítulo 3», «PRÓLOGO», «Parte II», «XIV», «12.»…
    [GeneratedRegex(@"^(cap[ií]tulo|chapter|parte|part|libro|book|pr[oó]logo|prologue|ep[ií]logo|epilogue|introducci[oó]n|introduction|prefacio|preface|interludio|interlude|ap[eé]ndice|appendix|agradecimientos|acknowledgements|nota del autor|author'?s note|pre[aá]mbulo|cap\.)(\b|\s|$)",
        RegexOptions.IgnoreCase)]
    private static partial Regex ChapterWord();

    [GeneratedRegex(@"^([IVXLCDM]{1,7}|\d{1,3})\.?$")]
    private static partial Regex ChapterNumber();

    [GeneratedRegex(@"^(parte|part|libro|book)\b", RegexOptions.IgnoreCase)]
    private static partial Regex PartWord();

    [GeneratedRegex(@"^[\s*·•~#=_\-–—]{3,}$")]
    private static partial Regex SceneBreak();

    public static BookContent FromText(string path)
    {
        var text = TextDecoding.Decode(File.ReadAllBytes(path)).Replace("\r\n", "\n").Replace('\r', '\n').Replace("\f", "\n\n");
        var lines = text.Split('\n').Select(l => l.TrimEnd()).ToList();
        var filled = lines.Where(l => l.Trim().Length > 0).ToList();
        var blanks = lines.Count - filled.Count;

        // Texto cortado a ancho fijo (como los de Gutenberg): los párrafos van separados por líneas en blanco y hay que
        // juntar sus líneas. Si no, cada línea es un párrafo. Las líneas en blanco de más marcan un cambio de escena.
        var wrapped = filled.Count > 20 && filled.Count(l => l.Length is >= 45 and <= 85) > filled.Count * 0.6 && filled.Max(l => l.Length) < 120;
        var sceneBlanks = wrapped ? 3 : blanks >= filled.Count * 0.5 ? 2 : 1;

        var paragraphs = new List<string?>(); // null = cambio de escena
        var current = new StringBuilder();
        var blankRun = 0;
        void Flush()
        {
            if (current.Length > 0) paragraphs.Add(current.ToString());
            current.Clear();
        }
        foreach (var line in lines)
        {
            var trimmed = line.Trim();
            if (trimmed.Length == 0)
            {
                Flush();
                blankRun++;
                continue;
            }
            if (blankRun >= sceneBlanks && paragraphs.Count > 0) paragraphs.Add(null);
            blankRun = 0;
            if (wrapped)
            {
                // Una línea que es un título va sola aunque no tenga línea en blanco detrás.
                if (current.Length > 0 && IsChapterTitle(trimmed)) Flush();
                if (current.Length > 0) current.Append(' ');
                current.Append(trimmed);
                if (IsChapterTitle(trimmed)) Flush();
            }
            else
            {
                current.Append(trimmed);
                Flush();
            }
        }
        Flush();

        var builder = new BookBuilder();
        builder.Metadata.Language = "es";
        var headings = paragraphs.Count(p => p is not null && IsChapterTitle(p));
        var hasParts = paragraphs.Any(p => p is not null && IsChapterTitle(p) && PartWord().IsMatch(p.Trim().Trim('*', '#', ' ')));
        var body = builder.NewChapter();
        var size = 0;
        var sceneBreak = false;
        foreach (var paragraph in paragraphs)
        {
            if (paragraph is null)
            {
                sceneBreak = body.Children.Count > 0;
                continue;
            }
            if (headings >= 2 && IsChapterTitle(paragraph))
            {
                if (body.Children.Count > 0) body = builder.NewChapter();
                var title = paragraph.Trim().Trim('*', '#', ' ').Trim();
                body.Append(BookBuilder.Element(hasParts && !PartWord().IsMatch(title) ? "h2" : "h1", title));
                size = 0;
                sceneBreak = false;
                continue;
            }
            // Sin capítulos, se parte por tamaño (los lectores van mejor con archivos pequeños).
            if (headings < 2 && size > 150_000)
            {
                body = builder.NewChapter();
                size = 0;
                sceneBreak = false;
            }
            if (sceneBreak && !SceneBreak().IsMatch(paragraph)) body.Append(BookBuilder.Element("p", "* * *", "centrado escena"));
            sceneBreak = false;
            body.Append(SceneBreak().IsMatch(paragraph) ? BookBuilder.Element("p", paragraph, "centrado escena") : BookBuilder.Element("p", paragraph));
            size += paragraph.Length;
        }
        return builder.Build();
    }

    private static bool IsChapterTitle(string line)
    {
        var text = line.Trim().Trim('*', '#', ' ').Trim();
        return text.Length is > 0 and <= 80 && (ChapterWord().IsMatch(text) || ChapterNumber().IsMatch(text)) && !text.EndsWith(',');
    }

    // ---- HTML ----

    public static BookContent FromHtml(string path)
    {
        var folder = Path.GetDirectoryName(Path.GetFullPath(path))!;
        var html = HtmlParser.Parse(TextDecoding.Decode(File.ReadAllBytes(path)), xml: path.EndsWith(".xhtml", StringComparison.OrdinalIgnoreCase));
        var head = HtmlParser.Head(html);
        var builder = new BookBuilder();
        builder.Metadata.Title = string.Join(' ', (head?.Find("title")?.InnerText ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        var author = head?.Descendants().FirstOrDefault(e => e.LocalName == "meta" && e.Get("name")?.ToLowerInvariant() is "author" or "dc.creator")?.Get("content");
        if (!string.IsNullOrWhiteSpace(author)) builder.Metadata.Authors.Add(author.Trim());
        builder.Metadata.Language = html.Get("lang") ?? html.Get("xml:lang") ?? "es";

        string? Local(string? href) => FileNear(folder, href);

        // Estilos: las hojas enlazadas y los <style>, con sus imágenes de fondo y fuentes.
        foreach (var element in html.Descendants())
        {
            string? css = null;
            var cssFolder = folder;
            if (element.LocalName == "style") css = element.InnerText;
            else if (element.LocalName == "link" && (element.Get("rel") ?? "").Contains("stylesheet", StringComparison.OrdinalIgnoreCase) &&
                     Local(element.Get("href")) is { } file)
            {
                css = TextDecoding.Decode(File.ReadAllBytes(file));
                cssFolder = Path.GetDirectoryName(file)!;
            }
            if (css is null) continue;
            css = CssUrl().Replace(css, m =>
            {
                var target = m.Groups[2].Value.Trim();
                if (BookPath.IsData(target))
                {
                    var data = BookPath.DataContent(target);
                    return (data is null ? null : builder.AddFile(data, null)) is { } inner ? $"url(\"../{inner}\")" : "url()";
                }
                if (BookPath.IsExternal(target)) return m.Value;
                if (FileNear(cssFolder, target) is not { } full) return "url()";
                var added = builder.AddFile(File.ReadAllBytes(full), Path.GetFileName(full));
                return added is null ? "url()" : $"url(\"../{added}\")";
            });
            builder.AddStyle(css);
        }

        var body = HtmlParser.Body(html);
        // Las páginas guardadas desde Word meten todo en un <div class="WordSection1">: se entra en él.
        while (body.Children.OfType<HtmlElement>().Count() == 1 && body.Children.OfType<HtmlText>().All(t => t.Text.Trim().Length == 0) &&
               body.Children.OfType<HtmlElement>().First().LocalName is "div" or "section" or "main" or "article")
        {
            body = body.Children.OfType<HtmlElement>().First();
        }
        RemoveOfficeMarkup(body);

        foreach (var element in body.Descendants())
        {
            switch (element.LocalName)
            {
                case "style" or "link" or "script" or "noscript" or "meta" or "iframe" or "form":
                    element.Remove();
                    break;
                case "img":
                    // Las imágenes metidas en el propio HTML («data:») o en un archivo junto a él.
                    var src = element.Get("src") ?? "";
                    var bytes = BookPath.IsData(src) ? BookPath.DataContent(src) : Local(src) is { } file ? File.ReadAllBytes(file) : null;
                    var image = bytes is null ? null : builder.AddImage(bytes);
                    if (image is null) element.Remove();
                    else element.Set("src", image);
                    break;
                case "a" when element.Get("href") is { } href && !href.StartsWith('#') && !BookPath.IsExternal(href):
                    // Enlaces a otras páginas: no van en el libro.
                    var hash = href.IndexOf('#');
                    if (hash >= 0 && Local(href[..hash]) == Path.GetFullPath(path)) element.Set("href", href[hash..]);
                    else element.RemoveAttribute("href");
                    break;
            }
        }

        // Un capítulo por cada <h1> (si hay varios); si no, todo junto.
        var nodes = body.Children.ToList();
        var split = nodes.OfType<HtmlElement>().Count(e => e.LocalName == "h1") >= 2;
        var chapter = builder.NewChapter();
        foreach (var node in nodes)
        {
            if (split && node is HtmlElement { LocalName: "h1" } && chapter.Children.OfType<HtmlElement>().Any()) chapter = builder.NewChapter();
            chapter.Append(node);
        }
        return builder.Build();
    }

    /// <summary>
    /// Las páginas guardadas desde Word llevan etiquetas y atributos de Office («o:p», «v:shape», «v:shapes="…"»…) que, sin
    /// sus espacios de nombres, dejan el XHTML mal formado. Los dibujos VML y los datos de Word se quitan; del resto de
    /// etiquetas se deja su contenido. Lo que va dentro de un SVG o de MathML se respeta.
    /// </summary>
    private static void RemoveOfficeMarkup(HtmlElement body)
    {
        foreach (var element in body.Descendants())
        {
            if (element.Parent is null || InForeign(element)) continue;
            element.Attributes.RemoveAll(a => a.Name.Contains(':') && !a.Name.StartsWith("xml:", StringComparison.OrdinalIgnoreCase) &&
                                              !a.Name.StartsWith("xmlns", StringComparison.OrdinalIgnoreCase));
            if (!element.Name.Contains(':')) continue;
            if (element.Name.StartsWith("v:", StringComparison.OrdinalIgnoreCase) || element.Name.StartsWith("w:", StringComparison.OrdinalIgnoreCase)) element.Remove();
            else element.Unwrap();
        }

        static bool InForeign(HtmlElement element)
        {
            for (var e = element; e is not null; e = e.Parent)
            {
                if (e.LocalName is "svg" or "math") return true;
            }
            return false;
        }
    }

    /// <summary>
    /// El archivo al que apunta un enlace relativo desde una carpeta («img/a.png», «../imagenes/a.png»). Null si no es local
    /// o no existe.
    /// </summary>
    private static string? FileNear(string folder, string? href)
    {
        if (string.IsNullOrWhiteSpace(href) || BookPath.IsExternal(href) || href.StartsWith('#')) return null;
        try
        {
            var relative = Uri.UnescapeDataString(href.Split('#', '?')[0].Trim());
            var full = Path.GetFullPath(Path.Combine(folder, relative.Replace('/', Path.DirectorySeparatorChar)));
            return File.Exists(full) ? full : null;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException) { return null; }
    }

    [GeneratedRegex(@"url\(\s*(['""]?)([^'"")]+)\1\s*\)", RegexOptions.IgnoreCase)]
    private static partial Regex CssUrl();
}

/// <summary>Monta un libro nuevo capítulo a capítulo (para los que no vienen ya como libro: TXT, HTML, DOCX, FB2…).</summary>
internal sealed class BookBuilder
{
    private const string DefaultCss = """
        body { margin: 0 1%; text-align: justify; widows: 2; orphans: 2; }
        p { margin: 0; text-indent: 1.4em; }
        p.sin-sangria, h1 + p, h2 + p, h3 + p, p.escena + p, .centrado, .derecha, .imagen { text-indent: 0; }
        .centrado { text-align: center; }
        .derecha { text-align: right; }
        .escena { margin: 1em 0; }
        .espacio { margin: 0; text-indent: 0; }
        h1, h2, h3, h4, h5, h6 { text-align: center; text-indent: 0; font-weight: bold; page-break-after: avoid; }
        h1 { font-size: 1.5em; margin: 2em 0 1.5em; }
        h2 { font-size: 1.3em; margin: 1.5em 0 1em; }
        h3 { font-size: 1.15em; margin: 1.2em 0 .8em; }
        h4, h5, h6 { font-size: 1em; margin: 1em 0 .5em; }
        blockquote { margin: 1em 1.5em; }
        .poema { margin: 1em 0 1em 2em; }
        .poema p, .epigrafe p, td p, th p, li p, .nota p, .recuadro p { text-indent: 0; }
        .recuadro { border: 1px solid #888; padding: .3em .6em; margin: 1em 0; }
        .epigrafe { margin: 1em 0 1em 25%; font-style: italic; }
        .autor-cita { text-align: right; font-style: normal; }
        .imagen { text-align: center; margin: 1em 0; }
        img { max-width: 100%; }
        table { border-collapse: collapse; margin: 1em 0; }
        td, th { border: 1px solid #888; padding: .2em .4em; text-align: left; vertical-align: top; }
        ul, ol { margin: .5em 0 .5em 1.5em; padding: 0; }
        .nota { margin: 0 0 .6em; font-size: .9em; }
        sup, sub { font-size: .7em; }
        pre { white-space: pre-wrap; font-size: .85em; text-align: left; }
        """;

    /// <summary>La versión con párrafos separados por espacio en vez de sangría (documentos de oficina).</summary>
    public const string BlockParagraphs = "p { text-indent: 0; margin: 0 0 .6em; }";

    private sealed record Chapter(string Path, string Title, HtmlElement Body);

    private readonly BookContent book = new();
    private readonly Dictionary<string, string> files = new(StringComparer.Ordinal);
    private readonly List<Chapter> chapters = [];
    private readonly List<string> styles = [];

    public BookBuilder() => AddStyle(DefaultCss);

    public BookMetadata Metadata => book.Metadata;
    public bool RightToLeft { get => book.RightToLeft; set => book.RightToLeft = value; }

    /// <summary>La portada (ruta dentro del libro).</summary>
    public string? CoverImage { get; set; }

    public void AddStyle(string css)
    {
        if (string.IsNullOrWhiteSpace(css)) return;
        var path = $"styles/estilo{(styles.Count == 0 ? "" : (styles.Count + 1).ToString())}.css";
        book.Add(new BookResource(path, "text/css", Encoding.UTF8.GetBytes(css)));
        styles.Add(path);
    }

    /// <summary>Añade una imagen (una vez aunque se use varias) y devuelve cómo enlazarla desde un capítulo, o null si no lo es.</summary>
    public string? AddImage(byte[] data)
    {
        var type = BookImages.Sniff(data) ?? (LooksLikeSvg(data) ? "image/svg+xml" : null);
        if (type is null) return null;
        // BMP, WebP y TIFF no los lee ningún lector: se pasan a PNG o JPEG.
        if (type is "image/bmp" or "image/webp" or "image/tiff")
        {
            if (BookImages.ForKindle(data) is not { } converted) return null;
            (data, type) = converted;
        }
        var path = AddFile(data, null, type);
        return path is null ? null : "../" + path;
    }

    /// <summary>Añade un archivo (imagen o fuente) y devuelve su ruta dentro del libro.</summary>
    public string? AddFile(byte[] data, string? name, string? type = null)
    {
        type ??= BookImages.Sniff(data) ?? BookPath.MediaTypeOf(name ?? "");
        var hash = Convert.ToHexString(SHA1.HashData(data));
        if (files.TryGetValue(hash, out var existing)) return existing;
        var isImage = type.StartsWith("image/", StringComparison.Ordinal);
        var extension = type switch
        {
            "image/jpeg" => ".jpg",
            "image/png" => ".png",
            "image/gif" => ".gif",
            "image/svg+xml" => ".svg",
            "image/bmp" => ".bmp",
            "image/webp" => ".webp",
            "image/tiff" => ".tif",
            _ => Path.GetExtension(name ?? "").ToLowerInvariant() is { Length: > 1 } e ? e : ".bin",
        };
        if (!isImage && extension is not (".ttf" or ".otf" or ".woff" or ".woff2")) return null;
        var path = isImage ? $"images/imagen{files.Count + 1:D3}{extension}" : $"fonts/fuente{files.Count + 1:D3}{extension}";
        files[hash] = path;
        book.Add(new BookResource(path, isImage ? type : BookPath.MediaTypeOf(path), data));
        return path;
    }

    public void SetCover(byte[] data)
    {
        if (AddImage(data) is { } src) CoverImage = src[3..];
    }

    /// <summary>Empieza un capítulo (un archivo) y devuelve su body para llenarlo.</summary>
    public HtmlElement NewChapter(string title = "")
    {
        var body = new HtmlElement("body");
        chapters.Add(new Chapter($"text/capitulo{chapters.Count + 1:D3}.xhtml", title, body));
        return body;
    }

    public static HtmlElement Element(string name, string? text = null, string? className = null)
    {
        var element = new HtmlElement(name);
        if (className is not null) element.Set("class", className);
        if (!string.IsNullOrEmpty(text)) element.Append(new HtmlText(text));
        return element;
    }

    private static bool HasContent(HtmlElement body) =>
        body.InnerText.Trim().Length > 0 || body.Descendants().Any(e => e.LocalName is "img" or "svg" or "table" or "hr");

    public BookContent Build()
    {
        chapters.RemoveAll(c => !HasContent(c.Body));
        if (chapters.Count == 0)
        {
            var body = NewChapter();
            body.Append(Element("h1", Metadata.Title.Length > 0 ? Metadata.Title : "Sin título"));
        }

        // Enlaces internos «#id»: si el destino quedó en otro capítulo, se enlaza a él; si no existe, se quita el enlace.
        var owner = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var chapter in chapters)
        {
            foreach (var element in chapter.Body.Descendants())
            {
                if (element.Get("id") is { Length: > 0 } id) owner.TryAdd(id, chapter.Path);
            }
        }
        foreach (var chapter in chapters)
        {
            foreach (var a in chapter.Body.Descendants().Where(e => e.LocalName == "a"))
            {
                if (a.Get("href") is not { } href || !href.StartsWith('#')) continue;
                if (!owner.TryGetValue(href[1..], out var target)) a.RemoveAttribute("href");
                else if (target != chapter.Path) a.Set("href", BookPath.Relative(chapter.Path, target) + href);
            }
        }

        // Índice: los títulos (h1 a h3) de cada capítulo, anidados por nivel; o el nombre del capítulo si no tiene.
        var counter = 0;
        var stack = new List<(int Level, TocEntry Entry)>();
        foreach (var chapter in chapters)
        {
            var first = true;
            foreach (var heading in chapter.Body.Descendants().Where(e => e.LocalName is "h1" or "h2" or "h3"))
            {
                var title = string.Join(' ', TextWithBreaks(heading).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
                if (title.Length == 0) continue;
                var level = heading.LocalName[1] - '0';
                var atStart = first && Squeeze(chapter.Body.InnerText).StartsWith(Squeeze(heading.InnerText), StringComparison.Ordinal);
                first = false;
                string href;
                if (atStart) href = chapter.Path;
                else
                {
                    var id = heading.Get("id");
                    if (string.IsNullOrEmpty(id))
                    {
                        id = $"titulo{++counter}";
                        heading.Set("id", id);
                    }
                    href = $"{chapter.Path}#{id}";
                }
                var entry = new TocEntry(title, href);
                while (stack.Count > 0 && stack[^1].Level >= level) stack.RemoveAt(stack.Count - 1);
                (stack.Count > 0 ? stack[^1].Entry.Children : book.Toc).Add(entry);
                stack.Add((level, entry));
            }
            if (first && chapter.Title.Length > 0)
            {
                var entry = new TocEntry(chapter.Title, chapter.Path);
                book.Toc.Add(entry);
                stack.Clear();
                stack.Add((1, entry));
            }
        }

        foreach (var chapter in chapters)
        {
            book.Add(new BookResource(chapter.Path, "application/xhtml+xml", Serialize(chapter)));
            book.Spine.Add(chapter.Path);
        }
        book.CoverImage = CoverImage;
        if (Metadata.Language.Length == 0) Metadata.Language = "es";
        return book;
    }

    // El texto de un título, con los saltos de línea como espacios («Historia<br/>Autor» → «Historia Autor»).
    private static string TextWithBreaks(HtmlElement element)
    {
        var text = new StringBuilder();
        void Walk(HtmlElement e)
        {
            foreach (var child in e.Children)
            {
                if (child is HtmlText t) text.Append(t.Text);
                else if (child is HtmlElement { LocalName: "br" }) text.Append(' ');
                else if (child is HtmlElement inner && inner.LocalName is not ("script" or "style")) Walk(inner);
            }
        }
        Walk(element);
        return text.ToString();
    }

    private static string Squeeze(string text) => string.Concat(text.Where(c => !char.IsWhiteSpace(c)));

    private byte[] Serialize(Chapter chapter)
    {
        var html = new HtmlElement("html");
        html.Set("xmlns", "http://www.w3.org/1999/xhtml");
        if (Metadata.Language.Length > 0)
        {
            html.Set("xml:lang", Metadata.Language);
            html.Set("lang", Metadata.Language);
        }
        var head = new HtmlElement("head");
        head.Append(Element("title", chapter.Title.Length > 0 ? chapter.Title : Metadata.Title));
        foreach (var style in styles)
        {
            var link = new HtmlElement("link");
            link.Set("rel", "stylesheet");
            link.Set("type", "text/css");
            link.Set("href", BookPath.Relative(chapter.Path, style));
            head.Append(link);
        }
        html.Append(head);
        html.Append(chapter.Body);
        return [.. "<?xml version=\"1.0\" encoding=\"utf-8\"?>\n<!DOCTYPE html>\n"u8, .. XhtmlWriter.ToBytes(html)];
    }

    private static bool LooksLikeSvg(byte[] data)
    {
        var start = Encoding.UTF8.GetString(data, 0, Math.Min(data.Length, 1024));
        return start.Contains("<svg", StringComparison.OrdinalIgnoreCase);
    }
}
