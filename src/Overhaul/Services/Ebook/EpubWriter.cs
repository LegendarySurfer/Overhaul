using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;

namespace Overhaul.Services.Ebook;

/// <summary>
/// Escribe un libro como EPUB 3 (con índice NCX para los lectores antiguos y la portada marcada como la buscan todos) o
/// como KEPUB, el EPUB de Kobo: con cada frase marcada para que el Kobo cuente páginas, tiempo de lectura y subrayados.
/// </summary>
public static partial class EpubWriter
{
    private const string NavPath = "overhaul-nav.xhtml";
    private const string NcxPath = "overhaul-toc.ncx";
    private const string CoverPagePath = "overhaul-portada.xhtml";

    public static byte[] Write(BookContent book, bool kepub = false, CancellationToken token = default)
    {
        var opfPath = book.Resources.ContainsKey("content.opf") ? "overhaul-content.opf" : "content.opf";
        // La imagen de portada con las mayúsculas de su archivo, y comparada sin distinguirlas (como el resto del libro).
        var coverImage = book.CoverImage is { } cover ? book.Get(cover)?.Path ?? cover : null;
        bool IsCover(string path) => string.Equals(path, coverImage, StringComparison.OrdinalIgnoreCase);
        var identifier = book.Metadata.Identifier.Length > 0 ? book.Metadata.Identifier : $"urn:uuid:{Guid.NewGuid()}";
        var language = book.Metadata.Language.Length > 0 ? book.Metadata.Language : "es";

        // Capítulos: tal cual si ya son XHTML válido; si no (HTML, o para Kobo), se rehacen.
        var documents = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        var svgDocuments = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in book.Spine)
        {
            token.ThrowIfCancellationRequested();
            if (book.Get(path) is not { } resource) continue;
            var data = resource.Data;
            if (kepub || resource.MediaType != "application/xhtml+xml" || !IsWellFormed(data))
            {
                var html = HtmlParser.Parse(TextDecoding.Decode(data), xml: resource.MediaType == "application/xhtml+xml");
                html.Set("xmlns", "http://www.w3.org/1999/xhtml");
                if (kepub) KoboSpans.Apply(HtmlParser.Body(html));
                data = [.. "<?xml version=\"1.0\" encoding=\"utf-8\"?>\n<!DOCTYPE html>\n"u8, .. XhtmlWriter.ToBytes(html)];
            }
            documents[path] = data;
            if (Encoding.UTF8.GetString(data).Contains("<svg", StringComparison.OrdinalIgnoreCase)) svgDocuments.Add(path);
        }

        // Página de portada, si el libro trae imagen pero no página
        var spine = book.Spine.Where(documents.ContainsKey).ToList();
        var coverPage = book.CoverPage is not null && documents.ContainsKey(book.CoverPage) ? book.CoverPage : null;
        if (coverPage is null && coverImage is not null && book.Get(coverImage) is { IsImage: true } coverResource)
        {
            var size = BookImages.Size(coverResource.Data) ?? (1200, 1800);
            documents[CoverPagePath] = Encoding.UTF8.GetBytes(CoverPageXhtml(coverImage, size.Width, size.Height, language));
            svgDocuments.Add(CoverPagePath);
            spine.Insert(0, CoverPagePath);
            coverPage = CoverPagePath;
        }
        else if (coverPage is not null)
        {
            spine.Remove(coverPage);
            spine.Insert(0, coverPage);
        }

        var toc = CleanToc(book.Toc, documents);
        if (toc.Count == 0) toc = FallbackToc(spine.Where(p => p != coverPage).ToList(), documents);
        var start = book.Landmarks.FirstOrDefault(l => l.Type is "text" or "bodymatter")?.Href is { } text && documents.ContainsKey(BookPath.Resolve("x", text).Path)
            ? text
            : spine.FirstOrDefault(p => p != coverPage) ?? spine[0];
        documents[NavPath] = Encoding.UTF8.GetBytes(NavXhtml(toc, coverPage, start, book.Metadata.Title, language));

        using var output = new MemoryStream();
        using (var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            // «mimetype» primero y sin comprimir: así se reconoce un EPUB.
            Add(zip, "mimetype", "application/epub+zip"u8.ToArray(), CompressionLevel.NoCompression);
            Add(zip, "META-INF/container.xml", Encoding.UTF8.GetBytes(
                $"""<?xml version="1.0" encoding="UTF-8"?><container version="1.0" xmlns="urn:oasis:names:tc:opendocument:xmlns:container"><rootfiles><rootfile full-path="{opfPath}" media-type="application/oebps-package+xml"/></rootfiles></container>"""));

            // Manifiesto
            var ids = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var manifest = new StringBuilder();
            void Item(string path, string mediaType, string? properties = null)
            {
                var id = IsCover(path) ? "portada-imagen" : path == NavPath ? "nav" : path == NcxPath ? "ncx" : $"r{ids.Count + 1}";
                ids[path] = id;
                manifest.Append($"""    <item id="{id}" href="{Attr(Href(path))}" media-type="{Attr(mediaType)}"{(properties is null ? "" : $" properties=\"{properties}\"")}/>""").Append('\n');
            }

            foreach (var (path, data) in documents)
            {
                token.ThrowIfCancellationRequested();
                Add(zip, path, data);
                var properties = string.Join(' ', new[] { path == NavPath ? "nav" : null, svgDocuments.Contains(path) ? "svg" : null }.Where(p => p is not null));
                Item(path, "application/xhtml+xml", properties.Length > 0 ? properties : null);
            }
            foreach (var resource in book.Resources.Values)
            {
                if (documents.ContainsKey(resource.Path) || resource.IsHtml || resource.MediaType is "application/x-dtbncx+xml" or "application/oebps-package+xml") continue;
                if (book.Spine.Contains(resource.Path)) continue;
                Add(zip, resource.Path, resource.Data);
                Item(resource.Path, resource.MediaType, IsCover(resource.Path) ? "cover-image" : null);
            }
            Add(zip, NcxPath, Encoding.UTF8.GetBytes(NcxXml(toc, identifier, book.Metadata.Title)));
            Item(NcxPath, "application/x-dtbncx+xml");

            // Paquete (OPF)
            var opf = new StringBuilder();
            opf.Append($"""
                <?xml version="1.0" encoding="utf-8"?>
                <package xmlns="http://www.idpf.org/2007/opf" version="3.0" unique-identifier="uid" xml:lang="{Attr(language)}">
                  <metadata xmlns:dc="http://purl.org/dc/elements/1.1/" xmlns:opf="http://www.idpf.org/2007/opf">
                    <dc:identifier id="uid">{Text(identifier)}</dc:identifier>
                    <dc:title>{Text(book.Metadata.Title.Length > 0 ? book.Metadata.Title : "Sin título")}</dc:title>
                    <dc:language>{Text(language)}</dc:language>

                """);
            for (var i = 0; i < book.Metadata.Authors.Count; i++)
            {
                opf.Append($"""    <dc:creator id="autor{i + 1}">{Text(book.Metadata.Authors[i])}</dc:creator>""").Append('\n');
                opf.Append($"""    <meta refines="#autor{i + 1}" property="role" scheme="marc:relators">aut</meta>""").Append('\n');
                if (i == 0 && book.Metadata.AuthorSort is { Length: > 0 } sort)
                {
                    opf.Append($"""    <meta refines="#autor1" property="file-as">{Text(sort)}</meta>""").Append('\n');
                }
            }
            if (book.Metadata.Publisher.Length > 0) opf.Append($"    <dc:publisher>{Text(book.Metadata.Publisher)}</dc:publisher>\n");
            if (book.Metadata.Description.Length > 0) opf.Append($"    <dc:description>{Text(book.Metadata.Description)}</dc:description>\n");
            foreach (var subject in book.Metadata.Subjects.Where(s => s.Length > 0)) opf.Append($"    <dc:subject>{Text(subject)}</dc:subject>\n");
            if (book.Metadata.Date.Length > 0) opf.Append($"    <dc:date>{Text(book.Metadata.Date)}</dc:date>\n");
            if (book.Metadata.Isbn.Length > 0) opf.Append($"    <dc:identifier id=\"isbn\">urn:isbn:{Text(book.Metadata.Isbn)}</dc:identifier>\n");
            // Con el calendario gregoriano siempre (con el tailandés o el árabe de Windows saldría otro año).
            opf.Append($"    <meta property=\"dcterms:modified\">{DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", System.Globalization.CultureInfo.InvariantCulture)}</meta>\n");
            if (coverImage is not null && ids.ContainsKey(coverImage)) opf.Append("    <meta name=\"cover\" content=\"portada-imagen\"/>\n");
            opf.Append("    <meta name=\"generator\" content=\"Overhaul\"/>\n  </metadata>\n  <manifest>\n").Append(manifest).Append("  </manifest>\n");
            opf.Append($"  <spine toc=\"ncx\"{(book.RightToLeft ? " page-progression-direction=\"rtl\"" : "")}>\n");
            foreach (var path in spine) opf.Append($"    <itemref idref=\"{ids[path]}\"/>\n");
            opf.Append("  </spine>\n  <guide>\n");
            if (coverPage is not null) opf.Append($"    <reference type=\"cover\" title=\"Portada\" href=\"{Attr(Href(coverPage))}\"/>\n");
            opf.Append($"    <reference type=\"text\" title=\"Comienzo\" href=\"{Attr(Href(start))}\"/>\n");
            opf.Append($"    <reference type=\"toc\" title=\"Índice\" href=\"{Attr(Href(NavPath))}\"/>\n  </guide>\n</package>\n");
            Add(zip, opfPath, Encoding.UTF8.GetBytes(opf.ToString()));
        }
        return output.ToArray();
    }

    private static void Add(ZipArchive zip, string path, byte[] data, CompressionLevel level = CompressionLevel.Optimal)
    {
        var entry = zip.CreateEntry(path, level);
        entry.LastWriteTime = new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);
        using var stream = entry.Open();
        stream.Write(data);
    }

    private static bool IsWellFormed(byte[] data)
    {
        try
        {
            using var reader = XmlReader.Create(new MemoryStream(data), new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null });
            while (reader.Read()) { }
            return true;
        }
        catch (XmlException)
        {
            return false;
        }
    }

    // ---- Rutas y texto ----

    // Una ruta del libro escrita como enlace: cada parte escapada («mi capítulo.xhtml» → «mi%20capítulo.xhtml»).
    private static string Href(string path)
    {
        var hash = path.IndexOf('#');
        var file = hash < 0 ? path : path[..hash];
        var escaped = string.Join('/', file.Split('/').Select(Uri.EscapeDataString));
        return hash < 0 ? escaped : escaped + path[hash..];
    }

    private static string Text(string text) => XhtmlWriter.Escape(text, attribute: false);
    private static string Attr(string text) => XhtmlWriter.Escape(text, attribute: true);

    // ---- Índice ----

    private static List<TocEntry> CleanToc(List<TocEntry> entries, Dictionary<string, byte[]> documents)
    {
        var result = new List<TocEntry>();
        foreach (var entry in entries)
        {
            var children = CleanToc(entry.Children, documents);
            var title = string.Join(' ', entry.Title.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            if (title.Length == 0 || !documents.ContainsKey(BookPath.Resolve("x", entry.Href).Path))
            {
                result.AddRange(children);
                continue;
            }
            var clean = new TocEntry(title, entry.Href);
            clean.Children.AddRange(children);
            result.Add(clean);
        }
        return result;
    }

    // Sin índice: uno por capítulo, con su primer título; si no hay ninguno, solo «Inicio».
    private static List<TocEntry> FallbackToc(List<string> spine, Dictionary<string, byte[]> documents)
    {
        var result = new List<TocEntry>();
        foreach (var path in spine)
        {
            var body = HtmlParser.Body(HtmlParser.Parse(TextDecoding.Decode(documents[path])));
            var heading = body.Descendants().FirstOrDefault(e => e.LocalName is "h1" or "h2" or "h3");
            var title = heading is null ? "" : string.Join(' ', heading.InnerText.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            if (title.Length > 0) result.Add(new TocEntry(title, path));
        }
        if (result.Count == 0 && spine.Count > 0) result.Add(new TocEntry("Inicio", spine[0]));
        return result;
    }

    private static string NavXhtml(List<TocEntry> toc, string? coverPage, string start, string title, string language)
    {
        var text = new StringBuilder();
        text.Append($"""
            <?xml version="1.0" encoding="utf-8"?>
            <!DOCTYPE html>
            <html xmlns="http://www.w3.org/1999/xhtml" xmlns:epub="http://www.idpf.org/2007/ops" xml:lang="{Attr(language)}" lang="{Attr(language)}">
            <head><title>{Text(title)}</title><style type="text/css">ol {"{"} list-style-type: none; {"}"}</style></head>
            <body>
            <nav epub:type="toc" id="toc"><h1>Índice</h1>

            """);
        void List(List<TocEntry> entries, int depth)
        {
            text.Append(new string(' ', depth * 2)).Append("<ol>\n");
            foreach (var entry in entries)
            {
                text.Append(new string(' ', depth * 2 + 2)).Append($"<li><a href=\"{Attr(Href(entry.Href))}\">{Text(entry.Title)}</a>");
                if (entry.Children.Count > 0)
                {
                    text.Append('\n');
                    List(entry.Children, depth + 2);
                    text.Append(new string(' ', depth * 2 + 2));
                }
                text.Append("</li>\n");
            }
            text.Append(new string(' ', depth * 2)).Append("</ol>\n");
        }
        List(toc, 0);
        text.Append("</nav>\n<nav epub:type=\"landmarks\" id=\"landmarks\" hidden=\"\"><ol>\n");
        if (coverPage is not null) text.Append($"  <li><a epub:type=\"cover\" href=\"{Attr(Href(coverPage))}\">Portada</a></li>\n");
        text.Append($"  <li><a epub:type=\"toc\" href=\"{Attr(Href(NavPath))}\">Índice</a></li>\n");
        text.Append($"  <li><a epub:type=\"bodymatter\" href=\"{Attr(Href(start))}\">Comienzo</a></li>\n");
        text.Append("</ol></nav>\n</body>\n</html>\n");
        return text.ToString();
    }

    private static string NcxXml(List<TocEntry> toc, string identifier, string title)
    {
        var text = new StringBuilder();
        var order = 0;
        var depth = 0;
        void Points(List<TocEntry> entries, int level)
        {
            depth = Math.Max(depth, level);
            foreach (var entry in entries)
            {
                order++;
                text.Append($"""<navPoint id="punto{order}" playOrder="{order}"><navLabel><text>{Text(entry.Title)}</text></navLabel><content src="{Attr(Href(entry.Href))}"/>""");
                Points(entry.Children, level + 1);
                text.Append("</navPoint>\n");
            }
        }
        var points = new StringBuilder();
        Points(toc, 1);
        return $"""
            <?xml version="1.0" encoding="utf-8"?>
            <ncx xmlns="http://www.daisy.org/z3986/2005/ncx/" version="2005-1">
            <head><meta name="dtb:uid" content="{Attr(identifier)}"/><meta name="dtb:depth" content="{depth}"/><meta name="dtb:totalPageCount" content="0"/><meta name="dtb:maxPageNumber" content="0"/></head>
            <docTitle><text>{Text(title)}</text></docTitle>
            <navMap>
            {text}</navMap>
            </ncx>
            """;
    }

    private static string CoverPageXhtml(string image, int width, int height, string language) => $"""
        <?xml version="1.0" encoding="utf-8"?>
        <!DOCTYPE html>
        <html xmlns="http://www.w3.org/1999/xhtml" xmlns:epub="http://www.idpf.org/2007/ops" xml:lang="{Attr(language)}" lang="{Attr(language)}">
        <head><title>Portada</title><style type="text/css">html, body {"{"} margin: 0; padding: 0; height: 100%; text-align: center; {"}"} svg {"{"} width: 100%; height: 100%; {"}"}</style></head>
        <body epub:type="cover"><div style="height: 100%; text-align: center;"><svg xmlns="http://www.w3.org/2000/svg" xmlns:xlink="http://www.w3.org/1999/xlink" version="1.1" width="100%" height="100%" viewBox="0 0 {width} {height}" preserveAspectRatio="xMidYMid meet"><image width="{width}" height="{height}" xlink:href="{Attr(Href(image))}"/></svg></div></body>
        </html>
        """;

    // ---- KEPUB ----

    /// <summary>
    /// Lo que añade un KEPUB: cada frase en un «span» con id «kobo.párrafo.frase» (el Kobo lo usa para paginar, contar el
    /// tiempo de lectura y subrayar) y el cuerpo dentro de dos «div» (book-columns y book-inner) para su maquetación.
    /// </summary>
    private sealed partial class KoboSpans
    {
        private static readonly HashSet<string> Blocks = new(StringComparer.Ordinal)
        {
            "p", "h1", "h2", "h3", "h4", "h5", "h6", "li", "dt", "dd", "td", "th", "pre", "blockquote", "div", "figcaption", "caption",
            "section", "article", "aside", "header", "footer", "figure", "ul", "ol", "dl", "table", "tr", "tbody", "thead", "tfoot", "address",
        };

        private int paragraph;
        private int segment;

        public static void Apply(HtmlElement body)
        {
            new KoboSpans().Walk(body, inBlock: false);
            var columns = new HtmlElement("div");
            columns.Set("id", "book-columns");
            var inner = new HtmlElement("div");
            inner.Set("id", "book-inner");
            foreach (var child in body.Children.ToList()) inner.Append(child);
            columns.Append(inner);
            body.Append(columns);
        }

        private void Walk(HtmlElement element, bool inBlock)
        {
            foreach (var child in element.Children.ToList())
            {
                switch (child)
                {
                    case HtmlText text when text.Text.Trim().Length > 0:
                        if (!inBlock) NextParagraph();
                        WrapText(text);
                        break;
                    case HtmlElement { LocalName: "script" or "style" or "svg" or "math" or "noscript" }:
                        break;
                    case HtmlElement { LocalName: "span" } span when (span.Get("class") ?? "").Contains("koboSpan", StringComparison.Ordinal):
                        break;
                    case HtmlElement { LocalName: "img" } image:
                        if (!inBlock) NextParagraph();
                        var wrapper = Span();
                        element.Replace(image, wrapper);
                        wrapper.Append(image);
                        break;
                    case HtmlElement block when Blocks.Contains(block.LocalName):
                        NextParagraph();
                        Walk(block, inBlock: true);
                        break;
                    case HtmlElement other:
                        Walk(other, inBlock);
                        break;
                }
            }
        }

        private void NextParagraph()
        {
            paragraph++;
            segment = 0;
        }

        private HtmlElement Span()
        {
            if (paragraph == 0) paragraph = 1;
            var span = new HtmlElement("span");
            span.Set("class", "koboSpan");
            span.Set("id", $"kobo.{paragraph}.{++segment}");
            return span;
        }

        private void WrapText(HtmlText text)
        {
            if (text.Parent is not { } parent) return;
            var index = parent.Children.IndexOf(text);
            var pieces = SentenceEnd().Split(text.Text).Where(p => p.Length > 0).ToList();
            parent.RemoveChild(text);
            foreach (var piece in pieces)
            {
                if (piece.Trim().Length == 0)
                {
                    parent.Insert(index++, new HtmlText(piece));
                    continue;
                }
                var span = Span();
                span.Append(new HtmlText(piece));
                parent.Insert(index++, span);
            }
        }

        // Fin de frase: tras «.», «!», «?» o «…» (con comillas o paréntesis de cierre detrás) y un espacio.
        [GeneratedRegex(@"(?<=[.!?…][»""”’')\]]*\s+)")]
        private static partial Regex SentenceEnd();
    }
}
