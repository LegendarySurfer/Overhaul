using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace Overhaul.Services.Ebook;

/// <summary>Lee un EPUB (2 o 3): sus archivos, el orden de lectura, los datos, el índice y la portada.</summary>
public static class EpubReader
{
    private const string IdpfObfuscation = "http://www.idpf.org/2008/embedding";
    private const string AdobeObfuscation = "http://ns.adobe.com/pdf/enc#RC";

    public static BookContent Read(string path)
    {
        using var stream = File.OpenRead(path);
        return Read(stream);
    }

    public static BookContent Read(Stream stream)
    {
        ZipArchive zip;
        try { zip = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true); }
        catch (InvalidDataException) { throw new BookFormatException("El archivo no es un EPUB válido (no es un ZIP)."); }
        using (zip)
        {
            var entries = new Dictionary<string, ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in zip.Entries)
            {
                if (entry.FullName.EndsWith('/')) continue;
                entries.TryAdd(BookPath.Normalize(entry.FullName), entry);
            }

            byte[]? ReadEntry(string name)
            {
                if (!entries.TryGetValue(name, out var entry)) return null;
                using var s = entry.Open();
                using var buffer = new MemoryStream();
                s.CopyTo(buffer);
                return buffer.ToArray();
            }

            var container = ReadEntry("META-INF/container.xml") ?? throw new BookFormatException("El EPUB no tiene META-INF/container.xml.");
            var opfPath = LoadXml(container).Descendants().FirstOrDefault(e => e.Name.LocalName == "rootfile")?.Attribute("full-path")?.Value;
            if (opfPath is null) throw new BookFormatException("El EPUB no dice dónde está su OPF.");
            opfPath = BookPath.Normalize(opfPath);
            var opfData = ReadEntry(opfPath) ?? throw new BookFormatException($"Falta el archivo {opfPath} del EPUB.");
            var opf = LoadXml(opfData);

            var book = new BookContent();
            var protectedFonts = ReadEncryption(ReadEntry("META-INF/encryption.xml"), ReadEntry("META-INF/rights.xml") is not null);

            // Manifiesto
            var manifest = new Dictionary<string, (string Path, string MediaType, string Properties)>(StringComparer.Ordinal);
            foreach (var item in opf.Descendants().Where(e => e.Name.LocalName == "item"))
            {
                var id = item.Attribute("id")?.Value ?? "";
                var href = item.Attribute("href")?.Value;
                if (href is null || BookPath.IsExternal(href)) continue;
                var itemPath = BookPath.Resolve(opfPath, href).Path;
                var mediaType = (item.Attribute("media-type")?.Value ?? BookPath.MediaTypeOf(itemPath)).Trim().ToLowerInvariant();
                manifest.TryAdd(id, (itemPath, mediaType, item.Attribute("properties")?.Value ?? ""));
                var data = ReadEntry(itemPath);
                if (data is null) continue;
                if (protectedFonts.TryGetValue(itemPath, out var algorithm)) data = Deobfuscate(data, algorithm, opf);
                book.Add(new BookResource(itemPath, mediaType, data));
            }

            // Orden de lectura (lo no lineal, como notas sueltas, va al final)
            var spine = opf.Descendants().FirstOrDefault(e => e.Name.LocalName == "spine");
            var later = new List<string>();
            foreach (var itemref in spine?.Elements().Where(e => e.Name.LocalName == "itemref") ?? [])
            {
                if (!manifest.TryGetValue(itemref.Attribute("idref")?.Value ?? "", out var item) || !book.Resources.ContainsKey(item.Path)) continue;
                if (item.MediaType is not ("application/xhtml+xml" or "text/html")) continue;
                if (itemref.Attribute("linear")?.Value == "no") later.Add(item.Path);
                else book.Spine.Add(item.Path);
            }
            book.Spine.AddRange(later.Where(p => !book.Spine.Contains(p)));
            if (book.Spine.Count == 0) throw new BookFormatException("El EPUB no tiene ningún capítulo.");
            AddLinkedDocuments(book, manifest);
            book.RightToLeft = spine?.Attribute("page-progression-direction")?.Value == "rtl";

            ReadMetadata(opf, book.Metadata);
            book.CoverImage = FindCoverImage(opf, opfPath, manifest, book);
            book.CoverPage = FindCoverPage(opf, opfPath, book);

            // Índice: el de EPUB 3 (nav) o el de EPUB 2 (NCX)
            var nav = manifest.Values.FirstOrDefault(i => i.Properties.Split(' ').Contains("nav"));
            if (nav.Path is not null && book.Get(nav.Path) is { } navFile) ReadNav(navFile, book);
            if (book.Toc.Count == 0)
            {
                var ncxId = spine?.Attribute("toc")?.Value;
                var ncx = ncxId is not null && manifest.TryGetValue(ncxId, out var n) ? n.Path
                    : manifest.Values.FirstOrDefault(i => i.MediaType == "application/x-dtbncx+xml").Path;
                if (ncx is not null && book.Get(ncx) is { } ncxFile) ReadNcx(ncxFile, book);
            }

            // Guía de EPUB 2 (si el nav no traía puntos de referencia)
            if (book.Landmarks.Count == 0)
            {
                foreach (var reference in opf.Descendants().Where(e => e.Name.LocalName == "reference"))
                {
                    var type = reference.Attribute("type")?.Value?.Trim().ToLowerInvariant();
                    var href = reference.Attribute("href")?.Value;
                    if (string.IsNullOrEmpty(type) || string.IsNullOrEmpty(href)) continue;
                    var (target, fragment) = BookPath.Resolve(opfPath, href);
                    book.Landmarks.Add(new Landmark(type, reference.Attribute("title")?.Value ?? "", fragment is null ? target : $"{target}#{fragment}"));
                }
            }
            UseManifestCase(book);
            return book;
        }
    }

    /// <summary>
    /// Los HTML del manifiesto que no están en el orden de lectura pero a los que se enlaza (las notas de algunos EPUB 2)
    /// van al final, como lo no lineal: si no, sus enlaces se quedarían rotos y en AZW3 se perdería su contenido.
    /// </summary>
    private static void AddLinkedDocuments(BookContent book, Dictionary<string, (string Path, string MediaType, string Properties)> manifest)
    {
        var outside = manifest.Values
            .Where(i => i.MediaType is "application/xhtml+xml" or "text/html" && !i.Properties.Split(' ').Contains("nav") &&
                        book.Resources.ContainsKey(i.Path) && !book.Spine.Contains(i.Path, StringComparer.OrdinalIgnoreCase))
            .ToDictionary(i => i.Path, i => i.Path, StringComparer.OrdinalIgnoreCase);
        if (outside.Count == 0) return;
        var pending = new Queue<string>(book.Spine);
        while (pending.TryDequeue(out var path) && outside.Count > 0)
        {
            var html = HtmlParser.Parse(TextDecoding.Decode(book.Get(path)!.Data));
            foreach (var link in html.Descendants().Where(e => e.LocalName is "a" or "area"))
            {
                if (link.Get("href") is not { } href || href.StartsWith('#') || BookPath.IsExternal(href)) continue;
                if (!outside.Remove(BookPath.Resolve(path, href).Path, out var target)) continue;
                book.Spine.Add(target);
                pending.Enqueue(target);
            }
        }
    }

    /// <summary>
    /// Las rutas de la portada, el índice y la guía, con las mayúsculas del manifiesto. Un mismo archivo puede aparecer
    /// escrito de otra forma («Images/Cover.jpg» y «../images/cover.jpg»), y los lectores que distinguen mayúsculas (como
    /// el Kobo) no lo encontrarían.
    /// </summary>
    private static void UseManifestCase(BookContent book)
    {
        string? Canonical(string? path) => path is null ? null : book.Get(path)?.Path ?? path;
        string CanonicalHref(string href) => href.IndexOf('#') is var hash and >= 0 ? Canonical(href[..hash]) + href[hash..] : Canonical(href)!;
        void Toc(List<TocEntry> entries)
        {
            foreach (var entry in entries)
            {
                entry.Href = CanonicalHref(entry.Href);
                Toc(entry.Children);
            }
        }
        book.CoverImage = Canonical(book.CoverImage);
        book.CoverPage = Canonical(book.CoverPage);
        Toc(book.Toc);
        for (var i = 0; i < book.Landmarks.Count; i++) book.Landmarks[i] = book.Landmarks[i] with { Href = CanonicalHref(book.Landmarks[i].Href) };
    }

    /// <summary>
    /// Solo los datos y la portada (sin cargar el libro entero): para la biblioteca del lector. Si tiene DRM, HasDrm; si no
    /// se puede leer, null.
    /// </summary>
    public static (BookMetadata Metadata, bool HasDrm)? ReadInfo(Stream stream, out byte[]? cover)
    {
        cover = null;
        try
        {
            using var zip = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
            var entries = new Dictionary<string, ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in zip.Entries) entries.TryAdd(BookPath.Normalize(entry.FullName), entry);

            byte[]? ReadEntry(string name)
            {
                if (!entries.TryGetValue(name, out var entry) || entry.Length > 50_000_000) return null;
                using var s = entry.Open();
                using var buffer = new MemoryStream();
                s.CopyTo(buffer);
                return buffer.ToArray();
            }

            var container = ReadEntry("META-INF/container.xml");
            if (container is null) return null;
            var opfPath = LoadXml(container).Descendants().FirstOrDefault(e => e.Name.LocalName == "rootfile")?.Attribute("full-path")?.Value;
            if (opfPath is null || ReadEntry(BookPath.Normalize(opfPath)) is not { } opfData) return null;
            opfPath = BookPath.Normalize(opfPath);
            var opf = LoadXml(opfData);

            var metadata = new BookMetadata();
            ReadMetadata(opf, metadata);
            var hasDrm = false;
            try { ReadEncryption(ReadEntry("META-INF/encryption.xml"), entries.ContainsKey("META-INF/rights.xml")); }
            catch (BookFormatException) { hasDrm = true; }

            // La portada: la marcada como tal, la de <meta name="cover">, la primera imagen de la página de portada o una que se llame así.
            var items = opf.Descendants().Where(e => e.Name.LocalName == "item")
                .Select(e => (Id: e.Attribute("id")?.Value ?? "", Href: e.Attribute("href")?.Value, Properties: e.Attribute("properties")?.Value ?? "",
                    MediaType: e.Attribute("media-type")?.Value ?? ""))
                .Where(i => i.Href is not null && !BookPath.IsExternal(i.Href))
                .Select(i => (i.Id, Path: BookPath.Resolve(opfPath, i.Href!).Path, i.Properties, i.MediaType))
                .ToList();
            byte[]? Image(string? path) => path is not null && ReadEntry(path) is { } data && BookImages.Sniff(data) is not null ? data : null;

            cover = Image(items.FirstOrDefault(i => i.Properties.Split(' ').Contains("cover-image")).Path);
            var metaCover = opf.Descendants().FirstOrDefault(e => e.Name.LocalName == "meta" && e.Attribute("name")?.Value == "cover")?.Attribute("content")?.Value;
            if (cover is null && metaCover is not null)
            {
                cover = Image(items.FirstOrDefault(i => i.Id == metaCover).Path) ?? Image(BookPath.Resolve(opfPath, metaCover).Path);
            }
            if (cover is null)
            {
                var page = opf.Descendants().FirstOrDefault(e => e.Name.LocalName == "reference" &&
                                                                 e.Attribute("type")?.Value?.ToLowerInvariant() == "cover")?.Attribute("href")?.Value;
                var firstId = opf.Descendants().FirstOrDefault(e => e.Name.LocalName == "itemref")?.Attribute("idref")?.Value;
                var pagePath = page is not null ? BookPath.Resolve(opfPath, page).Path : items.FirstOrDefault(i => i.Id == firstId).Path;
                if (pagePath is not null && ReadEntry(pagePath) is { } pageData)
                {
                    foreach (var element in HtmlParser.Body(HtmlParser.Parse(TextDecoding.Decode(pageData))).Descendants())
                    {
                        var src = element.LocalName switch
                        {
                            "img" => element.Get("src"),
                            "image" => element.Get("xlink:href") ?? element.Get("href"),
                            _ => null,
                        };
                        if (src is not null && Image(BookPath.Resolve(pagePath, src).Path) is { } found)
                        {
                            cover = found;
                            break;
                        }
                    }
                }
            }
            cover ??= Image(items.FirstOrDefault(i => i.MediaType.StartsWith("image/", StringComparison.Ordinal) &&
                                                      (Path.GetFileNameWithoutExtension(i.Path).Contains("cover", StringComparison.OrdinalIgnoreCase) ||
                                                       Path.GetFileNameWithoutExtension(i.Path).Contains("portada", StringComparison.OrdinalIgnoreCase))).Path);
            return (metadata, hasDrm);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or XmlException or BookFormatException or ArgumentException)
        {
            return null;
        }
    }

    // ---- Datos ----

    private static void ReadMetadata(XDocument opf, BookMetadata metadata)
    {
        var meta = opf.Descendants().FirstOrDefault(e => e.Name.LocalName == "metadata");
        if (meta is null) return;
        var all = meta.Descendants().ToList();
        string Clean(string? text) => string.Join(' ', (text ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

        // EPUB 3 refina los datos con <meta refines="#id" property="…">
        string? Refine(XElement element, string property)
        {
            var id = element.Attribute("id")?.Value;
            if (id is null) return null;
            return all.FirstOrDefault(m => m.Name.LocalName == "meta" && m.Attribute("refines")?.Value == "#" + id &&
                                           m.Attribute("property")?.Value == property)?.Value;
        }

        var titles = all.Where(e => e.Name.LocalName == "title" && e.Name.NamespaceName.Contains("purl.org/dc", StringComparison.Ordinal)).ToList();
        var main = titles.FirstOrDefault(t => Refine(t, "title-type") == "main") ?? titles.FirstOrDefault();
        metadata.Title = Clean(main?.Value);

        foreach (var creator in all.Where(e => e.Name.LocalName == "creator"))
        {
            var role = creator.Attributes().FirstOrDefault(a => a.Name.LocalName == "role")?.Value ?? Refine(creator, "role");
            if (role is not null && role != "aut") continue;
            var name = Clean(creator.Value);
            if (name.Length == 0 || metadata.Authors.Contains(name)) continue;
            metadata.Authors.Add(name);
            metadata.AuthorSort ??= creator.Attributes().FirstOrDefault(a => a.Name.LocalName == "file-as")?.Value ?? Refine(creator, "file-as");
        }
        if (metadata.Authors.Count == 0)
        {
            foreach (var creator in all.Where(e => e.Name.LocalName == "creator").Take(1)) metadata.Authors.Add(Clean(creator.Value));
        }

        metadata.Language = Clean(all.FirstOrDefault(e => e.Name.LocalName == "language")?.Value);
        metadata.Publisher = Clean(all.FirstOrDefault(e => e.Name.LocalName == "publisher")?.Value);
        var description = all.FirstOrDefault(e => e.Name.LocalName == "description")?.Value ?? "";
        metadata.Description = Clean(description.Contains('<') ? HtmlParser.Parse(description, xml: false).InnerText : description);
        foreach (var subject in all.Where(e => e.Name.LocalName == "subject"))
        {
            var text = Clean(subject.Value);
            if (text.Length > 0 && !metadata.Subjects.Contains(text)) metadata.Subjects.Add(text);
        }
        var date = all.FirstOrDefault(e => e.Name.LocalName == "date" && e.Attributes().All(a => a.Name.LocalName != "event" || a.Value == "publication"));
        metadata.Date = Clean(date?.Value);

        var uniqueId = opf.Root?.Attribute("unique-identifier")?.Value;
        foreach (var identifier in all.Where(e => e.Name.LocalName == "identifier"))
        {
            var value = Clean(identifier.Value);
            var scheme = identifier.Attributes().FirstOrDefault(a => a.Name.LocalName == "scheme")?.Value ?? "";
            if (identifier.Attribute("id")?.Value == uniqueId) metadata.Identifier = value;
            var digits = new string(value.Where(c => char.IsDigit(c) || c is 'X' or 'x').ToArray());
            if (metadata.Isbn.Length == 0 && (scheme.Equals("ISBN", StringComparison.OrdinalIgnoreCase) || value.StartsWith("urn:isbn:", StringComparison.OrdinalIgnoreCase)) &&
                digits.Length is 10 or 13) metadata.Isbn = digits;
        }
    }

    // ---- Portada ----

    private static string? FindCoverImage(XDocument opf, string opfPath, Dictionary<string, (string Path, string MediaType, string Properties)> manifest, BookContent book)
    {
        bool IsImage(string? p) => p is not null && book.Get(p) is { IsImage: true };

        // EPUB 3: properties="cover-image"
        var epub3 = manifest.Values.FirstOrDefault(i => i.Properties.Split(' ').Contains("cover-image")).Path;
        if (IsImage(epub3)) return epub3;

        // EPUB 2: <meta name="cover" content="id"> (a veces con la ruta en vez del id)
        var metaCover = opf.Descendants().FirstOrDefault(e => e.Name.LocalName == "meta" && e.Attribute("name")?.Value == "cover")?.Attribute("content")?.Value;
        if (metaCover is not null)
        {
            if (manifest.TryGetValue(metaCover, out var item) && IsImage(item.Path)) return item.Path;
            var byPath = BookPath.Resolve(opfPath, metaCover).Path;
            if (IsImage(byPath)) return byPath;
        }

        // La primera imagen de la página de portada de la guía
        var page = FindCoverPage(opf, opfPath, book);
        if (page is not null && FirstImageOf(book, page) is { } fromPage) return fromPage;

        // Una imagen que se llame «cover»
        return manifest.Values
            .Where(i => IsImage(i.Path))
            .FirstOrDefault(i => Path.GetFileNameWithoutExtension(i.Path).Contains("cover", StringComparison.OrdinalIgnoreCase) ||
                                 Path.GetFileNameWithoutExtension(i.Path).Contains("portada", StringComparison.OrdinalIgnoreCase)).Path;
    }

    private static string? FindCoverPage(XDocument opf, string opfPath, BookContent book)
    {
        var guide = opf.Descendants().FirstOrDefault(e => e.Name.LocalName == "reference" &&
                                                          e.Attribute("type")?.Value?.ToLowerInvariant() == "cover")?.Attribute("href")?.Value;
        if (guide is not null)
        {
            var path = BookPath.Resolve(opfPath, guide).Path;
            if (book.Spine.FirstOrDefault(p => p.Equals(path, StringComparison.OrdinalIgnoreCase)) is { } inSpine) return inSpine;
        }
        // Si el primer capítulo es solo una imagen, es la portada.
        var first = book.Spine[0];
        if (book.Get(first) is not { } resource) return null;
        var body = HtmlParser.Body(HtmlParser.Parse(TextDecoding.Decode(resource.Data)));
        var images = body.Descendants().Count(e => e.LocalName is "img" or "image");
        return images == 1 && body.InnerText.Trim().Length < 40 ? first : null;
    }

    internal static string? FirstImageOf(BookContent book, string page)
    {
        if (book.Get(page) is not { } resource) return null;
        var html = HtmlParser.Parse(TextDecoding.Decode(resource.Data));
        foreach (var element in HtmlParser.Body(html).Descendants())
        {
            var src = element.LocalName switch
            {
                "img" => element.Get("src"),
                "image" => element.Get("xlink:href") ?? element.Get("href"),
                _ => null,
            };
            if (src is null) continue;
            var path = BookPath.Resolve(page, src).Path;
            if (book.Get(path) is { IsImage: true }) return path;
        }
        return null;
    }

    // ---- Índice ----

    private static void ReadNav(BookResource nav, BookContent book)
    {
        var html = HtmlParser.Parse(TextDecoding.Decode(nav.Data));
        foreach (var element in HtmlParser.Body(html).Descendants().Where(e => e.LocalName == "nav"))
        {
            var type = element.Get("epub:type") ?? "";
            var list = element.Children.OfType<HtmlElement>().FirstOrDefault(e => e.LocalName == "ol") ?? element.Find("ol");
            if (list is null) continue;
            if (type.Contains("toc", StringComparison.Ordinal) && book.Toc.Count == 0) ReadNavList(list, nav.Path, book.Toc);
            else if (type.Contains("landmarks", StringComparison.Ordinal))
            {
                foreach (var a in list.Descendants().Where(e => e.LocalName == "a" && e.Get("href") is not null))
                {
                    var landmark = (a.Get("epub:type") ?? "").Trim().ToLowerInvariant() switch
                    {
                        "cover" => "cover",
                        "toc" => "toc",
                        "bodymatter" or "text" => "text",
                        "titlepage" => "title-page",
                        "copyright-page" => "copyright-page",
                        "dedication" => "dedication",
                        "preface" => "preface",
                        "foreword" => "foreword",
                        "acknowledgments" or "acknowledgements" => "acknowledgements",
                        "epigraph" => "epigraph",
                        "colophon" => "colophon",
                        "index" => "index",
                        "glossary" => "glossary",
                        "bibliography" => "bibliography",
                        "loi" => "loi",
                        "lot" => "lot",
                        _ => null,
                    };
                    if (landmark is null) continue;
                    var (target, fragment) = BookPath.Resolve(nav.Path, a.Get("href")!);
                    book.Landmarks.Add(new Landmark(landmark, Squeeze(a.InnerText), fragment is null ? target : $"{target}#{fragment}"));
                }
            }
        }
    }

    private static void ReadNavList(HtmlElement list, string navPath, List<TocEntry> into)
    {
        foreach (var li in list.Children.OfType<HtmlElement>().Where(e => e.LocalName == "li"))
        {
            var link = li.Children.OfType<HtmlElement>().FirstOrDefault(e => e.LocalName is "a" or "span");
            var sub = li.Children.OfType<HtmlElement>().FirstOrDefault(e => e.LocalName == "ol");
            var title = Squeeze(link?.InnerText ?? "");
            var href = link?.Get("href");
            TocEntry? entry = null;
            if (href is not null && !BookPath.IsExternal(href))
            {
                var (target, fragment) = BookPath.Resolve(navPath, href);
                entry = new TocEntry(title, fragment is null ? target : $"{target}#{fragment}");
                into.Add(entry);
            }
            if (sub is null) continue;
            // Un título sin enlace con hijos: los hijos suben un nivel.
            ReadNavList(sub, navPath, entry?.Children ?? into);
        }
    }

    private static void ReadNcx(BookResource ncx, BookContent book)
    {
        XDocument doc;
        try { doc = LoadXml(ncx.Data); }
        catch (XmlException) { return; }
        var navMap = doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "navMap");
        if (navMap is null) return;

        void Walk(XElement parent, List<TocEntry> into)
        {
            foreach (var point in parent.Elements().Where(e => e.Name.LocalName == "navPoint"))
            {
                var title = Squeeze(point.Elements().FirstOrDefault(e => e.Name.LocalName == "navLabel")?.Value ?? "");
                var src = point.Elements().FirstOrDefault(e => e.Name.LocalName == "content")?.Attribute("src")?.Value;
                if (src is null || BookPath.IsExternal(src))
                {
                    Walk(point, into);
                    continue;
                }
                var (target, fragment) = BookPath.Resolve(ncx.Path, src);
                var entry = new TocEntry(title, fragment is null ? target : $"{target}#{fragment}");
                into.Add(entry);
                Walk(point, entry.Children);
            }
        }
        Walk(navMap, book.Toc);
    }

    private static string Squeeze(string text) => string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    // ---- Fuentes protegidas ----

    // Qué archivos llevan la ofuscación de fuentes (de IDPF o de Adobe), que no es DRM y se puede quitar. Si hay cifrado de
    // verdad (DRM), se avisa: no se puede convertir.
    private static Dictionary<string, string> ReadEncryption(byte[]? encryption, bool hasRights)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (encryption is null)
        {
            if (hasRights) throw new BookFormatException("Este libro tiene DRM (protección anticopia): no se puede convertir.");
            return result;
        }
        var doc = LoadXml(encryption);
        foreach (var data in doc.Descendants().Where(e => e.Name.LocalName == "EncryptedData"))
        {
            var algorithm = data.Descendants().FirstOrDefault(e => e.Name.LocalName == "EncryptionMethod")?.Attribute("Algorithm")?.Value ?? "";
            var uri = data.Descendants().FirstOrDefault(e => e.Name.LocalName == "CipherReference")?.Attribute("URI")?.Value;
            if (uri is null) continue;
            if (algorithm is not (IdpfObfuscation or AdobeObfuscation))
            {
                throw new BookFormatException("Este libro tiene DRM (protección anticopia): no se puede convertir.");
            }
            result[BookPath.Normalize(Uri.UnescapeDataString(uri))] = algorithm;
        }
        return result;
    }

    private static byte[] Deobfuscate(byte[] data, string algorithm, XDocument opf)
    {
        var uniqueId = opf.Root?.Attribute("unique-identifier")?.Value;
        var identifiers = opf.Descendants().Where(e => e.Name.LocalName == "identifier").ToList();
        var identifier = (identifiers.FirstOrDefault(e => e.Attribute("id")?.Value == uniqueId) ?? identifiers.FirstOrDefault())?.Value ?? "";
        byte[] key;
        int length;
        if (algorithm == IdpfObfuscation)
        {
            key = SHA1.HashData(Encoding.UTF8.GetBytes(new string(identifier.Where(c => !char.IsWhiteSpace(c)).ToArray())));
            length = 1040;
        }
        else
        {
            // Adobe: la clave es el UUID del libro (urn:uuid:…) en bytes.
            var uuid = identifiers.Select(e => e.Value.Trim()).FirstOrDefault(v => v.StartsWith("urn:uuid:", StringComparison.OrdinalIgnoreCase));
            var hex = new string((uuid ?? identifier).Replace("urn:uuid:", "", StringComparison.OrdinalIgnoreCase).Where(Uri.IsHexDigit).ToArray());
            if (hex.Length < 32) return data;
            key = Convert.FromHexString(hex[..32]);
            length = 1024;
        }
        var result = (byte[])data.Clone();
        for (var i = 0; i < Math.Min(length, result.Length); i++) result[i] ^= key[i % key.Length];
        return result;
    }

    internal static XDocument LoadXml(byte[] data)
    {
        var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null };
        try
        {
            using var reader = XmlReader.Create(new MemoryStream(data), settings);
            return XDocument.Load(reader);
        }
        catch (XmlException)
        {
            // Algunos OPF traen entidades de HTML (&nbsp;…): se pasan a caracteres y se vuelve a intentar.
            var text = TextDecoding.Decode(data);
            var fixedText = System.Text.RegularExpressions.Regex.Replace(text, "&([A-Za-z][A-Za-z0-9]*);", m =>
                m.Groups[1].Value is "amp" or "lt" or "gt" or "quot" or "apos" ? m.Value : XhtmlWriter.Escape(HtmlParser.Decode(m.Value, 0, m.Value.Length), false));
            using var reader = XmlReader.Create(new StringReader(fixedText), settings);
            return XDocument.Load(reader);
        }
    }
}
