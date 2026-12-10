using System.IO;
using System.IO.Compression;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace Overhaul.Services.Ebook;

/// <summary>
/// Pasa un documento de Word (.docx) a libro: títulos (por sus estilos) como capítulos e índice, negritas y cursivas,
/// listas, tablas, imágenes, enlaces y notas al pie (al final, con enlace de ida y vuelta).
/// </summary>
public static class DocxReader
{
    private static readonly XNamespace W = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
    private static readonly XNamespace R = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private static readonly XNamespace A = "http://schemas.openxmlformats.org/drawingml/2006/main";
    private static readonly XNamespace Wp = "http://schemas.openxmlformats.org/drawingml/2006/wordprocessingDrawing";
    private static readonly XNamespace V = "urn:schemas-microsoft-com:vml";
    private static readonly XNamespace Rel = "http://schemas.openxmlformats.org/package/2006/relationships";
    private static readonly XNamespace Dc = "http://purl.org/dc/elements/1.1/";
    private static readonly XNamespace Mc = "http://schemas.openxmlformats.org/markup-compatibility/2006";

    public static BookContent Read(string path, CancellationToken token = default)
    {
        ZipArchive zip;
        try
        {
            zip = ZipFile.OpenRead(path);
        }
        catch (InvalidDataException)
        {
            // Un .docx con contraseña no es un zip sino un archivo cifrado de Office (como los .doc antiguos).
            throw new BookFormatException(IsOfficeContainer(path)
                ? "El documento de Word está protegido con contraseña (o es un .doc antiguo con otra extensión): quítale la contraseña o guárdalo como .docx en Word y vuelve a añadirlo."
                : "El documento de Word está dañado: no se puede abrir.");
        }
        using (zip) return new Converter(zip, token).Convert();
    }

    private static bool IsOfficeContainer(string path)
    {
        Span<byte> head = stackalloc byte[8];
        using var file = File.OpenRead(path);
        return file.ReadAtLeast(head, 8, throwOnEndOfStream: false) == 8 && head.SequenceEqual(new byte[] { 0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1 });
    }

    private sealed class Converter(ZipArchive zip, CancellationToken token)
    {
        private readonly BookBuilder builder = new();
        private readonly Dictionary<string, XElement> styles = new(StringComparer.Ordinal);
        private readonly Dictionary<string, (string Target, bool External)> relations = new(StringComparer.Ordinal);
        private readonly Dictionary<string, Dictionary<int, bool>> numbering = new(StringComparer.Ordinal);
        private readonly Dictionary<string, XElement> footnotes = new(StringComparer.Ordinal);
        private readonly Dictionary<string, XElement> endnotes = new(StringComparer.Ordinal);
        private readonly HashSet<string> anchors = new(StringComparer.Ordinal);
        private readonly List<HtmlElement> notes = [];
        // Los cuadros de texto que van saliendo en el párrafo que se está leyendo.
        private List<XElement> boxes = [];
        private XElement? defaultParagraph;
        private XElement? defaultRun;
        private string? defaultStyle;
        private string mainPath = "word/document.xml";
        private int indented;
        private int flush;

        // ---- Lectura del paquete ----

        private XDocument? Xml(string name)
        {
            var entry = zip.GetEntry(name);
            if (entry is null) return null;
            using var stream = entry.Open();
            try
            {
                return XDocument.Load(XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null }));
            }
            catch (XmlException ex)
            {
                throw new BookFormatException($"El documento de Word está dañado ({name}: {ex.Message}).");
            }
        }

        private byte[]? Bytes(string name)
        {
            var entry = zip.GetEntry(name);
            if (entry is null || entry.Length > 100_000_000) return null;
            using var stream = entry.Open();
            using var buffer = new MemoryStream();
            stream.CopyTo(buffer);
            return buffer.ToArray();
        }

        private static string Val(XElement? element, string name = "val") => element?.Attribute(W + name)?.Value ?? "";

        public BookContent Convert()
        {
            // El documento principal (casi siempre word/document.xml)
            var root = Xml("_rels/.rels")?.Root?.Elements(Rel + "Relationship")
                .FirstOrDefault(r => (r.Attribute("Type")?.Value ?? "").EndsWith("/officeDocument", StringComparison.Ordinal))?.Attribute("Target")?.Value;
            if (root is not null) mainPath = BookPath.Normalize(root);
            var document = Xml(mainPath) ?? throw new BookFormatException("No es un documento de Word (.docx) válido.");
            var folder = BookPath.Folder(mainPath);
            var relsPath = (folder.Length > 0 ? folder + "/" : "") + "_rels/" + Path.GetFileName(mainPath) + ".rels";
            foreach (var relation in Xml(relsPath)?.Root?.Elements(Rel + "Relationship") ?? [])
            {
                var id = relation.Attribute("Id")?.Value;
                var target = relation.Attribute("Target")?.Value;
                if (id is null || target is null) continue;
                var external = relation.Attribute("TargetMode")?.Value == "External";
                relations[id] = (external ? target : BookPath.Resolve(mainPath, target).Path, external);
            }
            string? Part(string type) => relations.Values.FirstOrDefault(r => !r.External && r.Target.EndsWith(type, StringComparison.OrdinalIgnoreCase)).Target;

            ReadStyles(Xml(Part("styles.xml") ?? "word/styles.xml"));
            ReadNumbering(Xml(Part("numbering.xml") ?? "word/numbering.xml"));
            foreach (var note in Xml(Part("footnotes.xml") ?? "word/footnotes.xml")?.Root?.Elements(W + "footnote") ?? []) footnotes[Val(note, "id")] = note;
            foreach (var note in Xml(Part("endnotes.xml") ?? "word/endnotes.xml")?.Root?.Elements(W + "endnote") ?? []) endnotes[Val(note, "id")] = note;
            ReadMetadata();

            var body = document.Root?.Element(W + "body") ?? throw new BookFormatException("El documento de Word está vacío.");
            foreach (var link in body.Descendants(W + "hyperlink")) if (Val(link, "anchor") is { Length: > 0 } anchor) anchors.Add(anchor);

            var blocks = Blocks(body).ToList();

            // Se parte en capítulos por los títulos de nivel 1 (o de nivel 2 si no hay de 1).
            var levels = blocks.Where(b => b.Name == W + "p").Select(HeadingLevel).Where(l => l > 0).ToList();
            var splitLevel = levels.Count == 0 ? 0 : levels.Min();
            if (levels.Count(l => l == splitLevel) < 2) splitLevel = 0;

            // Si empieza con una imagen sola, es la portada.
            var first = blocks.FirstOrDefault(b => b.Name != W + "p" || Text(b).Trim().Length > 0 || b.Descendants().Any(IsImage));
            if (first is not null && first.Name == W + "p" && Text(first).Trim().Length == 0 && ImageData(first.Descendants().First(IsImage)) is { } cover)
            {
                builder.SetCover(cover);
                blocks.Remove(first);
            }

            var chapter = builder.NewChapter();
            var lists = new List<(int Level, HtmlElement List)>();
            var empty = 0;
            foreach (var block in blocks)
            {
                token.ThrowIfCancellationRequested();
                if (block.Name == W + "tbl")
                {
                    lists.Clear();
                    chapter.Append(Table(block));
                    empty = 0;
                    continue;
                }
                var level = HeadingLevel(block);
                if (splitLevel > 0 && level == splitLevel && chapter.Children.Count > 0)
                {
                    TrimSpacers(chapter);
                    chapter = builder.NewChapter();
                    lists.Clear();
                }
                var paragraph = Paragraph(block, level, out var textBoxes);
                if (paragraph is null)
                {
                    if (textBoxes is not null)
                    {
                        // Un párrafo vacío que solo sujeta cuadros de texto.
                        lists.Clear();
                        chapter.Append(textBoxes);
                        empty = 0;
                        continue;
                    }
                    // Los párrafos vacíos seguidos (para dejar espacio) quedan en una línea en blanco.
                    if (++empty == 1 && lists.Count == 0 && chapter.Children.LastOrDefault() is HtmlElement { LocalName: "p" or "ul" or "ol" or "table" or "div" } last &&
                        last.Get("class") != "espacio")
                    {
                        chapter.Append(BookBuilder.Element("p", " ", "espacio"));
                    }
                    continue;
                }
                empty = 0;
                if (ListInfo(block) is { } item && level == 0)
                {
                    while (lists.Count > 0 && lists[^1].Level > item.Level) lists.RemoveAt(lists.Count - 1);
                    if (lists.Count > 0 && lists[^1].Level == item.Level && lists[^1].List.LocalName != (item.Ordered ? "ol" : "ul")) lists.RemoveAt(lists.Count - 1);
                    if (lists.Count == 0 || lists[^1].Level < item.Level)
                    {
                        var list = new HtmlElement(item.Ordered ? "ol" : "ul");
                        var parent = lists.Count > 0 ? lists[^1].List.Children.OfType<HtmlElement>().LastOrDefault() ?? lists[^1].List : chapter;
                        parent.Append(list);
                        lists.Add((item.Level, list));
                    }
                    var li = new HtmlElement("li");
                    foreach (var node in paragraph.Children.ToList()) li.Append(node);
                    if (textBoxes is not null) li.Append(textBoxes);
                    lists[^1].List.Append(li);
                    continue;
                }
                lists.Clear();
                chapter.Append(paragraph);
                if (textBoxes is not null) chapter.Append(textBoxes);
            }
            TrimSpacers(chapter);

            // Notas al final, en su capítulo
            if (notes.Count > 0)
            {
                var notesChapter = builder.NewChapter("Notas");
                notesChapter.Append(BookBuilder.Element("h1", "Notas"));
                foreach (var note in notes) notesChapter.Append(note);
            }

            // Sangría o párrafos separados, según lo que use el documento
            if (flush > indented) builder.AddStyle(BookBuilder.BlockParagraphs);
            return builder.Build();
        }

        private static void TrimSpacers(HtmlElement chapter)
        {
            while (chapter.Children.LastOrDefault() is HtmlElement last && last.Get("class") == "espacio") last.Remove();
        }

        // Los bloques del cuerpo: párrafos y tablas (entrando en los controles de contenido y en lo insertado con control de cambios).
        private IEnumerable<XElement> Blocks(XElement parent)
        {
            foreach (var element in parent.Elements())
            {
                if (element.Name == W + "p" || element.Name == W + "tbl")
                {
                    if (element.Name == W + "p" && IsTocParagraph(element)) continue;
                    yield return element;
                }
                else if (element.Name == W + "sdt")
                {
                    // El índice que genera Word no hace falta: el lector tiene el suyo.
                    if (element.Descendants(W + "docPartGallery").Any(g => Val(g).Contains("Table of Contents", StringComparison.OrdinalIgnoreCase))) continue;
                    foreach (var inner in Blocks(element.Element(W + "sdtContent") ?? new XElement("x"))) yield return inner;
                }
                else if (element.Name == W + "customXml" || element.Name == W + "ins")
                {
                    foreach (var inner in Blocks(element)) yield return inner;
                }
            }
        }

        private bool IsTocParagraph(XElement paragraph)
        {
            var name = StyleName(Val(paragraph.Element(W + "pPr")?.Element(W + "pStyle"))).ToLowerInvariant();
            return name.StartsWith("toc ", StringComparison.Ordinal) || name.StartsWith("tdc ", StringComparison.Ordinal) || name is "toc heading" or "título de tdc";
        }

        // ---- Estilos ----

        private void ReadStyles(XDocument? xml)
        {
            if (xml?.Root is not { } root) return;
            defaultParagraph = root.Element(W + "docDefaults")?.Element(W + "pPrDefault")?.Element(W + "pPr");
            defaultRun = root.Element(W + "docDefaults")?.Element(W + "rPrDefault")?.Element(W + "rPr");
            foreach (var style in root.Elements(W + "style"))
            {
                var id = Val(style, "styleId");
                if (id.Length == 0) continue;
                styles[id] = style;
                if (Val(style, "type") == "paragraph" && Val(style, "default") is "1" or "true") defaultStyle = id;
            }
        }

        private string StyleName(string id) => styles.TryGetValue(id, out var style) ? Val(style.Element(W + "name")) : "";

        // La cadena de estilos de un párrafo: el suyo y aquellos en los que se basa.
        private IEnumerable<XElement> Chain(string? id)
        {
            id = string.IsNullOrEmpty(id) ? defaultStyle : id;
            for (var depth = 0; id is not null && depth < 20 && styles.TryGetValue(id, out var style); depth++)
            {
                yield return style;
                id = style.Element(W + "basedOn") is { } based ? Val(based) : null;
            }
        }

        // Una propiedad de párrafo: la directa, la de su estilo (y sus bases) o la general.
        private XElement? ParagraphProperty(XElement paragraph, XName name)
        {
            var pPr = paragraph.Element(W + "pPr");
            if (pPr?.Element(name) is { } direct) return direct;
            foreach (var style in Chain(Val(pPr?.Element(W + "pStyle"))))
            {
                if (style.Element(W + "pPr")?.Element(name) is { } fromStyle) return fromStyle;
            }
            return defaultParagraph?.Element(name);
        }

        private int HeadingLevel(XElement paragraph)
        {
            var styleId = Val(paragraph.Element(W + "pPr")?.Element(W + "pStyle"));
            foreach (var style in Chain(styleId))
            {
                var name = Val(style.Element(W + "name")).ToLowerInvariant();
                if (name is "title" or "título" or "titulo") return 1;
                foreach (var prefix in new[] { "heading ", "título ", "titulo ", "encabezado " })
                {
                    if (name.StartsWith(prefix, StringComparison.Ordinal) && int.TryParse(name[prefix.Length..], out var n) && n is >= 1 and <= 6) return n;
                }
            }
            if (paragraph.Element(W + "pPr")?.Element(W + "outlineLvl") is { } outline && int.TryParse(Val(outline), out var level) && level is >= 0 and <= 5)
            {
                return level + 1;
            }
            return 0;
        }

        // Una propiedad de letra (negrita, cursiva…): la del trozo, su estilo de carácter, el del párrafo o la general.
        private bool Toggle(XElement? rPr, string? characterStyle, string? paragraphStyle, string name)
        {
            static bool? Read(XElement? props, XName name) => props?.Element(name) is { } e
                ? (e.Attribute(W + "val")?.Value ?? "true") is not ("0" or "false" or "none")
                : null;

            if (Read(rPr, W + name) is { } direct) return direct;
            if (characterStyle is not null)
            {
                foreach (var style in Chain(characterStyle))
                {
                    if (Read(style.Element(W + "rPr"), W + name) is { } value) return value;
                }
            }
            foreach (var style in Chain(paragraphStyle))
            {
                if (Read(style.Element(W + "rPr"), W + name) is { } value) return value;
            }
            return Read(defaultRun, W + name) ?? false;
        }

        // ---- Listas ----

        private void ReadNumbering(XDocument? xml)
        {
            if (xml?.Root is not { } root) return;
            var abstracts = new Dictionary<string, Dictionary<int, bool>>(StringComparer.Ordinal);
            foreach (var abstractNum in root.Elements(W + "abstractNum"))
            {
                var levels = new Dictionary<int, bool>();
                foreach (var level in abstractNum.Elements(W + "lvl"))
                {
                    if (int.TryParse(Val(level, "ilvl"), out var ilvl)) levels[ilvl] = Val(level.Element(W + "numFmt")) is not ("bullet" or "none" or "");
                }
                abstracts[Val(abstractNum, "abstractNumId")] = levels;
            }
            foreach (var num in root.Elements(W + "num"))
            {
                if (abstracts.TryGetValue(Val(num.Element(W + "abstractNumId")), out var levels)) numbering[Val(num, "numId")] = levels;
            }
        }

        private (int Level, bool Ordered)? ListInfo(XElement paragraph)
        {
            var numPr = ParagraphProperty(paragraph, W + "numPr");
            var numId = Val(numPr?.Element(W + "numId"));
            if (numId is "" or "0" || !numbering.TryGetValue(numId, out var levels)) return null;
            var level = int.TryParse(Val(numPr?.Element(W + "ilvl")), out var l) ? l : 0;
            return (level, levels.GetValueOrDefault(level, levels.GetValueOrDefault(0)));
        }

        // ---- Párrafos ----

        private static string Text(XElement element) => string.Concat(element.Descendants(W + "t").Select(t => t.Value));

        private static bool IsImage(XElement element) => element.Name == A + "blip" || element.Name == V + "imagedata";

        // El párrafo y, aparte, sus cuadros de texto (como un recuadro para poner detrás de él), o null si no tiene.
        private HtmlElement? Paragraph(XElement paragraph, int level, out HtmlElement? textBoxes)
        {
            var pPr = paragraph.Element(W + "pPr");
            var styleId = Val(pPr?.Element(W + "pStyle"));
            var element = new HtmlElement(level > 0 ? $"h{level}" : "p");
            // Lista propia: una nota leída a medio párrafo no se lleva los cuadros de texto del párrafo.
            var outer = boxes;
            boxes = [];
            Inline(paragraph, element, styleId.Length > 0 ? styleId : defaultStyle, level > 0);
            var found = boxes;
            boxes = outer;
            textBoxes = TextBoxes(found);
            Unwrap(element);
            // Sangría hecha con un tabulador al principio (habitual en manuscritos)
            var tabIndent = paragraph.Descendants().FirstOrDefault(e => e.Name == W + "t" && e.Value.Length > 0 || e.Name == W + "tab")?.Name == W + "tab";
            TrimEdges(element);

            var hasImage = element.Descendants().Any(e => e.LocalName == "img");
            var text = element.InnerText;
            if (text.Trim().Length == 0 && !hasImage) return null;

            var classes = new List<string>();
            var align = Val(ParagraphProperty(paragraph, W + "jc"));
            if (hasImage && text.Trim().Length == 0) classes.Add("imagen");
            else if (level == 0 && align == "center") classes.Add("centrado");
            else if (level == 0 && align is "right" or "end") classes.Add("derecha");

            if (level == 0 && classes.Count == 0)
            {
                // Sangría de primera línea: se cuenta para decidir el estilo del libro.
                var firstLine = ParagraphProperty(paragraph, W + "ind") is { } ind && int.TryParse(Val(ind, "firstLine"), out var twips) ? twips : 0;
                if (firstLine > 0 || tabIndent) indented++;
                else
                {
                    flush++;
                    classes.Add("sin-sangria");
                }
            }
            if (classes.Count > 0) element.Set("class", string.Join(' ', classes));
            return element;
        }

        private HtmlElement? TextBoxes(List<XElement> found)
        {
            if (found.Count == 0) return null;
            var box = new HtmlElement("div");
            box.Set("class", "recuadro");
            foreach (var content in found) AppendBlocks(content, box);
            return box.Children.Count > 0 ? box : null;
        }

        // Los párrafos y tablas de un cuadro de texto o de una celda, con sus propios cuadros de texto detrás.
        private void AppendBlocks(XElement parent, HtmlElement into)
        {
            foreach (var block in Blocks(parent))
            {
                if (block.Name == W + "tbl")
                {
                    into.Append(Table(block));
                    continue;
                }
                if (Paragraph(block, 0, out var textBoxes) is { } p)
                {
                    p.RemoveAttribute("class");
                    into.Append(p);
                }
                if (textBoxes is not null) into.Append(textBoxes);
            }
        }

        // Los elementos de un dibujo sin entrar en sus cuadros de texto (que se leen aparte).
        private static IEnumerable<XElement> OutsideTextBoxes(XElement parent)
        {
            foreach (var element in parent.Elements())
            {
                yield return element;
                if (element.Name == W + "txbxContent") continue;
                foreach (var inner in OutsideTextBoxes(element)) yield return inner;
            }
        }

        // Quita los espacios del principio y del final (los tabuladores de sangría, sobre todo).
        private static void TrimEdges(HtmlElement element)
        {
            if (FirstText(element) is { } first) first.Text = first.Text.TrimStart();
            if (LastText(element) is { } last) last.Text = last.Text.TrimEnd();

            static HtmlText? FirstText(HtmlElement e)
            {
                foreach (var child in e.Children)
                {
                    if (child is HtmlText t) return t.Text.Trim().Length > 0 ? t : null;
                    if (child is HtmlElement { LocalName: "img" or "br" }) return null;
                    if (child is HtmlElement inner && FirstText(inner) is { } found) return found;
                }
                return null;
            }
            static HtmlText? LastText(HtmlElement e)
            {
                for (var i = e.Children.Count - 1; i >= 0; i--)
                {
                    var child = e.Children[i];
                    if (child is HtmlText t) return t.Text.Trim().Length > 0 ? t : null;
                    if (child is HtmlElement { LocalName: "img" or "br" }) return null;
                    if (child is HtmlElement inner && LastText(inner) is { } found) return found;
                }
                return null;
            }
        }

        // El contenido de un párrafo: trozos de texto con su formato, saltos, imágenes, enlaces y llamadas a notas.
        private void Inline(XElement parent, HtmlElement into, string? paragraphStyle, bool heading)
        {
            HtmlElement? lastWrapper = null;
            string? lastKey = null;
            foreach (var element in parent.Elements())
            {
                var name = element.Name;
                if (name == W + "r")
                {
                    var rPr = element.Element(W + "rPr");
                    if (rPr?.Element(W + "vanish") is { } vanish && Val(vanish) is not ("0" or "false")) continue;
                    var characterStyle = rPr?.Element(W + "rStyle") is { } rs ? Val(rs) : null;
                    var bold = !heading && Toggle(rPr, characterStyle, paragraphStyle, "b");
                    var italic = Toggle(rPr, characterStyle, paragraphStyle, "i");
                    var underline = rPr?.Element(W + "u") is { } u && Val(u) is not ("none" or "");
                    var strike = Toggle(rPr, characterStyle, paragraphStyle, "strike") || Toggle(rPr, characterStyle, paragraphStyle, "dstrike");
                    var vertical = Val(rPr?.Element(W + "vertAlign"));
                    var caps = Toggle(rPr, characterStyle, paragraphStyle, "smallCaps");
                    var key = $"{bold}{italic}{underline}{strike}{vertical}{caps}";

                    var nodes = RunContent(element);
                    if (nodes.Count == 0) continue;
                    if (key != lastKey || lastWrapper is null)
                    {
                        lastWrapper = Wrap(into, bold, italic, underline, strike, vertical, caps);
                        lastKey = key;
                    }
                    foreach (var node in nodes)
                    {
                        // Texto seguido en el mismo formato: se junta.
                        if (node is HtmlText text && lastWrapper.Children.LastOrDefault() is HtmlText previous) previous.Text += text.Text;
                        else lastWrapper.Append(node);
                    }
                    continue;
                }
                lastWrapper = null;
                lastKey = null;
                if (name == W + "hyperlink")
                {
                    var a = new HtmlElement("a");
                    var anchor = Val(element, "anchor");
                    var id = element.Attribute(R + "id")?.Value;
                    if (anchor.Length > 0) a.Set("href", "#" + anchor);
                    else if (id is not null && relations.TryGetValue(id, out var relation) && relation.External) a.Set("href", relation.Target);
                    Inline(element, a, paragraphStyle, heading);
                    if (a.Children.Count > 0) into.Append(a);
                }
                else if (name == W + "bookmarkStart" && anchors.Contains(Val(element, "name")))
                {
                    // Destino de un enlace: el párrafo mismo si está al principio; si no, un punto vacío ahí.
                    var id = Val(element, "name");
                    if (into.Children.Count == 0 && into.Get("id") is null) into.Set("id", id);
                    else
                    {
                        var span = new HtmlElement("span");
                        span.Set("id", id);
                        into.Append(span);
                    }
                }
                else if (name == W + "ins" || name == W + "smartTag" || name == W + "customXml" || name == W + "fldSimple" || name == W + "sdt" || name == W + "sdtContent")
                {
                    Inline(name == W + "sdt" ? element.Element(W + "sdtContent") ?? element : element, into, paragraphStyle, heading);
                }
                else if (name == Mc + "AlternateContent" && (element.Element(Mc + "Choice") ?? element.Element(Mc + "Fallback")) is { } branch)
                {
                    Inline(branch, into, paragraphStyle, heading);
                }
            }
        }

        private static HtmlElement Wrap(HtmlElement into, bool bold, bool italic, bool underline, bool strike, string vertical, bool caps)
        {
            var current = into;
            void Nest(string tag, string? style = null)
            {
                var element = new HtmlElement(tag);
                if (style is not null) element.Set("style", style);
                current.Append(element);
                current = element;
            }
            if (bold) Nest("strong");
            if (italic) Nest("em");
            if (underline) Nest("span", "text-decoration: underline");
            if (strike) Nest("span", "text-decoration: line-through");
            if (caps) Nest("span", "font-variant: small-caps");
            if (vertical == "superscript") Nest("sup");
            else if (vertical == "subscript") Nest("sub");
            if (current == into)
            {
                // Sin formato: un contenedor que luego se deshace (para poder juntar el texto seguido).
                Nest("span");
                current.Set("data-sin-formato", "1");
            }
            return current;
        }

        private List<HtmlNode> RunContent(XElement run)
        {
            var nodes = new List<HtmlNode>();
            foreach (var child in run.Elements())
            {
                var name = child.Name;
                if (name == W + "t") nodes.Add(new HtmlText(child.Value));
                else if (name == W + "tab") nodes.Add(new HtmlText(" "));
                else if (name == W + "br" || name == W + "cr")
                {
                    if (Val(child, "type") != "page") nodes.Add(new HtmlElement("br"));
                }
                else if (name == W + "noBreakHyphen") nodes.Add(new HtmlText("‑"));
                else if (name == W + "softHyphen") nodes.Add(new HtmlText("­"));
                else if (name == W + "sym" && int.TryParse(Val(child, "char"), System.Globalization.NumberStyles.HexNumber, null, out var code) &&
                         !Val(child, "font").Contains("Wingdings", StringComparison.OrdinalIgnoreCase) && code is >= 0x20 and < 0xF000)
                {
                    nodes.Add(new HtmlText(char.ConvertFromUtf32(code)));
                }
                else if (name == W + "drawing" || name == W + "pict" || name == W + "object")
                {
                    // Todas sus imágenes (un grupo puede llevar varias) y, aparte, sus cuadros de texto.
                    var description = child.Descendants(Wp + "docPr").FirstOrDefault();
                    var seen = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var element in OutsideTextBoxes(child))
                    {
                        if (element.Name == W + "txbxContent") boxes.Add(element);
                        else if (IsImage(element) && seen.Add(element.Attribute(R + "embed")?.Value ?? element.Attribute(R + "id")?.Value ?? "") &&
                                 ImageData(element) is { } data && builder.AddImage(data) is { } src)
                        {
                            var img = new HtmlElement("img");
                            img.Set("src", src);
                            img.Set("alt", description?.Attribute("descr")?.Value ?? description?.Attribute("title")?.Value ?? "");
                            nodes.Add(img);
                        }
                    }
                }
                else if (name == Mc + "AlternateContent")
                {
                    // Lo nuevo de Word (cuadros de texto, grupos…) con su versión para programas antiguos: vale la primera que dé algo.
                    foreach (var branch in child.Elements(Mc + "Choice").Concat(child.Elements(Mc + "Fallback")))
                    {
                        var before = boxes.Count;
                        var inner = RunContent(branch);
                        if (inner.Count == 0 && boxes.Count == before) continue;
                        nodes.AddRange(inner);
                        break;
                    }
                }
                else if (name == W + "footnoteReference" || name == W + "endnoteReference")
                {
                    var source = name == W + "footnoteReference" ? footnotes : endnotes;
                    if (source.TryGetValue(Val(child, "id"), out var note)) nodes.Add(NoteReference(note));
                }
            }
            return nodes;
        }

        private byte[]? ImageData(XElement blip)
        {
            var id = blip.Attribute(R + "embed")?.Value ?? blip.Attribute(R + "id")?.Value;
            if (id is null || !relations.TryGetValue(id, out var relation) || relation.External) return null;
            var data = Bytes(relation.Target);
            // EMF, WMF…: no los lee ningún lector.
            return data is not null && BookImages.Sniff(data) is not null ? data : null;
        }

        // Llamada a una nota: el número enlazado a la nota (al final del libro), y la nota con su vuelta.
        private HtmlElement NoteReference(XElement note)
        {
            var number = notes.Count + 1;
            var reference = new HtmlElement("a");
            reference.Set("id", $"llamada{number}");
            reference.Set("href", $"#nota{number}");
            var sup = BookBuilder.Element("sup", number.ToString());
            reference.Append(sup);

            var container = new HtmlElement("div");
            container.Set("class", "nota");
            container.Set("id", $"nota{number}");
            var firstParagraph = true;
            foreach (var paragraph in note.Elements(W + "p"))
            {
                var p = Paragraph(paragraph, 0, out var textBoxes) ?? (firstParagraph ? new HtmlElement("p") : null);
                if (p is not null)
                {
                    p.RemoveAttribute("class");
                    if (firstParagraph)
                    {
                        var back = BookBuilder.Element("a", $"{number}.");
                        back.Set("href", $"#llamada{number}");
                        p.Insert(0, new HtmlText(" "));
                        p.Insert(0, back);
                        firstParagraph = false;
                    }
                    container.Append(p);
                }
                if (textBoxes is not null) container.Append(textBoxes);
            }
            notes.Add(container);
            return reference;
        }

        // ---- Tablas ----

        private HtmlElement Table(XElement table)
        {
            var result = new HtmlElement("table");
            foreach (var row in table.Elements(W + "tr"))
            {
                var tr = new HtmlElement("tr");
                var header = row.Element(W + "trPr")?.Element(W + "tblHeader") is not null;
                foreach (var cell in row.Elements(W + "tc"))
                {
                    var td = new HtmlElement(header ? "th" : "td");
                    if (int.TryParse(Val(cell.Element(W + "tcPr")?.Element(W + "gridSpan")), out var span) && span > 1) td.Set("colspan", span.ToString());
                    // Como en el cuerpo: también lo que va dentro de controles de contenido.
                    AppendBlocks(cell, td);
                    tr.Append(td);
                }
                result.Append(tr);
            }
            return result;
        }

        // ---- Datos del documento ----

        private void ReadMetadata()
        {
            var core = Xml("docProps/core.xml")?.Root;
            var metadata = builder.Metadata;
            metadata.Title = (core?.Element(Dc + "title")?.Value ?? "").Trim();
            var creator = (core?.Element(Dc + "creator")?.Value ?? "").Trim();
            // El autor que pone Word suele ser el usuario de Windows: los nombres genéricos no valen.
            if (creator.Length > 0 && creator.ToLowerInvariant() is not ("usuario" or "user" or "windows user" or "usuario de windows" or "admin" or "administrador" or "administrator" or "autor" or "author") &&
                !creator.Equals(Environment.UserName, StringComparison.OrdinalIgnoreCase))
            {
                metadata.Authors.Add(creator);
            }
            var language = (core?.Element(Dc + "language")?.Value ?? "").Trim();
            if (language.Length == 0 && defaultRun?.Element(W + "lang") is { } lang) language = Val(lang);
            metadata.Language = language.Length > 0 ? language : "es";
            metadata.Description = (core?.Element(Dc + "description")?.Value ?? "").Trim();
            if ((core?.Element(Dc + "subject")?.Value ?? "").Trim() is { Length: > 0 } subject) metadata.Subjects.Add(subject);
        }
    }

    /// <summary>Deshace los contenedores de texto sin formato que deja la conversión.</summary>
    internal static void Unwrap(HtmlElement root)
    {
        foreach (var span in root.Descendants().Where(e => e.Get("data-sin-formato") is not null)) span.Unwrap();
    }
}
