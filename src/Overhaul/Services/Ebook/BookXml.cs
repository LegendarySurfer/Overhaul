using System.IO;
using System.Xml;
using System.Xml.Linq;

namespace Overhaul.Services.Ebook;

/// <summary>
/// El XML de los libros (OPF, NCX, Word, FB2…) se lee sin DTD ni recursos externos: un libro no puede hacer que Overhaul
/// descargue ni lea nada de fuera.
/// </summary>
internal static class BookXml
{
    public static XmlReader Reader(Stream stream) =>
        XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null });

    public static XmlReader Reader(TextReader text) =>
        XmlReader.Create(text, new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null });

    public static XDocument Load(Stream stream)
    {
        using var reader = Reader(stream);
        return XDocument.Load(reader);
    }
}
