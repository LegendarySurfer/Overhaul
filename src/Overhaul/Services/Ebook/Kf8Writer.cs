using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;

namespace Overhaul.Services.Ebook;

/// <summary>
/// Escribe libros AZW3 (el formato KF8 de los Kindle). Cada capítulo se parte en un «esqueleto» (la estructura) y
/// trozos de hasta 8 KB que el Kindle va metiendo en él; los enlaces apuntan a «trozo + desplazamiento». Lleva el índice
/// (NCX), la guía (portada, comienzo…), las hojas de estilo, las imágenes, las fuentes, la portada y su miniatura.
/// </summary>
public static partial class Kf8Writer
{
    /// <summary>Convierte un libro a AZW3. El ASIN identifica el libro en el Kindle (también para su miniatura de portada).</summary>
    public static byte[] Write(BookContent book, string asin, string cdeType = "EBOK", CancellationToken token = default) =>
        new Kf8Build(book, token).Run(asin, cdeType);

    /// <summary>Bloque EXTH (los datos del libro en la cabecera) con sus entradas.</summary>
    public static byte[] BuildExth(IReadOnlyList<(int Type, byte[] Value)> entries)
    {
        var body = new MemoryStream();
        foreach (var (type, value) in entries)
        {
            KindleIndex.WriteUInt32(body, (uint)type);
            KindleIndex.WriteUInt32(body, (uint)(value.Length + 8));
            body.Write(value);
        }
        var output = new MemoryStream();
        output.Write("EXTH"u8);
        KindleIndex.WriteUInt32(output, (uint)(body.Length + 12));
        KindleIndex.WriteUInt32(output, (uint)entries.Count);
        body.WriteTo(output);
        // Siempre al menos un byte de relleno, hasta múltiplo de 4 (como kindlegen).
        var pad = 4 - (int)(body.Length % 4);
        output.Write(new byte[pad]);
        return output.ToArray();
    }

    internal static byte[] UInt32(uint value)
    {
        var bytes = new byte[4];
        KindleIndex.Put(bytes, 0, value);
        return bytes;
    }

    [GeneratedRegex("""@import\s+(?:url\(\s*)?["']?([^"'\)\s;]+)["']?\s*\)?[^;]*;""", RegexOptions.IgnoreCase)]
    internal static partial Regex CssImport();

    [GeneratedRegex("""url\(\s*(["']?)([^"'\)]+?)\1\s*\)""", RegexOptions.IgnoreCase)]
    internal static partial Regex CssUrl();

    [GeneratedRegex("""@charset\s+["'][^"']*["']\s*;""", RegexOptions.IgnoreCase)]
    internal static partial Regex CssCharset();
}

internal sealed class Kf8Build(BookContent book, CancellationToken token)
{
    private const int TextRecordSize = 4096;
    private const int ChunkSize = 8192;
    private const string LinkPlaceholder = "kindle:pos:fid:????:off:";

    private static readonly UTF8Encoding Utf8 = new(false);

    private static readonly HashSet<string> Removed = new(StringComparer.Ordinal)
    {
        "script", "noscript", "iframe", "audio", "video", "object", "embed", "canvas", "base", "link", "meta", "title",
    };

    private readonly List<byte[]> _resources = [];
    private readonly Dictionary<string, string?> _embedded = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<byte[]> _flows = [[]];
    private readonly Dictionary<string, int> _cssFlows = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> _inlineCss = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string?> _svgImages = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<FileParts> _files = [];
    private readonly Dictionary<string, FileParts> _byPath = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<(string Path, string? Fragment)> _links = [];
    private int _aid;

    private sealed class FileParts(string path)
    {
        public string Path { get; } = path;
        public MemoryStream Skeleton { get; } = new();
        public List<Chunk> Chunks { get; } = [];
        public Dictionary<string, int> Ids { get; } = new(StringComparer.Ordinal);
        public int ChunkBytes { get; set; }
        public int SkeletonStart { get; set; }
        public int AssembledLength => (int)Skeleton.Length + ChunkBytes;
    }

    private sealed class Chunk
    {
        public required int Offset { get; init; }
        public required byte[] Data { get; init; }
        public required string ParentAid { get; init; }
        public int Fid { get; set; }
        public int InsertPosition { get; set; }
        public int StartInFile { get; set; }
    }

    private sealed record Target(int Fid, int Offset, int Position);

    public byte[] Run(string asin, string cdeType)
    {
        foreach (var path in book.Spine.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (book.Get(path) is null) continue;
            var file = new FileParts(path);
            _files.Add(file);
            _byPath[path] = file;
        }
        if (_files.Count == 0) throw new BookFormatException("El libro no tiene ningún capítulo.");

        foreach (var file in _files)
        {
            token.ThrowIfCancellationRequested();
            BuildFile(file);
        }

        // Texto: cada capítulo, su esqueleto seguido de sus trozos
        var text = new MemoryStream();
        var fid = 0;
        foreach (var file in _files)
        {
            file.SkeletonStart = (int)text.Length;
            file.Skeleton.WriteTo(text);
            var inFile = 0;
            foreach (var chunk in file.Chunks)
            {
                chunk.Fid = fid++;
                chunk.InsertPosition = file.SkeletonStart + chunk.Offset;
                chunk.StartInFile = inFile;
                inFile += chunk.Data.Length;
                text.Write(chunk.Data);
            }
        }
        var flow0 = text.ToArray();
        ResolveLinks(flow0);
        _flows[0] = flow0;

        // Portada y miniatura
        int? coverIndex = null;
        int? thumbIndex = null;
        var coverData = book.CoverImage is { } coverPath && book.Get(coverPath) is { IsImage: true } cover ? cover.Data : null;
        if (coverData is not null)
        {
            try
            {
                var jpeg = BookImages.CoverJpeg(coverData);
                coverIndex = _resources.FindIndex(r => r.AsSpan().SequenceEqual(jpeg));
                if (coverIndex < 0)
                {
                    _resources.Add(jpeg);
                    coverIndex = _resources.Count - 1;
                }
                _resources.Add(BookImages.Thumbnail(jpeg, 240));
                thumbIndex = _resources.Count - 1;
            }
            catch (Exception ex) when (BookImages.IsUnreadable(ex))
            {
                Log.Debug($"La portada de «{book.Metadata.Title}» no se puede leer: {ex.Message}");
            }
        }

        return Assemble(asin, cdeType, coverIndex, thumbIndex);
    }

    // ---- Capítulos ----

    private void BuildFile(FileParts file)
    {
        var resource = book.Get(file.Path)!;
        var source = HtmlParser.Parse(TextDecoding.Decode(resource.Data), xml: resource.MediaType != "text/html");
        var head = HtmlParser.Head(source);
        var body = HtmlParser.Body(source);

        // Cabecera nueva: título, codificación y las hojas de estilo (como flujos del libro)
        var newHead = new HtmlElement("head");
        var title = new HtmlElement("title");
        title.Append(new HtmlText(head?.Find("title")?.InnerText.Trim() is { Length: > 0 } t ? t : book.Metadata.Title));
        newHead.Append(title);
        var meta = new HtmlElement("meta");
        meta.Set("http-equiv", "Content-Type");
        meta.Set("content", "text/html; charset=utf-8");
        newHead.Append(meta);
        var styles = (head?.Descendants() ?? []).Concat(body.Descendants().Where(e => e.LocalName == "style")).ToList();
        foreach (var element in styles)
        {
            int? flow = null;
            if (element.LocalName == "link" && (element.Get("rel") ?? "").Contains("stylesheet", StringComparison.OrdinalIgnoreCase) &&
                element.Get("href") is { } href && !BookPath.IsExternal(href))
            {
                var target = BookPath.Resolve(file.Path, href).Path;
                if (book.Get(target) is not null) flow = CssFlow(target);
            }
            else if (element.LocalName == "style")
            {
                var css = element.InnerText;
                if (!_inlineCss.TryGetValue(css, out var known))
                {
                    known = AddFlow(Utf8.GetBytes(ProcessCss(css, file.Path, [])));
                    _inlineCss[css] = known;
                }
                flow = known;
                element.Remove();
            }
            if (flow is not { } number) continue;
            var link = new HtmlElement("link");
            link.Set("rel", "stylesheet");
            link.Set("type", "text/css");
            link.Set("href", $"kindle:flow:{KindleIndex.ToBase32(number, 4)}?mime=text/css");
            newHead.Append(link);
        }

        PrepareBody(body, file.Path);
        if (body.Children.Count == 0) body.Append(new HtmlElement("div"));
        body.Set("aid", NextAid());
        foreach (var element in body.Descendants())
        {
            if (IsForeign(element) || HtmlParser.VoidElements.Contains(element.LocalName)) continue;
            element.Set("aid", NextAid());
        }

        var lang = source.Get("xml:lang") ?? source.Get("lang") ?? book.Metadata.Language;
        var skeleton = new XhtmlWriter(file.Skeleton) { OnTarget = (e, p) => file.Ids.TryAdd(TargetId(e), (int)p + file.ChunkBytes) };
        skeleton.Write("<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n<html xmlns=\"http://www.w3.org/1999/xhtml\"" +
                       (lang.Length > 0 ? $" lang=\"{XhtmlWriter.Escape(lang, true)}\"" : "") + ">\n");
        skeleton.WriteNode(newHead);
        skeleton.Write("\n");
        skeleton.WriteStart(body);
        Walk(body, file);
        skeleton.WriteEnd(body);
        skeleton.Write("\n</html>\n");
    }

    // Quita lo que el Kindle no usa y cambia las referencias a imágenes, enlaces y estilos por las del formato KF8.
    private void PrepareBody(HtmlElement body, string path)
    {
        CleanAttributes(body, path);
        foreach (var element in body.Descendants())
        {
            if (element.Parent is null || IsDetached(element, body)) continue;
            var name = element.LocalName;
            if (Removed.Contains(name) && !IsForeign(element))
            {
                element.Remove();
                continue;
            }
            CleanAttributes(element, path);

            switch (name)
            {
                case "svg" when !IsForeign(element.Parent!):
                    PrepareSvg(element, path);
                    break;
                case "img":
                    var src = element.Get("src");
                    var reference = src is null ? null
                        : BookPath.IsData(src) ? EmbedData(src)
                        : BookPath.IsExternal(src) ? null
                        : ImageReference(BookPath.Resolve(path, src).Path);
                    if (reference is null) element.Remove();
                    else element.Set("src", reference);
                    break;
                case "a" or "area":
                    var href = element.Get("href");
                    if (href is null || BookPath.IsExternal(href)) break;
                    var (target, fragment) = BookPath.Resolve(path, href);
                    if (_byPath.ContainsKey(target))
                    {
                        element.Set("href", LinkPlaceholder + _links.Count.ToString("D10", CultureInfo.InvariantCulture));
                        _links.Add((target, string.IsNullOrEmpty(fragment) ? null : fragment));
                    }
                    else element.RemoveAttribute("href");
                    break;
            }
        }
    }

    // Fuera los atributos de EPUB (epub:type…), que en el Kindle dejarían el XHTML mal formado, y las url() de los estilos
    // en línea pasan a ser imágenes del libro.
    private void CleanAttributes(HtmlElement element, string path)
    {
        element.Attributes.RemoveAll(a => a.Name.StartsWith("epub:", StringComparison.OrdinalIgnoreCase) ||
                                          a.Name.StartsWith("xmlns:epub", StringComparison.OrdinalIgnoreCase) ||
                                          a.Name.StartsWith("ibooks:", StringComparison.OrdinalIgnoreCase) ||
                                          a.Name.StartsWith("xmlns:ibooks", StringComparison.OrdinalIgnoreCase) || a.Name == "aid");
        if (element.Get("style") is { } style && style.Contains("url(", StringComparison.OrdinalIgnoreCase))
        {
            element.Set("style", RewriteCssUrls(style, path));
        }
    }

    private static bool IsDetached(HtmlElement element, HtmlElement root)
    {
        for (var e = element; e is not null; e = e.Parent)
        {
            if (e == root) return false;
        }
        return true;
    }

    // El SVG de las páginas de portada (una sola imagen dentro) se cambia por un <img>, que todos los Kindle muestran; el
    // resto se deja en línea, con sus imágenes apuntando a las del libro.
    private void PrepareSvg(HtmlElement svg, string path)
    {
        var inside = svg.Descendants();
        if (SingleImage(svg) is { } single)
        {
            var reference = SingleImageReference(single, path);
            if (reference is null)
            {
                svg.Remove();
                return;
            }
            var div = new HtmlElement("div");
            div.Set("style", "text-align: center; page-break-inside: avoid");
            var img = new HtmlElement("img");
            img.Set("src", reference);
            img.Set("alt", "");
            img.Set("style", "max-width: 100%; max-height: 100%");
            div.Append(img);
            svg.Parent!.Replace(svg, div);
            return;
        }

        if (svg.Get("xmlns") is null) svg.Set("xmlns", "http://www.w3.org/2000/svg");
        var usesXlink = false;
        foreach (var element in inside.Prepend(svg))
        {
            if (element.Attributes.Exists(a => a.Name.StartsWith("xlink:", StringComparison.Ordinal))) usesXlink = true;
            if (element.LocalName != "image") continue;
            var attribute = element.Get("xlink:href") is not null ? "xlink:href" : "href";
            var href = element.Get(attribute);
            if (href is null || (BookPath.IsExternal(href) && !BookPath.IsData(href))) continue;
            var reference = BookPath.IsData(href) ? EmbedData(href) : Embed(BookPath.Resolve(path, href).Path);
            if (reference is null) element.Remove();
            else element.Set(attribute, reference);
        }
        if (usesXlink && svg.Get("xmlns:xlink") is null) svg.Set("xmlns:xlink", "http://www.w3.org/1999/xlink");
    }

    // Un SVG que solo enmarca una imagen (las portadas de Sigil, Calibre y otros): su <image>. Null si dibuja algo más.
    private static HtmlElement? SingleImage(HtmlElement svg)
    {
        var inside = svg.Descendants();
        var images = inside.Where(e => e.LocalName == "image").ToList();
        var drawing = inside.Any(e => e.LocalName is not ("image" or "title" or "desc" or "g" or "defs" or "metadata"));
        return images.Count == 1 && !drawing ? images[0] : null;
    }

    // La referencia a la imagen de ese SVG (su ruta es relativa al archivo donde está el SVG).
    private string? SingleImageReference(HtmlElement image, string path) =>
        (image.Get("xlink:href") ?? image.Get("href")) switch
        {
            null => null,
            var href when BookPath.IsData(href) => EmbedData(href),
            var href => ImageReference(BookPath.Resolve(path, href).Path),
        };

    private static bool IsForeign(HtmlElement element)
    {
        for (var e = element; e is not null; e = e.Parent)
        {
            if (e.LocalName is "svg" or "math") return true;
        }
        return false;
    }

    private static string TargetId(HtmlElement element) => element.Get("id") ?? element.Get("name") ?? "";

    private string NextAid() => KindleIndex.ToBase32(_aid++);

    // Reparte el contenido de un elemento en trozos de hasta 8 KB. Lo que no cabe en un trozo se abre: su etiqueta se queda
    // en el esqueleto y su contenido se reparte igual (así lo hace kindlegen).
    private void Walk(HtmlElement parent, FileParts file)
    {
        var pending = new MemoryStream();
        var pendingIds = new List<(string Id, long Offset)>();
        var parentAid = parent.Get("aid")!;

        void Flush()
        {
            if (pending.Length == 0) return;
            var offset = file.AssembledLength;
            var data = pending.ToArray();
            file.Chunks.Add(new Chunk { Offset = offset, Data = data, ParentAid = parentAid });
            file.ChunkBytes += data.Length;
            foreach (var (id, at) in pendingIds) file.Ids.TryAdd(id, offset + (int)at);
            pending.SetLength(0);
            pendingIds.Clear();
        }

        foreach (var child in parent.Children.ToList())
        {
            // (Un capítulo enorme, como el de las notas, también se puede cancelar.)
            token.ThrowIfCancellationRequested();
            var ids = new List<(string Id, long Offset)>();
            byte[] bytes;
            using (var buffer = new MemoryStream())
            {
                new XhtmlWriter(buffer) { OnTarget = (e, p) => ids.Add((TargetId(e), p)) }.WriteNode(child);
                bytes = buffer.ToArray();
            }

            if (bytes.Length > ChunkSize && child is HtmlElement element && element.Get("aid") is not null && element.Children.Count > 0)
            {
                Flush();
                var skeleton = new XhtmlWriter(file.Skeleton) { OnTarget = (e, p) => file.Ids.TryAdd(TargetId(e), (int)p + file.ChunkBytes) };
                skeleton.WriteStart(element);
                Walk(element, file);
                skeleton.WriteEnd(element);
                continue;
            }
            if (bytes.Length > ChunkSize && child is HtmlText text)
            {
                Flush();
                foreach (var piece in SplitText(text.Text))
                {
                    pending.Write(piece);
                    Flush();
                }
                continue;
            }
            if (pending.Length > 0 && pending.Length + bytes.Length > ChunkSize) Flush();
            foreach (var (id, at) in ids) pendingIds.Add((id, pending.Length + at));
            pending.Write(bytes);
        }
        Flush();
    }

    // Un texto muy largo (sin etiquetas) se parte por los espacios.
    private static IEnumerable<byte[]> SplitText(string text)
    {
        var current = new StringBuilder();
        var size = 0;
        foreach (var word in Regex.Split(text, @"(?<=\s)"))
        {
            var bytes = Utf8.GetByteCount(XhtmlWriter.Escape(word, false));
            if (size > 0 && size + bytes > ChunkSize)
            {
                yield return Utf8.GetBytes(XhtmlWriter.Escape(current.ToString(), false));
                current.Clear();
                size = 0;
            }
            current.Append(word);
            size += bytes;
        }
        if (current.Length > 0) yield return Utf8.GetBytes(XhtmlWriter.Escape(current.ToString(), false));
    }

    // ---- Enlaces ----

    private Target Locate(FileParts file, string? fragment)
    {
        var offset = fragment is not null && file.Ids.TryGetValue(fragment, out var found) ? found : 0;
        foreach (var chunk in file.Chunks)
        {
            if (offset >= chunk.Offset && offset < chunk.Offset + chunk.Data.Length)
            {
                return new Target(chunk.Fid, offset - chunk.Offset, file.SkeletonStart + offset);
            }
        }
        // En el esqueleto (por ejemplo, el propio body): el trozo que viene después.
        var next = file.Chunks.FirstOrDefault(c => c.Offset >= offset) ?? file.Chunks[^1];
        return new Target(next.Fid, 0, next.InsertPosition);
    }

    private Target Locate(string href)
    {
        var hash = href.IndexOf('#');
        var path = hash < 0 ? href : href[..hash];
        var fragment = hash < 0 ? null : href[(hash + 1)..];
        return _byPath.TryGetValue(path, out var file) ? Locate(file, fragment) : Locate(_files[0], null);
    }

    private static string PosFid(Target target) =>
        $"kindle:pos:fid:{KindleIndex.ToBase32(target.Fid, 4)}:off:{KindleIndex.ToBase32(target.Offset, 10)}";

    // Los enlaces se escribieron con una marca del mismo largo que el definitivo: ahora que se sabe dónde cae cada cosa,
    // se cambian sin mover nada.
    private void ResolveLinks(byte[] text)
    {
        var marker = Encoding.ASCII.GetBytes(LinkPlaceholder);
        var span = text.AsSpan();
        var position = 0;
        while (true)
        {
            var found = span[position..].IndexOf(marker);
            if (found < 0) break;
            var at = position + found;
            var number = int.Parse(Encoding.ASCII.GetString(text, at + marker.Length, 10), CultureInfo.InvariantCulture);
            var (path, fragment) = _links[number];
            var replacement = Encoding.ASCII.GetBytes(PosFid(Locate(_byPath[path], fragment)));
            replacement.CopyTo(text, at);
            position = at + replacement.Length;
        }
    }

    // ---- Estilos, imágenes y fuentes ----

    private int AddFlow(byte[] data)
    {
        _flows.Add(data);
        return _flows.Count - 1;
    }

    private int CssFlow(string path)
    {
        if (_cssFlows.TryGetValue(path, out var flow)) return flow;
        var css = TextDecoding.Decode(book.Get(path)!.Data);
        flow = AddFlow(Utf8.GetBytes(ProcessCss(css, path, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { path })));
        _cssFlows[path] = flow;
        return flow;
    }

    // @import se mete dentro (el Kindle no lo sigue) y las url() pasan a ser imágenes y fuentes del libro.
    private string ProcessCss(string css, string basePath, HashSet<string> visiting)
    {
        css = Kf8Writer.CssCharset().Replace(css, "");
        css = Kf8Writer.CssImport().Replace(css, m =>
        {
            var target = BookPath.Resolve(basePath, m.Groups[1].Value).Path;
            if (!visiting.Add(target) || book.Get(target) is not { } resource) return "";
            return ProcessCss(TextDecoding.Decode(resource.Data), target, visiting);
        });
        return RewriteCssUrls(css, basePath);
    }

    private string RewriteCssUrls(string css, string basePath) => Kf8Writer.CssUrl().Replace(css, m =>
    {
        var href = m.Groups[2].Value.Trim();
        if (BookPath.IsData(href)) return EmbedData(href) is { } inner ? $"url({inner})" : m.Value;
        if (BookPath.IsExternal(href) || href.StartsWith('#') || href.StartsWith("kindle:", StringComparison.Ordinal)) return m.Value;
        var reference = Embed(BookPath.Resolve(basePath, href).Path);
        return reference is null ? m.Value : $"url({reference})";
    });

    private string? ImageReference(string path)
    {
        if (book.Get(path) is { MediaType: "image/svg+xml" } svg)
        {
            if (_svgImages.TryGetValue(path, out var known)) return known;
            _svgImages[path] = null; // Mientras se prepara (por si el SVG se enlaza a sí mismo).
            var element = HtmlParser.Parse(TextDecoding.Decode(svg.Data)).Descendants().FirstOrDefault(e => e.LocalName == "svg");
            string? reference = null;
            if (element is not null && SingleImage(element) is { } single)
            {
                // Un SVG que solo enmarca una imagen (una portada): la imagen misma, que todos los Kindle muestran.
                reference = SingleImageReference(single, path);
            }
            else if (element is not null)
            {
                PrepareSvg(element, path);
                reference = $"kindle:flow:{KindleIndex.ToBase32(AddFlow(XhtmlWriter.ToBytes(element)), 4)}?mime=image/svg+xml";
            }
            _svgImages[path] = reference;
            return reference;
        }
        return Embed(path);
    }

    // Añade una imagen o fuente como recurso del libro (una vez) y devuelve su referencia «kindle:embed».
    private string? Embed(string path)
    {
        if (_embedded.TryGetValue(path, out var known)) return known;
        string? reference = null;
        if (book.Get(path) is { } resource)
        {
            if (resource.IsImage) reference = AddImage(resource.Data);
            else if (resource.IsFont && FontFiles.ToSfnt(resource.Data) is { } font)
            {
                _resources.Add(FontRecord(font));
                var mime = font.AsSpan(0, 4).SequenceEqual("OTTO"u8) ? "application/vnd.ms-opentype" : "application/x-font-ttf";
                reference = $"kindle:embed:{KindleIndex.ToBase32(_resources.Count, 4)}?mime={mime}";
            }
            else if (resource.IsFont) Log.Debug($"Fuente no compatible con Kindle, se omite: {path}.");
        }
        _embedded[path] = reference;
        return reference;
    }

    // Una imagen metida en el propio XHTML o CSS («data:image/png;base64,…»): se añade como las demás.
    private string? EmbedData(string uri)
    {
        if (_embedded.TryGetValue(uri, out var known)) return known;
        var reference = BookPath.DataContent(uri) is { } data ? AddImage(data) : null;
        _embedded[uri] = reference;
        return reference;
    }

    // Una imagen como recurso del libro (pasada a un formato que lea el Kindle); null si no se puede.
    private string? AddImage(byte[] data)
    {
        if (BookImages.ForKindle(data) is not { } image) return null;
        _resources.Add(image.Data);
        return $"kindle:embed:{KindleIndex.ToBase32(_resources.Count, 4)}?mime={image.MediaType}";
    }

    private static byte[] FontRecord(byte[] font)
    {
        var compressed = new MemoryStream();
        using (var zlib = new ZLibStream(compressed, CompressionLevel.Optimal, leaveOpen: true)) zlib.Write(font);
        var output = new MemoryStream();
        output.Write("FONT"u8);
        KindleIndex.WriteUInt32(output, (uint)font.Length);
        KindleIndex.WriteUInt32(output, 1); // comprimida con zlib, sin ofuscar
        KindleIndex.WriteUInt32(output, 24);
        KindleIndex.WriteUInt32(output, 0);
        KindleIndex.WriteUInt32(output, 0);
        compressed.WriteTo(output);
        return output.ToArray();
    }

    // ---- Índice y guía ----

    private sealed class NcxNode(TocEntry entry, int depth, NcxNode? parent)
    {
        public TocEntry Entry { get; } = entry;
        public int Depth { get; } = depth;
        public NcxNode? Parent { get; } = parent;
        public List<NcxNode> Children { get; } = [];
        public int Index { get; set; }
        public Target Target { get; set; } = null!;
    }

    private List<TocEntry> TableOfContents()
    {
        static bool Valid(TocEntry entry, Dictionary<string, FileParts> files)
        {
            var hash = entry.Href.IndexOf('#');
            return files.ContainsKey(hash < 0 ? entry.Href : entry.Href[..hash]);
        }

        List<TocEntry> Clean(IEnumerable<TocEntry> entries)
        {
            var result = new List<TocEntry>();
            foreach (var entry in entries)
            {
                var children = Clean(entry.Children);
                if (!Valid(entry, _byPath))
                {
                    result.AddRange(children);
                    continue;
                }
                var copy = new TocEntry(entry.Title.Trim().Length > 0 ? entry.Title.Trim() : "—", entry.Href);
                copy.Children.AddRange(children);
                result.Add(copy);
            }
            return result;
        }

        var toc = Clean(book.Toc);
        if (toc.Count > 0) return toc;

        // Sin índice: uno con el primer título de cada capítulo.
        foreach (var file in _files)
        {
            if (file.Path == book.CoverPage) continue;
            var html = HtmlParser.Parse(TextDecoding.Decode(book.Get(file.Path)!.Data));
            var heading = HtmlParser.Body(html).Descendants().FirstOrDefault(e => e.LocalName is "h1" or "h2" or "h3")?.InnerText;
            heading = string.Join(' ', (heading ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            if (heading.Length > 0) toc.Add(new TocEntry(heading, file.Path));
        }
        if (toc.Count == 0) toc.Add(new TocEntry("Inicio", StartPath()));
        return toc;
    }

    private string StartPath()
    {
        if (book.Landmarks.FirstOrDefault(l => l.Type is "text" or "bodymatter") is { } text) return text.Href;
        return _files.FirstOrDefault(f => f.Path != book.CoverPage)?.Path ?? _files[0].Path;
    }

    private (List<byte[]> Records, int Cncx) BuildNcx(List<TocEntry> toc, int textLength)
    {
        // Por niveles (todos los del primer nivel, luego los del segundo…): así los hijos de cada entrada quedan seguidos.
        var nodes = new List<NcxNode>();
        var queue = new Queue<NcxNode>(toc.Select(e => new NcxNode(e, 0, null)));
        while (queue.Count > 0)
        {
            var node = queue.Dequeue();
            node.Index = nodes.Count;
            node.Target = Locate(node.Entry.Href);
            nodes.Add(node);
            node.Parent?.Children.Add(node);
            foreach (var child in node.Entry.Children) queue.Enqueue(new NcxNode(child, node.Depth + 1, node));
        }

        // Largo de cada entrada: hasta la siguiente del mismo nivel o superior, en orden de lectura.
        var reading = nodes.OrderBy(n => n.Target.Position).ThenBy(n => n.Depth).ToList();
        var cncx = new CncxBuilder();
        var width = Math.Max(2, (nodes.Count - 1).ToString("X", CultureInfo.InvariantCulture).Length);
        var entries = new List<IndexEntry>();
        foreach (var node in nodes)
        {
            var at = reading.IndexOf(node);
            var next = reading.Skip(at + 1).FirstOrDefault(n => n.Depth <= node.Depth && n.Target.Position > node.Target.Position);
            var length = (next?.Target.Position ?? textLength) - node.Target.Position;
            var entry = new IndexEntry(node.Index.ToString("X" + width, CultureInfo.InvariantCulture))
                .With(1, node.Target.Position)
                .With(2, Math.Max(0, length))
                .With(3, cncx.Add(node.Entry.Title))
                .With(4, node.Depth);
            if (node.Parent is not null) entry.With(21, node.Parent.Index);
            if (node.Children.Count > 0)
            {
                entry.With(22, node.Children[0].Index);
                entry.With(23, node.Children[^1].Index);
            }
            entry.With(6, node.Target.Fid, node.Target.Offset);
            entries.Add(entry);
        }
        IndexTag[] tags = [new(1, 1, 1), new(2, 1, 2), new(3, 1, 4), new(4, 1, 8), new(21, 1, 16), new(22, 1, 32), new(23, 1, 64), new(6, 2, 128)];
        var cncxRecords = cncx.Records();
        var records = KindleIndex.Build(tags, entries, cncxRecords.Count);
        records.AddRange(cncxRecords);
        return (records, cncxRecords.Count);
    }

    private List<byte[]> BuildGuide()
    {
        var titles = new Dictionary<string, string>
        {
            ["cover"] = "Portada", ["toc"] = "Índice", ["text"] = "Inicio", ["title-page"] = "Página de título",
            ["copyright-page"] = "Créditos", ["dedication"] = "Dedicatoria", ["preface"] = "Prefacio", ["foreword"] = "Prólogo",
            ["acknowledgements"] = "Agradecimientos", ["epigraph"] = "Epígrafe", ["colophon"] = "Colofón", ["index"] = "Índice alfabético",
            ["glossary"] = "Glosario", ["bibliography"] = "Bibliografía", ["loi"] = "Lista de ilustraciones", ["lot"] = "Lista de tablas",
        };
        var guide = new Dictionary<string, (string Title, string Href)>(StringComparer.Ordinal);
        foreach (var landmark in book.Landmarks)
        {
            var type = landmark.Type == "bodymatter" ? "text" : landmark.Type;
            if (!titles.TryGetValue(type, out var title) || guide.ContainsKey(type)) continue;
            var hash = landmark.Href.IndexOf('#');
            if (!_byPath.ContainsKey(hash < 0 ? landmark.Href : landmark.Href[..hash])) continue;
            guide[type] = (landmark.Title.Trim().Length > 0 ? landmark.Title.Trim() : title, landmark.Href);
        }
        if (!guide.ContainsKey("text")) guide["text"] = (titles["text"], StartPath());
        if (!guide.ContainsKey("cover") && book.CoverPage is { } coverPage && _byPath.ContainsKey(coverPage)) guide["cover"] = (titles["cover"], coverPage);

        var cncx = new CncxBuilder();
        var entries = new List<IndexEntry>();
        foreach (var (type, (title, href)) in guide.OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            var target = Locate(href);
            entries.Add(new IndexEntry(type).With(1, cncx.Add(title)).With(6, target.Fid, target.Offset));
        }
        var cncxRecords = cncx.Records();
        var records = KindleIndex.Build([new IndexTag(1, 1, 1), new IndexTag(6, 2, 2)], entries, cncxRecords.Count);
        records.AddRange(cncxRecords);
        return records;
    }

    // ---- El archivo ----

    private byte[] Assemble(string asin, string cdeType, int? coverIndex, int? thumbIndex)
    {
        var flow0Length = _flows[0].Length;
        var text = new MemoryStream();
        var fdst = new List<(int Start, int End)>();
        foreach (var flow in _flows)
        {
            var start = (int)text.Length;
            text.Write(flow);
            fdst.Add((start, (int)text.Length));
        }
        var fullText = text.ToArray();

        var records = new List<byte[]> { Array.Empty<byte>() };

        // Registros de texto de 4096 bytes comprimidos. Si uno acaba a mitad de un carácter, los bytes que faltan se
        // repiten al final (y el último byte dice cuántos son).
        var textBytes = 0;
        for (var position = 0; position < fullText.Length; position += TextRecordSize)
        {
            token.ThrowIfCancellationRequested();
            var end = Math.Min(position + TextRecordSize, fullText.Length);
            var overlap = new List<byte>();
            for (var k = end; k < fullText.Length && k < end + 3 && (fullText[k] & 0xC0) == 0x80; k++) overlap.Add(fullText[k]);
            var record = new MemoryStream();
            record.Write(PalmDoc.Compress(fullText.AsSpan(position, end - position)));
            record.Write(overlap.ToArray());
            record.WriteByte((byte)overlap.Count);
            records.Add(record.ToArray());
            textBytes += (int)record.Length;
        }
        var textRecords = records.Count - 1;
        if (textBytes % 4 != 0) records.Add(new byte[4 - textBytes % 4]);

        // Índices: trozos, esqueletos, guía e índice del libro
        var firstNonBook = records.Count;
        var chunkCncx = new CncxBuilder();
        var chunkEntries = new List<IndexEntry>();
        var skeletonEntries = new List<IndexEntry>();
        for (var f = 0; f < _files.Count; f++)
        {
            var file = _files[f];
            foreach (var chunk in file.Chunks)
            {
                chunkEntries.Add(new IndexEntry(chunk.InsertPosition.ToString("D10", CultureInfo.InvariantCulture))
                    .With(2, chunkCncx.Add($"P-//*[@aid='{chunk.ParentAid}']"))
                    .With(3, f)
                    .With(4, chunk.Fid)
                    .With(6, chunk.StartInFile, chunk.Data.Length));
            }
            var skeletonLength = (int)file.Skeleton.Length;
            skeletonEntries.Add(new IndexEntry("SKEL" + f.ToString("D10", CultureInfo.InvariantCulture))
                .With(1, file.Chunks.Count, file.Chunks.Count)
                .With(6, file.SkeletonStart, skeletonLength, file.SkeletonStart, skeletonLength));
        }
        var chunkCncxRecords = chunkCncx.Records();
        var chunkIndex = records.Count;
        records.AddRange(KindleIndex.Build([new IndexTag(2, 1, 1), new IndexTag(3, 1, 2), new IndexTag(4, 1, 4), new IndexTag(6, 2, 8)],
            chunkEntries, chunkCncxRecords.Count));
        records.AddRange(chunkCncxRecords);
        var skeletonIndex = records.Count;
        records.AddRange(KindleIndex.Build([new IndexTag(1, 1, 3), new IndexTag(6, 2, 12)], skeletonEntries, 0));
        var guideIndex = records.Count;
        records.AddRange(BuildGuide());
        var ncxIndex = records.Count;
        records.AddRange(BuildNcx(TableOfContents(), flow0Length).Records);

        // Recursos (imágenes y fuentes)
        var firstImage = records.Count;
        records.AddRange(_resources);

        // FDST (dónde empieza y acaba cada flujo), FLIS, FCIS y fin
        var fdstIndex = records.Count;
        var fdstRecord = new MemoryStream();
        fdstRecord.Write("FDST"u8);
        KindleIndex.WriteUInt32(fdstRecord, 12);
        KindleIndex.WriteUInt32(fdstRecord, (uint)fdst.Count);
        foreach (var (start, end) in fdst)
        {
            KindleIndex.WriteUInt32(fdstRecord, (uint)start);
            KindleIndex.WriteUInt32(fdstRecord, (uint)end);
        }
        records.Add(fdstRecord.ToArray());
        var flisIndex = records.Count;
        records.Add(Convert.FromHexString("464C4953000000080041000000000000FFFFFFFF000100030000000300000001FFFFFFFF"));
        var fcisIndex = records.Count;
        var fcis = Convert.FromHexString("46434953000000140000001000000002000000000000000000000000000000280000000000000028000000080001000100000000");
        KindleIndex.Put(fcis, 20, (uint)fullText.Length);
        records.Add(fcis);
        records.Add([0xE9, 0x8E, 0x0D, 0x0A]);

        // Comienzo de la lectura
        var startTarget = Locate(StartPath());

        // Datos del libro (EXTH)
        var metadata = book.Metadata;
        var exth = new List<(int, byte[])>();
        void Text(int type, string value)
        {
            if (!string.IsNullOrWhiteSpace(value)) exth.Add((type, Utf8.GetBytes(value.Trim())));
        }
        void Number(int type, uint value) => exth.Add((type, Kf8Writer.UInt32(value)));

        foreach (var author in metadata.Authors) Text(100, author);
        Text(101, metadata.Publisher);
        Text(103, metadata.Description);
        Text(104, metadata.Isbn);
        foreach (var subject in metadata.Subjects) Text(105, subject);
        Text(106, metadata.Date);
        Text(108, "Overhaul");
        Text(113, asin);
        Number(116, (uint)startTarget.Position);
        Number(125, (uint)_resources.Count);
        if (coverIndex is { } ci)
        {
            Text(129, $"kindle:embed:{KindleIndex.ToBase32(ci + 1, 4)}");
            Number(131, 0);
            Number(201, (uint)ci);
            if (thumbIndex is { } ti) Number(202, (uint)ti);
            Number(203, 0);
        }
        Number(204, 200); // Como kindlegen 2.9 para Windows: algunos Kindle se fían más de lo que creen hecho con él.
        Number(205, 2);
        Number(206, 9);
        Number(207, 0);
        Text(501, cdeType);
        Text(503, metadata.Title);
        var language = metadata.Language.Length > 0 ? metadata.Language : "es";
        Text(524, language);
        if (book.RightToLeft) Text(527, "rtl");
        Text(528, "true");
        Text(535, "0730-890adc2");
        var exthBytes = Kf8Writer.BuildExth(exth);

        // Registro 0: cabecera PalmDOC, cabecera MOBI (264 bytes), EXTH y el título completo
        var title = Utf8.GetBytes(metadata.Title.Length > 0 ? metadata.Title : "Libro");
        var record0 = new MemoryStream();
        var palm = new byte[16];
        palm[1] = 2; // compresión PalmDOC
        KindleIndex.Put(palm, 4, (uint)fullText.Length);
        palm[8] = (byte)(textRecords >> 8);
        palm[9] = (byte)textRecords;
        palm[10] = TextRecordSize >> 8;
        record0.Write(palm);

        var mobi = new byte[264];
        "MOBI"u8.CopyTo(mobi);
        void Put(int offset, uint value) => KindleIndex.Put(mobi, offset, value);
        Put(4, 264);
        Put(8, 2); // libro
        Put(12, 65001); // UTF-8
        Put(16, (uint)Random.Shared.Next());
        Put(20, 8);
        for (var o = 24; o < 64; o += 4) Put(o, 0xFFFFFFFF);
        Put(64, (uint)firstNonBook);
        Put(68, (uint)(16 + mobi.Length + exthBytes.Length));
        Put(72, (uint)title.Length);
        Put(76, Locale(language));
        Put(88, 8);
        Put(92, (uint)firstImage);
        Put(112, 0x50);
        Put(148, 0xFFFFFFFF);
        Put(152, 0xFFFFFFFF);
        Put(176, (uint)fdstIndex);
        Put(180, (uint)fdst.Count);
        Put(184, (uint)fcisIndex);
        Put(188, 1);
        Put(192, (uint)flisIndex);
        Put(196, 1);
        Put(208, 0xFFFFFFFF);
        Put(216, 0xFFFFFFFF);
        Put(220, 0xFFFFFFFF);
        Put(224, 1); // al final de cada registro de texto: solo los caracteres partidos
        Put(228, (uint)ncxIndex);
        Put(232, (uint)chunkIndex);
        Put(236, (uint)skeletonIndex);
        Put(240, 0xFFFFFFFF);
        Put(244, (uint)guideIndex);
        Put(248, 0xFFFFFFFF);
        Put(256, 0xFFFFFFFF);
        record0.Write(mobi);
        record0.Write(exthBytes);
        record0.Write(title);
        while (record0.Length % 4 != 0) record0.WriteByte(0);
        record0.Write(new byte[8192]); // Hueco como el de kindlegen, para poder cambiar los datos sin rehacer el libro.
        records[0] = record0.ToArray();

        return WritePdb(metadata.Title, records);
    }

    private static uint Locale(string language)
    {
        try { return (uint)(CultureInfo.GetCultureInfo(language).LCID & 0xFFFF); }
        catch (CultureNotFoundException) { return 0; }
    }

    private static byte[] WritePdb(string title, List<byte[]> records)
    {
        var output = new MemoryStream();
        var name = Regex.Replace(title.Normalize(NormalizationForm.FormD), "[^A-Za-z0-9-]+", "_").Trim('_');
        if (name.Length == 0) name = "Libro";
        var header = new byte[78];
        Encoding.ASCII.GetBytes(name[..Math.Min(31, name.Length)]).CopyTo(header, 0);
        var now = (uint)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        KindleIndex.Put(header, 36, now);
        KindleIndex.Put(header, 40, now);
        "BOOKMOBI"u8.CopyTo(header.AsSpan(60));
        KindleIndex.Put(header, 68, (uint)(2 * records.Count - 1));
        header[76] = (byte)(records.Count >> 8);
        header[77] = (byte)records.Count;
        output.Write(header);
        var offset = 78 + 8 * records.Count + 2;
        for (var i = 0; i < records.Count; i++)
        {
            KindleIndex.WriteUInt32(output, (uint)offset);
            KindleIndex.WriteUInt32(output, (uint)(2 * i) & 0xFFFFFF);
            offset += records[i].Length;
        }
        output.Write([0, 0]);
        foreach (var record in records) output.Write(record);
        return output.ToArray();
    }
}

/// <summary>Fuentes: el Kindle solo lee TrueType y OpenType; las WOFF se descomprimen a TrueType/OpenType.</summary>
public static class FontFiles
{
    public static byte[]? ToSfnt(byte[] data)
    {
        if (data.Length < 12) return null;
        var tag = data.AsSpan(0, 4);
        if (tag.SequenceEqual((ReadOnlySpan<byte>)[0, 1, 0, 0]) || tag.SequenceEqual("OTTO"u8) || tag.SequenceEqual("true"u8)) return data;
        if (!tag.SequenceEqual("wOFF"u8)) return null; // WOFF2 necesitaría Brotli y deshacer sus transformaciones
        try { return FromWoff(data); }
        catch (Exception ex) when (ex is InvalidDataException or ArgumentException or IndexOutOfRangeException or EndOfStreamException or OverflowException) { return null; }
    }

    private static byte[] FromWoff(byte[] woff)
    {
        if (woff.Length < 44) throw new InvalidDataException("WOFF incompleta.");
        var flavor = KindleIndex.Get(woff, 4);
        var count = (woff[12] << 8) | woff[13];
        var tables = new List<(uint Tag, uint Checksum, byte[] Data)>();
        for (var i = 0; i < count; i++)
        {
            var p = 44 + 20 * i;
            var tag = KindleIndex.Get(woff, p);
            var offset = (int)KindleIndex.Get(woff, p + 4);
            var compressedLength = (int)KindleIndex.Get(woff, p + 8);
            var length = (int)KindleIndex.Get(woff, p + 12);
            var checksum = KindleIndex.Get(woff, p + 16);
            // Una tabla no puede ser más grande que una fuente entera razonable (y un tamaño negativo es un archivo dañado).
            if (length is < 0 or > 50_000_000) throw new InvalidDataException("Tabla de WOFF dañada.");
            byte[] table;
            if (compressedLength < length)
            {
                using var zlib = new ZLibStream(new MemoryStream(woff, offset, compressedLength), CompressionMode.Decompress);
                table = new byte[length];
                zlib.ReadExactly(table);
            }
            else table = woff.AsSpan(offset, length).ToArray();
            tables.Add((tag, checksum, table));
        }

        var output = new MemoryStream();
        KindleIndex.WriteUInt32(output, flavor);
        var power = 1;
        var log = 0;
        while (power * 2 <= count)
        {
            power *= 2;
            log++;
        }
        KindleIndex.WriteUInt16(output, (ushort)count);
        KindleIndex.WriteUInt16(output, (ushort)(power * 16));
        KindleIndex.WriteUInt16(output, (ushort)log);
        KindleIndex.WriteUInt16(output, (ushort)(count * 16 - power * 16));
        var dataOffset = 12 + 16 * count;
        foreach (var (tag, checksum, table) in tables)
        {
            KindleIndex.WriteUInt32(output, tag);
            KindleIndex.WriteUInt32(output, checksum);
            KindleIndex.WriteUInt32(output, (uint)dataOffset);
            KindleIndex.WriteUInt32(output, (uint)table.Length);
            dataOffset += (table.Length + 3) & ~3;
        }
        foreach (var (_, _, table) in tables)
        {
            output.Write(table);
            while (output.Length % 4 != 0) output.WriteByte(0);
        }
        return output.ToArray();
    }
}
