using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;

namespace Overhaul.Services.Ebook;

/// <summary>
/// Pasa un libro de Kindle (AZW3, o la parte KF8 de un MOBI) a libro editable, para convertirlo a EPUB: sus capítulos,
/// estilos, imágenes, fuentes, índice y portada, con los enlaces internos («kindle:pos») vueltos a su destino.
/// </summary>
public static partial class KindleToBook
{
    public static BookContent Read(string path, CancellationToken token = default)
    {
        using var stream = File.OpenRead(path);
        MobiReader.Kf8Content kf8;
        try
        {
            kf8 = MobiReader.ReadKf8(stream);
        }
        catch (BookFormatException ex) when (ex.Message.Contains("antiguo", StringComparison.Ordinal))
        {
            throw new BookFormatException("Este MOBI es del formato antiguo (anterior a KF8) y no se puede convertir. A un Kindle sí se puede copiar tal cual.");
        }
        return Convert(kf8, token);
    }

    private sealed record Target(int File, int Offset);

    public static BookContent Convert(MobiReader.Kf8Content kf8, CancellationToken token = default)
    {
        var book = new BookContent();
        var header = kf8.Header;

        // Recursos: imágenes y fuentes, por su número (desde 1, como en «kindle:embed:0001»)
        var resources = new Dictionary<int, string>();
        for (var i = 0; i < kf8.Resources.Count; i++)
        {
            var record = kf8.Resources[i];
            string? path = null;
            if (record.Length > 24 && record.AsSpan(0, 4).SequenceEqual("FONT"u8) && ReadFont(record) is { } font)
            {
                path = $"fonts/fuente{i + 1:D3}{(font.AsSpan(0, 4).SequenceEqual("OTTO"u8) ? ".otf" : ".ttf")}";
                book.Add(new BookResource(path, BookPath.MediaTypeOf(path), font));
            }
            else if (BookImages.Sniff(record) is { } type)
            {
                path = $"images/imagen{i + 1:D3}{type switch { "image/jpeg" => ".jpg", "image/png" => ".png", "image/gif" => ".gif", _ => ".img" }}";
                book.Add(new BookResource(path, type, record));
            }
            if (path is not null) resources[i + 1] = path;
        }

        // Flujos: el 0 es el texto; el resto, hojas de estilo o SVG.
        var flows = new Dictionary<int, string>();
        for (var i = 1; i < kf8.Flows.Count; i++)
        {
            var text = Encoding.UTF8.GetString(kf8.Flows[i]);
            var isSvg = text.TrimStart().StartsWith("<svg", StringComparison.OrdinalIgnoreCase) || text.TrimStart().StartsWith("<?xml", StringComparison.Ordinal);
            var path = isSvg ? $"images/flujo{i:D3}.svg" : $"styles/flujo{i:D3}.css";
            flows[i] = path;
            if (!isSvg)
            {
                text = EmbedLink().Replace(text, m => resources.TryGetValue(KindleIndex.FromBase32(m.Groups[1].Value), out var r) ? BookPath.Relative(path, r) : "");
            }
            book.Add(new BookResource(path, isSvg ? "image/svg+xml" : "text/css", Encoding.UTF8.GetBytes(text)));
        }

        // Capítulos: dónde empieza cada uno en el texto (para resolver los enlaces por posición)
        var files = kf8.Files.Select(Encoding.UTF8.GetBytes).ToList();
        var starts = kf8.Skeletons.Select(s => s.Value(6, 0)).ToList();
        var paths = Enumerable.Range(0, files.Count).Select(i => $"text/parte{i + 1:D4}.xhtml").ToList();
        var marked = files.Select(_ => new HashSet<string>(StringComparer.Ordinal)).ToList();

        // El destino de una posición: el id (o aid) de la etiqueta que hay ahí o justo antes.
        string? Resolve(int position)
        {
            var file = -1;
            for (var i = 0; i < files.Count; i++)
            {
                if (position >= starts[i] && position < starts[i] + files[i].Length) file = i;
            }
            if (file < 0) return null;
            var data = files[file];
            var offset = Math.Clamp(position - starts[file], 0, data.Length - 1);
            var close = Array.IndexOf(data, (byte)'>', offset);
            var open = Array.IndexOf(data, (byte)'<', offset);
            // Dentro de una etiqueta o justo en su «<»: cuenta esa etiqueta.
            var end = open == offset || (close >= 0 && (open < 0 || close < open)) ? close + 1 : offset;
            if (end <= 0) end = offset;
            end = Math.Min(end, data.Length);
            // Hacia atrás, etiqueta a etiqueta, hasta la primera de apertura con id o aid (casi siempre la más cercana).
            // Leer todo lo anterior en cada enlace tardaba minutos en los libros con miles de notas.
            for (var lt = Array.LastIndexOf(data, (byte)'<', end - 1); lt >= 0; lt = lt > 0 ? Array.LastIndexOf(data, (byte)'<', lt - 1) : -1)
            {
                var gt = Array.IndexOf(data, (byte)'>', lt);
                if (gt < 0 || gt >= end) continue;
                var tag = Encoding.UTF8.GetString(data, lt, gt - lt + 1);
                if (!StartTag().IsMatch(tag)) continue;
                if (IdAttribute().Match(tag) is { Success: true } id) return $"{paths[file]}#{id.Groups[2].Value}";
                if (AidAttribute().Match(tag) is { Success: true } aid)
                {
                    marked[file].Add(aid.Groups[2].Value);
                    return $"{paths[file]}#aid-{aid.Groups[2].Value}";
                }
            }
            return paths[file];
        }

        string? PosFid(int fid, int offset) =>
            fid >= 0 && fid < kf8.Chunks.Count && int.TryParse(kf8.Chunks[fid].Key, out var insert) ? Resolve(insert + offset) : null;

        // Primero los enlaces (para saber qué aid hay que convertir en id) y después cada capítulo.
        var parsed = new List<HtmlElement>();
        foreach (var file in kf8.Files)
        {
            token.ThrowIfCancellationRequested();
            var html = HtmlParser.Parse(file);
            foreach (var element in html.Descendants())
            {
                if (element.LocalName is "a" or "area" && element.Get("href") is { } href && PosLink().Match(href) is { Success: true } link)
                {
                    var target = PosFid(KindleIndex.FromBase32(link.Groups[1].Value), KindleIndex.FromBase32(link.Groups[2].Value));
                    if (target is null) element.RemoveAttribute("href");
                    else element.Set("href", target);
                }
            }
            parsed.Add(html);
        }

        for (var i = 0; i < parsed.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            var html = parsed[i];
            var path = paths[i];
            html.Set("xmlns", "http://www.w3.org/1999/xhtml");
            foreach (var element in html.Descendants())
            {
                if (element.Get("aid") is { } aid)
                {
                    if (marked[i].Contains(aid) && element.Get("id") is null) element.Set("id", $"aid-{aid}");
                    element.RemoveAttribute("aid");
                }
                foreach (var attribute in element.Attributes.ToList())
                {
                    if (attribute.Name.StartsWith("data-Amzn", StringComparison.OrdinalIgnoreCase)) element.Attributes.Remove(attribute);
                }
                // Enlaces ya resueltos: relativos a este capítulo
                if (element.LocalName is "a" or "area" && element.Get("href") is { } href && href.StartsWith("text/", StringComparison.Ordinal))
                {
                    var hash = href.IndexOf('#');
                    var file = hash < 0 ? href : href[..hash];
                    element.Set("href", file == path ? (hash < 0 ? Path.GetFileName(file) : href[hash..]) : BookPath.Relative(path, file) + (hash < 0 ? "" : href[hash..]));
                }
                foreach (var name in new[] { "src", "href", "xlink:href" })
                {
                    if (element.Get(name) is not { } value) continue;
                    if (EmbedLink().Match(value) is { Success: true } embed)
                    {
                        if (resources.TryGetValue(KindleIndex.FromBase32(embed.Groups[1].Value), out var resource)) element.Set(name, BookPath.Relative(path, resource));
                        else if (element.LocalName == "img") element.Remove();
                    }
                    else if (FlowLink().Match(value) is { Success: true } flow && flows.TryGetValue(KindleIndex.FromBase32(flow.Groups[1].Value), out var flowPath))
                    {
                        element.Set(name, BookPath.Relative(path, flowPath));
                    }
                }
                if (element.Get("style") is { } style && style.Contains("kindle:", StringComparison.Ordinal))
                {
                    element.Set("style", EmbedLink().Replace(style, m =>
                        resources.TryGetValue(KindleIndex.FromBase32(m.Groups[1].Value), out var r) ? BookPath.Relative(path, r) : ""));
                }
            }
            book.Add(new BookResource(path, "application/xhtml+xml", [.. "<?xml version=\"1.0\" encoding=\"utf-8\"?>\n<!DOCTYPE html>\n"u8, .. XhtmlWriter.ToBytes(html)]));
            book.Spine.Add(path);
        }
        if (book.Spine.Count == 0) throw new BookFormatException("El libro de Kindle no tiene texto.");

        // Índice. Las entradas suelen ir por niveles (primero todas las de nivel 0, luego sus hijas…): cada una dice quién
        // es su madre (etiqueta 21). Si no lo dice, se anida por profundidad en el orden en que vienen.
        var nodes = new TocEntry?[kf8.Ncx.Count];
        var hasParents = kf8.Ncx.Any(e => e.Values.ContainsKey(21));
        var stack = new List<(int Depth, TocEntry Entry)>();
        for (var i = 0; i < kf8.Ncx.Count; i++)
        {
            var entry = kf8.Ncx[i];
            var label = kf8.NcxStrings.GetValueOrDefault(entry.Value(3), "").Trim();
            var target = entry.Values.ContainsKey(6) ? PosFid(entry.Value(6, 0), entry.Value(6, 1)) : entry.Value(1) >= 0 ? Resolve(entry.Value(1)) : null;
            if (label.Length == 0 || target is null) continue;
            var toc = nodes[i] = new TocEntry(label, target);
            if (hasParents)
            {
                var parent = entry.Value(21);
                (parent >= 0 && parent < i && nodes[parent] is { } mother ? mother.Children : book.Toc).Add(toc);
                continue;
            }
            var depth = Math.Max(0, entry.Value(4));
            while (stack.Count > 0 && stack[^1].Depth >= depth) stack.RemoveAt(stack.Count - 1);
            (stack.Count > 0 ? stack[^1].Entry.Children : book.Toc).Add(toc);
            stack.Add((depth, toc));
        }

        // Datos y portada
        var metadata = book.Metadata;
        metadata.Title = header.Text(503) is { Length: > 0 } title ? title : header.FullName;
        foreach (var author in header.Texts(100).SelectMany(a => a.Split([" & ", ";"], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)))
        {
            if (!metadata.Authors.Contains(author)) metadata.Authors.Add(author);
        }
        metadata.Language = header.Text(524) ?? "";
        metadata.Publisher = header.Text(101) ?? "";
        metadata.Description = header.Text(103) is { } description && description.Contains('<')
            ? HtmlParser.Parse(description, xml: false).InnerText.Trim()
            : header.Text(103) ?? "";
        metadata.Isbn = header.Text(104) ?? "";
        metadata.Date = header.Text(106) ?? "";
        metadata.Subjects.AddRange(header.Texts(105));
        metadata.Identifier = header.Text(113) ?? header.Text(504) ?? "";
        book.RightToLeft = header.Text(527) == "rtl";
        if (header.Number(201) is { } coverIndex && coverIndex >= 0 && resources.TryGetValue(coverIndex + 1, out var cover)) book.CoverImage = cover;

        // Si el primer capítulo es solo la portada, es la página de portada.
        if (book.CoverImage is not null)
        {
            var body = HtmlParser.Body(parsed[0]);
            if (body.InnerText.Trim().Length < 40 && body.Descendants().Count(e => e.LocalName is "img" or "image") == 1) book.CoverPage = book.Spine[0];
        }
        return book;
    }

    // Fuentes de KF8: «FONT», tamaño, opciones (1 = comprimida con zlib, 2 = ofuscada), inicio de datos, y la clave XOR.
    private static byte[]? ReadFont(byte[] record)
    {
        var size = (int)KindleIndex.Get(record, 4);
        var flags = KindleIndex.Get(record, 8);
        var dataStart = (int)KindleIndex.Get(record, 12);
        var keyLength = (int)KindleIndex.Get(record, 16);
        var keyStart = (int)KindleIndex.Get(record, 20);
        if (dataStart <= 0 || dataStart > record.Length) return null;
        var data = record[dataStart..];
        // Con valores dañados no se sale del registro: la clave, dentro de él; el tamaño, como mucho el de una fuente grande.
        if ((flags & 2) != 0 && keyLength > 0 && keyStart >= 0 && keyStart <= record.Length - keyLength)
        {
            var key = record.AsSpan(keyStart, keyLength);
            for (var i = 0; i < Math.Min(1040, data.Length); i++) data[i] ^= key[i % keyLength];
        }
        if ((flags & 1) != 0)
        {
            try
            {
                using var input = new ZLibStream(new MemoryStream(data), CompressionMode.Decompress);
                using var output = new MemoryStream(size is > 0 and <= 50_000_000 ? size : 0);
                input.CopyTo(output);
                data = output.ToArray();
            }
            catch (InvalidDataException)
            {
                return null;
            }
        }
        return data;
    }

    [GeneratedRegex(@"kindle:pos:fid:([0-9A-Va-v]{4}):off:([0-9A-Va-v]{10})")]
    private static partial Regex PosLink();

    [GeneratedRegex(@"kindle:embed:([0-9A-Va-v]{4})(\?mime=[^""')\s]*)?")]
    private static partial Regex EmbedLink();

    [GeneratedRegex(@"kindle:flow:([0-9A-Va-v]{4})(\?mime=[^""')\s]*)?")]
    private static partial Regex FlowLink();

    [GeneratedRegex(@"<[A-Za-z][^>]*>")]
    private static partial Regex StartTag();

    [GeneratedRegex(@"\sid\s*=\s*(['""])([^'""]*)\1", RegexOptions.IgnoreCase)]
    private static partial Regex IdAttribute();

    [GeneratedRegex(@"\said\s*=\s*(['""])([^'""]*)\1", RegexOptions.IgnoreCase)]
    private static partial Regex AidAttribute();
}
