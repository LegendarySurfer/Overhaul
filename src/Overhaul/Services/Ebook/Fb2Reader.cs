using System.IO;
using System.Xml;
using System.Xml.Linq;

namespace Overhaul.Services.Ebook;

/// <summary>Pasa un libro FictionBook (.fb2) a libro: secciones como capítulos, notas al final, imágenes y portada.</summary>
public static class Fb2Reader
{
    public static BookContent Read(string path)
    {
        XDocument document;
        try
        {
            using var stream = File.OpenRead(path);
            document = XDocument.Load(XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null }));
        }
        catch (XmlException ex)
        {
            throw new BookFormatException($"El FB2 está dañado: {ex.Message}");
        }
        var root = document.Root ?? throw new BookFormatException("El FB2 está vacío.");
        return new Converter(root).Convert();
    }

    private static IEnumerable<XElement> Children(XElement element, string name) => element.Elements().Where(e => e.Name.LocalName == name);

    private static XElement? Child(XElement? element, string name) => element?.Elements().FirstOrDefault(e => e.Name.LocalName == name);

    private static string Clean(string? text) => string.Join(' ', (text ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    // El enlace de una imagen o de un «a» (l:href, con cualquier prefijo).
    private static string? Href(XElement element) => element.Attributes().FirstOrDefault(a => a.Name.LocalName == "href")?.Value;

    private sealed class Converter(XElement root)
    {
        private readonly BookBuilder builder = new();
        private readonly Dictionary<string, byte[]> binaries = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> images = new(StringComparer.Ordinal);
        private readonly HashSet<string> referenced = new(StringComparer.Ordinal);

        public BookContent Convert()
        {
            foreach (var binary in Children(root, "binary"))
            {
                var id = binary.Attribute("id")?.Value;
                if (id is null) continue;
                try { binaries[id] = System.Convert.FromBase64String(binary.Value.Trim()); }
                catch (FormatException) { }
            }

            var info = Child(Child(root, "description"), "title-info");
            var metadata = builder.Metadata;
            metadata.Title = Clean(Child(info, "book-title")?.Value);
            foreach (var author in info is null ? [] : Children(info, "author"))
            {
                var first = Clean(Child(author, "first-name")?.Value);
                var middle = Clean(Child(author, "middle-name")?.Value);
                var last = Clean(Child(author, "last-name")?.Value);
                var name = Clean($"{first} {middle} {last}");
                if (name.Length == 0) name = Clean(Child(author, "nickname")?.Value);
                if (name.Length == 0 || metadata.Authors.Contains(name)) continue;
                metadata.Authors.Add(name);
                if (metadata.AuthorSort is null && last.Length > 0) metadata.AuthorSort = Clean($"{last}, {first} {middle}");
            }
            metadata.Language = Clean(Child(info, "lang")?.Value);
            metadata.Description = Clean(Child(info, "annotation")?.Value);
            foreach (var genre in info is null ? [] : Children(info, "genre")) metadata.Subjects.Add(Clean(genre.Value));
            metadata.Date = Clean(Child(info, "date")?.Value);
            var publish = Child(Child(root, "description"), "publish-info");
            metadata.Publisher = Clean(Child(publish, "publisher")?.Value);
            var isbn = new string(Clean(Child(publish, "isbn")?.Value).Where(c => char.IsDigit(c) || c is 'X' or 'x').ToArray());
            if (isbn.Length is 10 or 13) metadata.Isbn = isbn;

            if (Child(Child(info, "coverpage"), "image") is { } coverImage && Binary(Href(coverImage)) is { } cover) builder.SetCover(cover);

            var bodies = Children(root, "body").ToList();
            var main = bodies.FirstOrDefault(b => b.Attribute("name") is null) ?? bodies.FirstOrDefault();
            if (main is null) throw new BookFormatException("El FB2 no tiene texto.");
            foreach (var a in root.Descendants().Where(e => e.Name.LocalName == "a"))
            {
                if (Href(a) is { } href && href.StartsWith('#')) referenced.Add(href[1..]);
            }

            // Lo que hay antes de las secciones (título del libro, epígrafes…) va en una primera página.
            var opening = builder.NewChapter();
            foreach (var element in main.Elements())
            {
                if (element.Name.LocalName == "section") Section(element, builder.NewChapter(), 1);
                else Block(element, opening, 1);
            }

            // Notas (y comentarios) al final
            foreach (var notes in bodies.Where(b => b != main))
            {
                var chapter = builder.NewChapter();
                var title = Child(notes, "title");
                chapter.Append(BookBuilder.Element("h1", title is null ? "Notas" : Clean(title.Value)));
                foreach (var section in Children(notes, "section")) Note(section, chapter);
            }
            return builder.Build();
        }

        private byte[]? Binary(string? href) =>
            href is not null && href.StartsWith('#') && binaries.TryGetValue(href[1..], out var data) ? data : null;

        private string? ImageSource(XElement image)
        {
            var href = Href(image);
            if (href is null) return null;
            if (images.TryGetValue(href, out var src)) return src;
            src = Binary(href) is { } data ? builder.AddImage(data) : null;
            if (src is not null) images[href] = src;
            return src;
        }

        private void Section(XElement section, HtmlElement into, int depth)
        {
            if (section.Attribute("id")?.Value is { } id && referenced.Contains(id))
            {
                var anchor = new HtmlElement("div");
                anchor.Set("id", id);
                into.Append(anchor);
            }
            foreach (var element in section.Elements())
            {
                if (element.Name.LocalName == "section") Section(element, into, depth + 1);
                else Block(element, into, depth);
            }
        }

        private void Block(XElement element, HtmlElement into, int depth)
        {
            switch (element.Name.LocalName)
            {
                case "title":
                {
                    var heading = new HtmlElement($"h{Math.Min(depth, 6)}");
                    var first = true;
                    foreach (var p in Children(element, "p"))
                    {
                        if (!first) heading.Append(new HtmlElement("br"));
                        Inline(p, heading);
                        first = false;
                    }
                    if (heading.InnerText.Trim().Length > 0) into.Append(heading);
                    break;
                }
                case "p":
                {
                    var p = new HtmlElement("p");
                    Identify(element, p);
                    Inline(element, p);
                    into.Append(p);
                    break;
                }
                case "subtitle":
                {
                    var p = BookBuilder.Element("p", null, "centrado");
                    var strong = new HtmlElement("strong");
                    Inline(element, strong);
                    p.Append(strong);
                    into.Append(p);
                    break;
                }
                case "empty-line":
                    into.Append(BookBuilder.Element("p", " ", "espacio"));
                    break;
                case "image":
                    if (ImageSource(element) is { } src)
                    {
                        var p = BookBuilder.Element("p", null, "imagen");
                        var img = new HtmlElement("img");
                        img.Set("src", src);
                        img.Set("alt", element.Attribute("alt")?.Value ?? "");
                        p.Append(img);
                        into.Append(p);
                    }
                    break;
                case "epigraph" or "poem" or "cite" or "annotation" or "stanza":
                {
                    var container = element.Name.LocalName == "cite" ? new HtmlElement("blockquote")
                        : BookBuilder.Element("div", null, element.Name.LocalName switch { "epigraph" => "epigrafe", "poem" or "stanza" => "poema", _ => "anotacion" });
                    Identify(element, container);
                    foreach (var child in element.Elements())
                    {
                        switch (child.Name.LocalName)
                        {
                            case "v":
                                var line = new HtmlElement("p");
                                Inline(child, line);
                                container.Append(line);
                                break;
                            case "text-author":
                                var author = BookBuilder.Element("p", null, "autor-cita");
                                Inline(child, author);
                                container.Append(author);
                                break;
                            case "title":
                                var title = new HtmlElement("p");
                                var strong = new HtmlElement("strong");
                                foreach (var p in Children(child, "p")) Inline(p, strong);
                                title.Append(strong);
                                container.Append(title);
                                break;
                            case "date":
                                container.Append(BookBuilder.Element("p", Clean(child.Value), "derecha"));
                                break;
                            case "stanza":
                                foreach (var v in child.Elements())
                                {
                                    var verse = new HtmlElement("p");
                                    Inline(v, verse);
                                    container.Append(verse);
                                }
                                container.Append(BookBuilder.Element("p", " ", "espacio"));
                                break;
                            default:
                                Block(child, container, depth);
                                break;
                        }
                    }
                    into.Append(container);
                    break;
                }
                case "table":
                {
                    var table = new HtmlElement("table");
                    foreach (var row in Children(element, "tr"))
                    {
                        var tr = new HtmlElement("tr");
                        foreach (var cell in row.Elements())
                        {
                            var td = new HtmlElement(cell.Name.LocalName == "th" ? "th" : "td");
                            if (cell.Attribute("colspan")?.Value is { } colspan) td.Set("colspan", colspan);
                            if (cell.Attribute("rowspan")?.Value is { } rowspan) td.Set("rowspan", rowspan);
                            Inline(cell, td);
                            tr.Append(td);
                        }
                        table.Append(tr);
                    }
                    into.Append(table);
                    break;
                }
                case "text-author":
                {
                    var p = BookBuilder.Element("p", null, "autor-cita");
                    Inline(element, p);
                    into.Append(p);
                    break;
                }
            }
        }

        private void Identify(XElement source, HtmlElement target)
        {
            if (source.Attribute("id")?.Value is { } id && referenced.Contains(id)) target.Set("id", id);
        }

        private void Inline(XElement source, HtmlElement into)
        {
            foreach (var node in source.Nodes())
            {
                if (node is XText text)
                {
                    into.Append(new HtmlText(text.Value));
                    continue;
                }
                if (node is not XElement element) continue;
                HtmlElement? wrapper = element.Name.LocalName switch
                {
                    "strong" => new HtmlElement("strong"),
                    "emphasis" => new HtmlElement("em"),
                    "strikethrough" => BookBuilder.Element("span", null).With("style", "text-decoration: line-through"),
                    "sub" => new HtmlElement("sub"),
                    "sup" => new HtmlElement("sup"),
                    "code" => new HtmlElement("code"),
                    "style" => new HtmlElement("span"),
                    "a" => new HtmlElement("a"),
                    _ => null,
                };
                if (element.Name.LocalName == "image")
                {
                    if (ImageSource(element) is { } src)
                    {
                        var img = new HtmlElement("img");
                        img.Set("src", src);
                        img.Set("alt", "");
                        into.Append(img);
                    }
                    continue;
                }
                if (wrapper is null)
                {
                    Inline(element, into);
                    continue;
                }
                if (element.Name.LocalName == "a" && Href(element) is { } href)
                {
                    wrapper.Set("href", href);
                    // Llamada a nota: con número volado y un id para poder volver desde la nota.
                    if (element.Attribute("type")?.Value == "note" && href.StartsWith('#'))
                    {
                        var back = $"llamada-{href[1..]}";
                        if (!builderIds.Contains(back))
                        {
                            wrapper.Set("id", back);
                            builderIds.Add(back);
                        }
                        var sup = new HtmlElement("sup");
                        Inline(element, sup);
                        var label = sup.InnerText.Trim().Trim('[', ']', '{', '}', '(', ')');
                        sup.Children.Clear();
                        sup.Append(new HtmlText(label.Length > 0 ? label : "*"));
                        wrapper.Append(sup);
                        into.Append(wrapper);
                        continue;
                    }
                }
                Inline(element, wrapper);
                into.Append(wrapper);
            }
        }

        private readonly HashSet<string> builderIds = new(StringComparer.Ordinal);

        private void Note(XElement section, HtmlElement into)
        {
            // Notas agrupadas por capítulo («<section><title>Capítulo 1</title><section id="n1">…»): el título del grupo y,
            // debajo, cada nota.
            if (Children(section, "section").Any())
            {
                if (section.Attribute("id")?.Value is { } groupId)
                {
                    var anchor = new HtmlElement("div");
                    anchor.Set("id", groupId);
                    into.Append(anchor);
                }
                if (Clean(Child(section, "title")?.Value) is { Length: > 0 } group) into.Append(BookBuilder.Element("h2", group));
                foreach (var element in section.Elements().Where(e => e.Name.LocalName != "title"))
                {
                    if (element.Name.LocalName == "section") Note(element, into);
                    else Block(element, into, 3);
                }
                return;
            }

            var id = section.Attribute("id")?.Value;
            var container = BookBuilder.Element("div", null, "nota");
            if (id is not null) container.Set("id", id);
            var title = Clean(Child(section, "title")?.Value);
            var first = true;
            foreach (var element in section.Elements().Where(e => e.Name.LocalName != "title"))
            {
                var holder = new HtmlElement("div");
                Block(element, holder, 3);
                foreach (var child in holder.Children.ToList())
                {
                    if (first && child is HtmlElement { LocalName: "p" } p)
                    {
                        var label = title.Length > 0 ? title.Trim('[', ']', '{', '}', '(', ')') + "." : "↩";
                        var back = BookBuilder.Element("a", label);
                        if (id is not null && builderIds.Contains($"llamada-{id}")) back.Set("href", $"#llamada-{id}");
                        p.Insert(0, new HtmlText(" "));
                        p.Insert(0, back);
                        first = false;
                    }
                    container.Append(child);
                }
            }
            into.Append(container);
        }
    }

    private static HtmlElement With(this HtmlElement element, string name, string value)
    {
        element.Set(name, value);
        return element;
    }
}
