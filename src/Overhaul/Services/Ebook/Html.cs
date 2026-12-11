using System.Globalization;
using System.IO;
using System.Text;

namespace Overhaul.Services.Ebook;

public abstract class HtmlNode
{
    public HtmlElement? Parent { get; internal set; }

    public void Remove() => Parent?.RemoveChild(this);
}

public sealed class HtmlText(string text) : HtmlNode
{
    public string Text { get; set; } = text;
}

public sealed class HtmlAttribute(string name, string value)
{
    public string Name { get; set; } = name;
    public string Value { get; set; } = value;
}

/// <summary>Un elemento de un documento HTML o XHTML, con sus atributos en el orden en que venían.</summary>
public sealed class HtmlElement(string name) : HtmlNode
{
    public string Name { get; set; } = name;
    public List<HtmlAttribute> Attributes { get; } = [];
    public List<HtmlNode> Children { get; } = [];

    /// <summary>El nombre sin prefijo y en minúsculas («svg:image» → «image»).</summary>
    public string LocalName
    {
        get
        {
            var colon = Name.IndexOf(':');
            return (colon < 0 ? Name : Name[(colon + 1)..]).ToLowerInvariant();
        }
    }

    /// <summary>Si es un svg o un math, o está dentro de uno: ahí las reglas son las de XML, no las de HTML.</summary>
    public bool IsForeign
    {
        get
        {
            for (HtmlElement? e = this; e is not null; e = e.Parent)
            {
                if (e.LocalName is "svg" or "math") return true;
            }
            return false;
        }
    }

    public string? Get(string name) => Attributes.Find(a => string.Equals(a.Name, name, StringComparison.OrdinalIgnoreCase))?.Value;

    public void Set(string name, string value)
    {
        if (Attributes.Find(a => string.Equals(a.Name, name, StringComparison.OrdinalIgnoreCase)) is { } attribute) attribute.Value = value;
        else Attributes.Add(new HtmlAttribute(name, value));
    }

    public bool RemoveAttribute(string name) => Attributes.RemoveAll(a => string.Equals(a.Name, name, StringComparison.OrdinalIgnoreCase)) > 0;

    public void Append(HtmlNode node)
    {
        node.Parent?.RemoveChild(node);
        node.Parent = this;
        Children.Add(node);
    }

    public void Insert(int index, HtmlNode node)
    {
        node.Parent?.RemoveChild(node);
        node.Parent = this;
        Children.Insert(index, node);
    }

    public void RemoveChild(HtmlNode node)
    {
        if (Children.Remove(node)) node.Parent = null;
    }

    /// <summary>Pone «replacement» en el sitio de «node».</summary>
    public void Replace(HtmlNode node, HtmlNode replacement)
    {
        var index = Children.IndexOf(node);
        if (index < 0) return;
        replacement.Parent?.RemoveChild(replacement);
        Children[index] = replacement;
        replacement.Parent = this;
        node.Parent = null;
    }

    /// <summary>Quita la etiqueta y deja su contenido en su sitio.</summary>
    public void Unwrap()
    {
        if (Parent is not { } parent) return;
        var index = parent.Children.IndexOf(this);
        foreach (var child in Children.ToList()) parent.Insert(index++, child);
        Remove();
    }

    /// <summary>Todos los elementos de dentro, en orden de documento. Es una lista: se puede modificar el árbol mientras se recorre.</summary>
    public List<HtmlElement> Descendants()
    {
        var list = new List<HtmlElement>();
        void Walk(HtmlElement element)
        {
            foreach (var child in element.Children)
            {
                if (child is not HtmlElement e) continue;
                list.Add(e);
                Walk(e);
            }
        }
        Walk(this);
        return list;
    }

    public HtmlElement? Find(string localName) => Descendants().Find(e => e.LocalName == localName);

    public string InnerText
    {
        get
        {
            var text = new StringBuilder();
            void Walk(HtmlElement element)
            {
                foreach (var child in element.Children)
                {
                    if (child is HtmlText t) text.Append(t.Text);
                    else if (child is HtmlElement e && e.LocalName is not ("script" or "style")) Walk(e);
                }
            }
            Walk(this);
            return text.ToString();
        }
    }
}

/// <summary>
/// Lector de HTML y XHTML tolerante: acepta los errores habituales de los libros (entidades de HTML en XHTML, etiquetas
/// sin cerrar, mayúsculas…). Devuelve siempre un árbol con html, head y body.
/// </summary>
public static class HtmlParser
{
    internal static readonly HashSet<string> VoidElements = new(StringComparer.OrdinalIgnoreCase)
    {
        "area", "base", "br", "col", "embed", "hr", "img", "input", "link", "meta", "param", "source", "track", "wbr",
        "basefont", "frame", "keygen",
    };

    private static readonly HashSet<string> ClosesParagraph = new(StringComparer.Ordinal)
    {
        "address", "article", "aside", "blockquote", "details", "div", "dl", "fieldset", "figure", "footer", "form", "h1", "h2",
        "h3", "h4", "h5", "h6", "header", "hr", "main", "menu", "nav", "ol", "p", "pre", "section", "table", "ul",
    };

    /// <summary>Lee un documento. Con xml (XHTML) no se cierran etiquetas por su cuenta: se respeta lo que venga.</summary>
    public static HtmlElement Parse(string source, bool xml = true)
    {
        var root = new HtmlElement("#root");
        var stack = new List<HtmlElement> { root };
        var text = new StringBuilder();
        var i = 0;
        var n = source.Length;

        HtmlElement Current() => stack[^1];

        void FlushText()
        {
            if (text.Length == 0) return;
            Current().Append(new HtmlText(text.ToString()));
            text.Clear();
        }

        bool InForeign() => stack.Exists(e => e.LocalName is "svg" or "math");

        while (i < n)
        {
            if (source[i] != '<')
            {
                var next = source.IndexOf('<', i);
                if (next < 0) next = n;
                DecodeInto(text, source, i, next);
                i = next;
                continue;
            }
            if (string.CompareOrdinal(source, i, "<!--", 0, 4) == 0)
            {
                var end = source.IndexOf("-->", i + 4, StringComparison.Ordinal);
                i = end < 0 ? n : end + 3;
                continue;
            }
            if (string.CompareOrdinal(source, i, "<![CDATA[", 0, 9) == 0)
            {
                var end = source.IndexOf("]]>", i + 9, StringComparison.Ordinal);
                if (end < 0) end = n;
                text.Append(source, i + 9, end - i - 9);
                i = Math.Min(n, end + 3);
                continue;
            }
            if (i + 1 < n && source[i + 1] is '!' or '?')
            {
                var end = source.IndexOf('>', i);
                i = end < 0 ? n : end + 1;
                continue;
            }
            if (i + 1 < n && source[i + 1] == '/')
            {
                var p = i + 2;
                var nameStart = p;
                while (p < n && !char.IsWhiteSpace(source[p]) && source[p] != '>') p++;
                var name = source[nameStart..p];
                var end = source.IndexOf('>', p);
                i = end < 0 ? n : end + 1;
                FlushText();
                for (var k = stack.Count - 1; k > 0; k--)
                {
                    if (!string.Equals(stack[k].Name, name, StringComparison.OrdinalIgnoreCase)) continue;
                    stack.RemoveRange(k, stack.Count - k);
                    break;
                }
                continue;
            }
            if (i + 1 >= n || !(char.IsLetter(source[i + 1]) || source[i + 1] == '_'))
            {
                text.Append('<');
                i++;
                continue;
            }

            // Etiqueta de apertura
            var q = i + 1;
            while (q < n && !char.IsWhiteSpace(source[q]) && source[q] is not ('>' or '/')) q++;
            var tagName = source[(i + 1)..q];
            var foreign = InForeign() || tagName.Equals("svg", StringComparison.OrdinalIgnoreCase) ||
                          tagName.Equals("math", StringComparison.OrdinalIgnoreCase);
            if (!foreign) tagName = tagName.ToLowerInvariant();
            var element = new HtmlElement(tagName);
            var selfClosing = false;
            while (q < n)
            {
                while (q < n && char.IsWhiteSpace(source[q])) q++;
                if (q >= n) break;
                if (source[q] == '>') { q++; break; }
                if (source[q] == '/')
                {
                    q++;
                    if (q < n && source[q] == '>') { selfClosing = true; q++; break; }
                    continue;
                }
                var attrStart = q;
                while (q < n && !char.IsWhiteSpace(source[q]) && source[q] is not ('=' or '>') &&
                       !(source[q] == '/' && q + 1 < n && source[q + 1] == '>')) q++;
                var attrName = source[attrStart..q];
                if (attrName.Length == 0) { q++; continue; }
                if (!foreign) attrName = attrName.ToLowerInvariant();
                while (q < n && char.IsWhiteSpace(source[q])) q++;
                var value = "";
                if (q < n && source[q] == '=')
                {
                    q++;
                    while (q < n && char.IsWhiteSpace(source[q])) q++;
                    if (q < n && source[q] is '"' or '\'')
                    {
                        var quote = source[q];
                        var close = source.IndexOf(quote, q + 1);
                        if (close < 0) close = n;
                        value = Decode(source, q + 1, close);
                        q = Math.Min(n, close + 1);
                    }
                    else
                    {
                        var valueStart = q;
                        while (q < n && !char.IsWhiteSpace(source[q]) && source[q] != '>') q++;
                        value = Decode(source, valueStart, q);
                    }
                }
                if (element.Get(attrName) is null) element.Attributes.Add(new HtmlAttribute(attrName, value));
            }
            i = q;
            FlushText();

            if (!xml && !foreign) CloseImplied(stack, tagName);
            Current().Append(element);
            if (selfClosing || (!foreign && VoidElements.Contains(tagName))) continue;

            // Contenido de texto sin etiquetas: style y script (tal cual) y title y textarea (con entidades).
            if (!foreign && tagName is "style" or "script" or "title" or "textarea")
            {
                var close = IndexOfCloseTag(source, i, tagName);
                var raw = source[i..close];
                if (tagName is "style" or "script")
                {
                    raw = raw.Trim();
                    if (raw.StartsWith("<![CDATA[", StringComparison.Ordinal) && raw.EndsWith("]]>", StringComparison.Ordinal)) raw = raw[9..^3];
                    if (raw.StartsWith("<!--", StringComparison.Ordinal) && raw.EndsWith("-->", StringComparison.Ordinal)) raw = raw[4..^3];
                }
                else raw = Decode(raw, 0, raw.Length);
                if (raw.Length > 0) element.Append(new HtmlText(raw));
                var gt = close < n ? source.IndexOf('>', close) : -1;
                i = gt < 0 ? n : gt + 1;
                continue;
            }
            stack.Add(element);
        }
        FlushText();
        return Normalize(root);
    }

    private static int IndexOfCloseTag(string source, int from, string name)
    {
        var p = from;
        while (true)
        {
            var close = source.IndexOf("</", p, StringComparison.Ordinal);
            if (close < 0) return source.Length;
            if (string.Compare(source, close + 2, name, 0, name.Length, StringComparison.OrdinalIgnoreCase) == 0) return close;
            p = close + 2;
        }
    }

    // Lo que HTML cierra solo: un párrafo al empezar un bloque, un elemento de lista al empezar el siguiente…
    private static void CloseImplied(List<HtmlElement> stack, string name)
    {
        void PopTo(string[] targets, string[] stops)
        {
            for (var k = stack.Count - 1; k > 0; k--)
            {
                var current = stack[k].LocalName;
                if (stops.Contains(current)) return;
                if (!targets.Contains(current)) continue;
                stack.RemoveRange(k, stack.Count - k);
                return;
            }
        }

        if (ClosesParagraph.Contains(name) && stack[^1].LocalName == "p") stack.RemoveAt(stack.Count - 1);
        switch (name)
        {
            case "li": PopTo(["li"], ["ul", "ol", "menu"]); break;
            case "dt" or "dd": PopTo(["dt", "dd"], ["dl"]); break;
            case "td" or "th": PopTo(["td", "th"], ["tr", "table"]); break;
            case "tr": PopTo(["tr"], ["table", "thead", "tbody", "tfoot"]); break;
            case "thead" or "tbody" or "tfoot": PopTo(["thead", "tbody", "tfoot"], ["table"]); break;
            case "option": PopTo(["option"], ["select", "datalist"]); break;
        }
    }

    // Garantiza html > head + body, metiendo en body lo que venga suelto.
    private static HtmlElement Normalize(HtmlElement root)
    {
        var html = root.Children.OfType<HtmlElement>().FirstOrDefault(e => e.LocalName == "html");
        if (html is null)
        {
            html = new HtmlElement("html");
            foreach (var child in root.Children.ToList()) html.Append(child);
            root.Append(html);
        }
        var head = html.Children.OfType<HtmlElement>().FirstOrDefault(e => e.LocalName == "head");
        var body = html.Children.OfType<HtmlElement>().FirstOrDefault(e => e.LocalName == "body");
        if (head is null)
        {
            head = new HtmlElement("head");
            html.Insert(0, head);
        }
        if (body is null)
        {
            body = new HtmlElement("body");
            foreach (var child in html.Children.ToList())
            {
                if (child == head) continue;
                if (child is HtmlElement e && e.LocalName is "title" or "meta" or "link" or "style" or "base") head.Append(e);
                else body.Append(child);
            }
            html.Append(body);
        }
        return html;
    }

    public static HtmlElement? Head(HtmlElement html) => html.Children.OfType<HtmlElement>().FirstOrDefault(e => e.LocalName == "head");

    public static HtmlElement Body(HtmlElement html) => html.Children.OfType<HtmlElement>().First(e => e.LocalName == "body");

    // ---- Entidades ----

    public static string Decode(string source, int start, int end)
    {
        if (source.IndexOf('&', start, end - start) < 0) return source[start..end];
        var text = new StringBuilder(end - start);
        DecodeInto(text, source, start, end);
        return text.ToString();
    }

    private static void DecodeInto(StringBuilder text, string source, int start, int end)
    {
        var i = start;
        while (i < end)
        {
            var amp = source.IndexOf('&', i, end - i);
            if (amp < 0)
            {
                text.Append(source, i, end - i);
                return;
            }
            text.Append(source, i, amp - i);
            var semicolon = source.IndexOf(';', amp + 1, Math.Min(34, end - amp - 1));
            if (semicolon > amp + 1 && TryEntity(source.AsSpan(amp + 1, semicolon - amp - 1), out var value))
            {
                text.Append(value);
                i = semicolon + 1;
            }
            else
            {
                text.Append('&');
                i = amp + 1;
            }
        }
    }

    private static bool TryEntity(ReadOnlySpan<char> name, out string value)
    {
        value = "";
        if (name[0] == '#')
        {
            var hex = name.Length > 1 && name[1] is 'x' or 'X';
            var digits = hex ? name[2..] : name[1..];
            if (!int.TryParse(digits, hex ? NumberStyles.HexNumber : NumberStyles.None, CultureInfo.InvariantCulture, out var code)) return false;
            // Los libros antiguos usan los códigos de Windows-1252 (&#150; por un guion largo, &#147; por comillas…).
            if (code is >= 0x80 and <= 0x9F) code = Windows1252[code - 0x80];
            if (code is <= 0 or > 0x10FFFF or (>= 0xD800 and <= 0xDFFF)) return false;
            value = char.ConvertFromUtf32(code);
            return true;
        }
        if (!Entities.TryGetValue(name.ToString(), out var named)) return false;
        value = char.ConvertFromUtf32(named);
        return true;
    }

    private static readonly int[] Windows1252 =
    [
        0x20AC, 0x81, 0x201A, 0x0192, 0x201E, 0x2026, 0x2020, 0x2021, 0x02C6, 0x2030, 0x0160, 0x2039, 0x0152, 0x8D, 0x017D, 0x8F,
        0x90, 0x2018, 0x2019, 0x201C, 0x201D, 0x2022, 0x2013, 0x2014, 0x02DC, 0x2122, 0x0161, 0x203A, 0x0153, 0x9D, 0x017E, 0x0178,
    ];

    // Las entidades de HTML 4 (las que usan los libros de verdad) y unas pocas de HTML5.
    private static readonly Dictionary<string, int> Entities = BuildEntities();

    private static Dictionary<string, int> BuildEntities()
    {
        var map = new Dictionary<string, int>(StringComparer.Ordinal)
        {
            ["quot"] = 34, ["amp"] = 38, ["apos"] = 39, ["lt"] = 60, ["gt"] = 62, ["OElig"] = 338, ["oelig"] = 339, ["Scaron"] = 352,
            ["scaron"] = 353, ["Yuml"] = 376, ["fnof"] = 402, ["circ"] = 710, ["tilde"] = 732, ["thetasym"] = 977, ["upsih"] = 978,
            ["piv"] = 982, ["ensp"] = 8194, ["emsp"] = 8195, ["thinsp"] = 8201, ["zwnj"] = 8204, ["zwj"] = 8205, ["lrm"] = 8206,
            ["rlm"] = 8207, ["hyphen"] = 8208, ["ndash"] = 8211, ["mdash"] = 8212, ["horbar"] = 8213, ["lsquo"] = 8216,
            ["rsquo"] = 8217, ["sbquo"] = 8218, ["ldquo"] = 8220, ["rdquo"] = 8221, ["bdquo"] = 8222, ["dagger"] = 8224,
            ["Dagger"] = 8225, ["bull"] = 8226, ["hellip"] = 8230, ["permil"] = 8240, ["prime"] = 8242, ["Prime"] = 8243,
            ["lsaquo"] = 8249, ["rsaquo"] = 8250, ["oline"] = 8254, ["frasl"] = 8260, ["euro"] = 8364, ["image"] = 8465,
            ["weierp"] = 8472, ["real"] = 8476, ["trade"] = 8482, ["alefsym"] = 8501, ["larr"] = 8592, ["uarr"] = 8593,
            ["rarr"] = 8594, ["darr"] = 8595, ["harr"] = 8596, ["crarr"] = 8629, ["lArr"] = 8656, ["uArr"] = 8657, ["rArr"] = 8658,
            ["dArr"] = 8659, ["hArr"] = 8660, ["forall"] = 8704, ["part"] = 8706, ["exist"] = 8707, ["empty"] = 8709,
            ["nabla"] = 8711, ["isin"] = 8712, ["notin"] = 8713, ["ni"] = 8715, ["prod"] = 8719, ["sum"] = 8721, ["minus"] = 8722,
            ["lowast"] = 8727, ["radic"] = 8730, ["prop"] = 8733, ["infin"] = 8734, ["ang"] = 8736, ["and"] = 8743, ["or"] = 8744,
            ["cap"] = 8745, ["cup"] = 8746, ["int"] = 8747, ["there4"] = 8756, ["sim"] = 8764, ["cong"] = 8773, ["asymp"] = 8776,
            ["ne"] = 8800, ["equiv"] = 8801, ["le"] = 8804, ["ge"] = 8805, ["sub"] = 8834, ["sup"] = 8835, ["nsub"] = 8836,
            ["sube"] = 8838, ["supe"] = 8839, ["oplus"] = 8853, ["otimes"] = 8855, ["perp"] = 8869, ["sdot"] = 8901,
            ["lceil"] = 8968, ["rceil"] = 8969, ["lfloor"] = 8970, ["rfloor"] = 8971, ["lang"] = 9001, ["rang"] = 9002,
            ["loz"] = 9674, ["spades"] = 9824, ["clubs"] = 9827, ["hearts"] = 9829, ["diams"] = 9830, ["half"] = 189,
            ["nbsp"] = 160,
        };
        var latin1 = "nbsp iexcl cent pound curren yen brvbar sect uml copy ordf laquo not shy reg macr deg plusmn sup2 sup3 acute " +
                     "micro para middot cedil sup1 ordm raquo frac14 frac12 frac34 iquest Agrave Aacute Acirc Atilde Auml Aring AElig " +
                     "Ccedil Egrave Eacute Ecirc Euml Igrave Iacute Icirc Iuml ETH Ntilde Ograve Oacute Ocirc Otilde Ouml times Oslash " +
                     "Ugrave Uacute Ucirc Uuml Yacute THORN szlig agrave aacute acirc atilde auml aring aelig ccedil egrave eacute ecirc " +
                     "euml igrave iacute icirc iuml eth ntilde ograve oacute ocirc otilde ouml divide oslash ugrave uacute ucirc uuml " +
                     "yacute thorn yuml";
        var code = 160;
        foreach (var name in latin1.Split(' ')) map[name] = code++;
        var greek = "Alpha Beta Gamma Delta Epsilon Zeta Eta Theta Iota Kappa Lambda Mu Nu Xi Omicron Pi Rho _ Sigma Tau Upsilon Phi Chi Psi Omega";
        code = 913;
        foreach (var name in greek.Split(' '))
        {
            if (name != "_") map[name] = code;
            code++;
        }
        code = 945;
        foreach (var name in "alpha beta gamma delta epsilon zeta eta theta iota kappa lambda mu nu xi omicron pi rho sigmaf sigma tau upsilon phi chi psi omega".Split(' '))
        {
            map[name] = code++;
        }
        return map;
    }
}

/// <summary>Escribe un árbol de HTML como XHTML bien formado, en UTF-8.</summary>
public sealed class XhtmlWriter(Stream output)
{
    private static readonly UTF8Encoding Utf8 = new(false);

    /// <summary>Se llama con cada elemento que tiene id (o name, en los enlaces antiguos) y la posición de su «&lt;».</summary>
    public Action<HtmlElement, long>? OnTarget { get; init; }

    public void Write(string text)
    {
        if (text.Length == 0) return;
        var bytes = Utf8.GetBytes(text);
        output.Write(bytes, 0, bytes.Length);
    }

    public void WriteNode(HtmlNode node)
    {
        switch (node)
        {
            case HtmlText text when text.Parent?.LocalName is "style" or "script":
                Write(text.Text.Contains('<') || text.Text.Contains('&') ? "/*<![CDATA[*/" + text.Text.Replace("]]>", "]]]]><![CDATA[>") + "/*]]>*/" : text.Text);
                break;
            case HtmlText text:
                Write(Escape(text.Text, attribute: false));
                break;
            case HtmlElement element:
                WriteStart(element);
                if (IsEmptyTag(element)) return;
                foreach (var child in element.Children) WriteNode(child);
                WriteEnd(element);
                break;
        }
    }

    public void WriteStart(HtmlElement element)
    {
        if (OnTarget is not null && (element.Get("id") is { Length: > 0 } || (element.LocalName == "a" && element.Get("name") is { Length: > 0 })))
        {
            OnTarget(element, output.Position);
        }
        var tag = new StringBuilder();
        tag.Append('<').Append(element.Name);
        foreach (var attribute in element.Attributes)
        {
            tag.Append(' ').Append(attribute.Name).Append("=\"").Append(Escape(attribute.Value, attribute: true)).Append('"');
        }
        tag.Append(IsEmptyTag(element) ? "/>" : ">");
        Write(tag.ToString());
    }

    public void WriteEnd(HtmlElement element)
    {
        if (!IsEmptyTag(element)) Write("</" + element.Name + ">");
    }

    // Las etiquetas vacías de HTML («br», «img»…) y las de SVG o MathML sin contenido se escriben como <x/>; el resto, <x></x>.
    private static bool IsEmptyTag(HtmlElement element) =>
        element.Children.Count == 0 && (HtmlParser.VoidElements.Contains(element.LocalName) || element.IsForeign);

    public static string Escape(string text, bool attribute)
    {
        StringBuilder? result = null;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            string? replacement = c switch
            {
                '&' => "&amp;",
                '<' => "&lt;",
                '>' when !attribute => "&gt;",
                '"' when attribute => "&quot;",
                // Caracteres de control que XML no admite
                < ' ' when c is not ('\t' or '\n' or '\r') => "",
                '￾' or '￿' => "",
                _ => null,
            };
            if (replacement is null)
            {
                result?.Append(c);
                continue;
            }
            result ??= new StringBuilder(text, 0, i, text.Length + 16);
            result.Append(replacement);
        }
        return result?.ToString() ?? text;
    }

    public static byte[] ToBytes(HtmlNode node)
    {
        using var stream = new MemoryStream();
        new XhtmlWriter(stream).WriteNode(node);
        return stream.ToArray();
    }

    /// <summary>Un documento XHTML completo: la declaración XML, el doctype de HTML5 y el elemento html.</summary>
    public static byte[] ToDocument(HtmlElement html) =>
        [.. "<?xml version=\"1.0\" encoding=\"utf-8\"?>\n<!DOCTYPE html>\n"u8, .. ToBytes(html)];
}
