using System.Buffers.Binary;
using System.IO;
using System.Text;

namespace Overhaul.Services.Ebook;

/// <summary>Un archivo PDB (el contenedor de los MOBI, AZW y AZW3): una cabecera y una lista de registros.</summary>
public sealed class PdbFile
{
    private readonly Stream _stream;
    private readonly long _length;
    private readonly uint[] _offsets;

    private PdbFile(Stream stream, string type, uint[] offsets)
    {
        _stream = stream;
        _length = stream.Length;
        _offsets = offsets;
        Type = type;
    }

    /// <summary>Tipo y creador («BOOKMOBI» en los libros de Kindle).</summary>
    public string Type { get; }

    public int Count => _offsets.Length;

    public static PdbFile? Open(Stream stream)
    {
        if (stream.Length < 78) return null;
        var header = new byte[78];
        stream.Position = 0;
        stream.ReadExactly(header);
        var type = Encoding.ASCII.GetString(header, 60, 8);
        var count = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(76));
        if (count == 0 || 78 + 8L * count > stream.Length) return null;
        var list = new byte[8 * count];
        stream.ReadExactly(list);
        var offsets = new uint[count];
        for (var i = 0; i < count; i++)
        {
            offsets[i] = BinaryPrimitives.ReadUInt32BigEndian(list.AsSpan(8 * i));
            if (offsets[i] > stream.Length || (i > 0 && offsets[i] < offsets[i - 1])) return null;
        }
        return new PdbFile(stream, type, offsets);
    }

    public byte[] Record(int index)
    {
        if (index < 0 || index >= _offsets.Length) return [];
        var start = _offsets[index];
        var end = index + 1 < _offsets.Length ? _offsets[index + 1] : _length;
        var data = new byte[end - start];
        _stream.Position = start;
        _stream.ReadExactly(data);
        return data;
    }

    public List<byte[]> AllRecords() => Enumerable.Range(0, Count).Select(Record).ToList();
}

/// <summary>La cabecera de un libro MOBI o KF8 (registro 0): compresión, datos EXTH y dónde está cada cosa.</summary>
public sealed class MobiHeader
{
    public int Compression { get; private init; }
    public int TextLength { get; private init; }
    public int TextRecords { get; private init; }
    public int Encryption { get; private init; }
    public int HeaderLength { get; private init; }
    public int TextEncoding { get; private init; }
    public int Version { get; private init; }
    public int FirstNonBook { get; private init; }
    public int FirstImage { get; private init; }
    public int ExtraFlags { get; private init; }
    public int FdstIndex { get; private init; }
    public int NcxIndex { get; private init; }
    public int ChunkIndex { get; private init; }
    public int SkeletonIndex { get; private init; }
    public int GuideIndex { get; private init; }
    public string FullName { get; private init; } = "";
    public Dictionary<int, List<byte[]>> Exth { get; } = [];

    public bool IsKf8 => Version >= 8;

    public static MobiHeader? Parse(byte[] record)
    {
        if (record.Length < 132 || !record.AsSpan(16, 4).SequenceEqual("MOBI"u8)) return null;
        uint U32(int offset) => offset + 4 <= record.Length ? BinaryPrimitives.ReadUInt32BigEndian(record.AsSpan(offset)) : 0xFFFFFFFF;
        int Index(int offset) => U32(offset) is var v && v == 0xFFFFFFFF ? -1 : (int)v;
        var headerLength = (int)U32(20);
        var encoding = (int)U32(28);
        var header = new MobiHeader
        {
            Compression = BinaryPrimitives.ReadUInt16BigEndian(record),
            TextLength = (int)U32(4),
            TextRecords = BinaryPrimitives.ReadUInt16BigEndian(record.AsSpan(8)),
            Encryption = BinaryPrimitives.ReadUInt16BigEndian(record.AsSpan(12)),
            HeaderLength = headerLength,
            TextEncoding = encoding,
            Version = (int)U32(36),
            FirstNonBook = Index(80),
            FirstImage = Index(108),
            ExtraFlags = headerLength >= 0xE4 && 16 + 0xE4 <= record.Length ? BinaryPrimitives.ReadUInt16BigEndian(record.AsSpan(242)) : 0,
            FdstIndex = headerLength >= 0xE4 ? Index(192) : -1,
            NcxIndex = headerLength >= 0xE8 ? Index(244) : -1,
            ChunkIndex = headerLength >= 0xEC ? Index(248) : -1,
            SkeletonIndex = headerLength >= 0xF0 ? Index(252) : -1,
            GuideIndex = headerLength >= 0xF8 ? Index(260) : -1,
            FullName = ReadFullName(record, (int)U32(84), (int)U32(88), encoding),
        };
        if ((U32(128) & 0x40) != 0) ReadExth(record, 16 + headerLength, header.Exth);
        return header;
    }

    private static string ReadFullName(byte[] record, int offset, int length, int encoding)
    {
        if (offset <= 0 || length <= 0 || offset + length > record.Length) return "";
        return Decode(record.AsSpan(offset, length), encoding);
    }

    private static void ReadExth(byte[] record, int start, Dictionary<int, List<byte[]>> exth)
    {
        if (start + 12 > record.Length || !record.AsSpan(start, 4).SequenceEqual("EXTH"u8)) return;
        var count = BinaryPrimitives.ReadUInt32BigEndian(record.AsSpan(start + 8));
        var p = start + 12;
        for (var i = 0; i < count && p + 8 <= record.Length; i++)
        {
            var type = (int)BinaryPrimitives.ReadUInt32BigEndian(record.AsSpan(p));
            var length = (int)BinaryPrimitives.ReadUInt32BigEndian(record.AsSpan(p + 4));
            if (length < 8 || p + length > record.Length) break;
            if (!exth.TryGetValue(type, out var list)) exth[type] = list = [];
            list.Add(record.AsSpan(p + 8, length - 8).ToArray());
            p += length;
        }
    }

    public static string Decode(ReadOnlySpan<byte> bytes, int encoding) =>
        encoding == 1252 ? Encoding.GetEncoding(1252).GetString(bytes) : Encoding.UTF8.GetString(bytes);

    public string? Text(int type) => Exth.TryGetValue(type, out var list) && list.Count > 0
        ? Decode(list[0], TextEncoding).Trim('\0', ' ')
        : null;

    public IEnumerable<string> Texts(int type) => Exth.TryGetValue(type, out var list)
        ? list.Select(v => Decode(v, TextEncoding).Trim('\0', ' ')).Where(t => t.Length > 0)
        : [];

    public int? Number(int type) => Exth.TryGetValue(type, out var list) && list.Count > 0 && list[0].Length == 4
        ? (int)BinaryPrimitives.ReadUInt32BigEndian(list[0])
        : null;
}

/// <summary>Lo que se muestra de un libro de Kindle en la biblioteca.</summary>
public sealed record MobiInfo(
    string Title,
    IReadOnlyList<string> Authors,
    string? Asin,
    string? CdeType,
    string Language,
    bool HasDrm,
    bool IsKf8,
    string Publisher,
    string Description,
    bool IsDictionary);

/// <summary>Lee libros MOBI, AZW y AZW3: sus datos, la portada y (en KF8) el texto de cada capítulo.</summary>
public static class MobiReader
{
    public static MobiInfo? ReadInfo(Stream stream, out byte[]? cover, bool withCover = true)
    {
        cover = null;
        try
        {
            var pdb = PdbFile.Open(stream);
            if (pdb is null || pdb.Type != "BOOKMOBI") return null;
            var header = MobiHeader.Parse(pdb.Record(0));
            if (header is null) return null;

            var title = header.Text(503) is { Length: > 0 } updated ? updated : header.FullName;
            var authors = header.Texts(100)
                .SelectMany(a => a.Split([" & ", ";"], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                .Distinct()
                .ToList();
            var asin = header.Text(113) is { Length: > 0 } a113 ? a113 : header.Text(504);
            var info = new MobiInfo(title, authors, string.IsNullOrWhiteSpace(asin) ? null : asin, header.Text(501), header.Text(524) ?? "",
                header.Encryption != 0, header.IsKf8 || header.Exth.ContainsKey(121), header.Text(101) ?? "", header.Text(103) ?? "",
                header.Exth.ContainsKey(531) || header.Exth.ContainsKey(532) || header.Exth.ContainsKey(547));
            if (withCover) cover = ReadCover(pdb, header);
            return info;
        }
        catch (Exception ex) when (ex is IOException or EndOfStreamException or ArgumentException or BookFormatException)
        {
            return null;
        }
    }

    private static byte[]? ReadCover(PdbFile pdb, MobiHeader header)
    {
        if (header.FirstImage < 0) return null;
        foreach (var offset in new[] { header.Number(201), header.Number(202) })
        {
            if (offset is null or < 0 || offset == unchecked((int)0xFFFFFFFF)) continue;
            var record = pdb.Record(header.FirstImage + offset.Value);
            if (BookImages.Sniff(record) is not null) return record;
        }
        return null;
    }

    /// <summary>Un libro KF8 (AZW3) completo: sus capítulos reconstruidos, los flujos (CSS…) y los recursos.</summary>
    public sealed class Kf8Content
    {
        public List<string> Files { get; } = [];
        public List<byte[]> Flows { get; } = [];
        public List<byte[]> Resources { get; } = [];
        public MobiHeader Header { get; init; } = null!;
        public List<IndexEntry> Chunks { get; init; } = [];
        public List<IndexEntry> Skeletons { get; init; } = [];
        public List<IndexEntry> Ncx { get; init; } = [];
        public Dictionary<int, string> NcxStrings { get; init; } = [];
        public byte[] Text { get; init; } = [];
    }

    /// <summary>Lee un AZW3 (o la parte KF8 de un MOBI mixto) entero. Para comprobar las conversiones y pasar de Kindle a EPUB.</summary>
    public static Kf8Content ReadKf8(Stream stream)
    {
        var pdb = PdbFile.Open(stream) ?? throw new BookFormatException("No es un libro de Kindle.");
        var records = pdb.AllRecords();
        var header = MobiHeader.Parse(records[0]) ?? throw new BookFormatException("No es un libro de Kindle.");
        var start = 0;
        if (!header.IsKf8)
        {
            var boundary = header.Number(121);
            if (boundary is null or <= 0 || boundary >= records.Count) throw new BookFormatException("Es un MOBI antiguo, sin parte KF8.");
            start = boundary.Value;
            header = MobiHeader.Parse(records[start]) ?? throw new BookFormatException("La parte KF8 del libro está dañada.");
        }
        if (header.Encryption != 0) throw new BookFormatException("Este libro tiene DRM (protección anticopia).");
        if (header.Compression is not (1 or 2)) throw new BookFormatException("El libro usa una compresión que no se puede leer (HUFF/CDIC).");

        var text = new MemoryStream();
        for (var i = 1; i <= header.TextRecords; i++)
        {
            var record = records[start + i];
            var size = TrailingSize(record, header.ExtraFlags);
            var data = record.AsSpan(0, record.Length - size);
            text.Write(header.Compression == 2 ? PalmDoc.Decompress(data) : data);
        }
        var raw = text.ToArray();

        // Flujos (el texto de los capítulos es el 0; después, CSS y SVG)
        var flows = new List<byte[]>();
        if (header.FdstIndex >= 0 && records[start + header.FdstIndex] is var fdst && fdst.AsSpan(0, 4).SequenceEqual("FDST"u8))
        {
            var count = (int)KindleIndex.Get(fdst, 8);
            for (var k = 0; k < count; k++)
            {
                var from = (int)KindleIndex.Get(fdst, 12 + 8 * k);
                var to = (int)KindleIndex.Get(fdst, 16 + 8 * k);
                flows.Add(raw[from..Math.Min(to, raw.Length)]);
            }
        }
        else flows.Add(raw);

        var content = new Kf8Content
        {
            Header = header,
            Text = raw,
            Skeletons = header.SkeletonIndex >= 0 ? KindleIndex.Read(records, start + header.SkeletonIndex).Entries : [],
            Chunks = header.ChunkIndex >= 0 ? KindleIndex.Read(records, start + header.ChunkIndex).Entries : [],
        };
        if (header.NcxIndex >= 0)
        {
            var (entries, strings) = KindleIndex.Read(records, start + header.NcxIndex);
            content.Ncx.AddRange(entries);
            foreach (var (k, v) in strings) content.NcxStrings[k] = v;
        }
        content.Flows.AddRange(flows);

        // Capítulos: cada esqueleto con sus trozos metidos en su sitio
        var flow0 = flows[0];
        var chunk = 0;
        foreach (var skeleton in content.Skeletons)
        {
            var count = skeleton.Value(1);
            var position = skeleton.Value(6, 0);
            var length = skeleton.Value(6, 1);
            var file = new List<byte>(flow0.AsSpan(position, length).ToArray());
            var basePointer = position + length;
            for (var k = 0; k < count && chunk < content.Chunks.Count; k++, chunk++)
            {
                var entry = content.Chunks[chunk];
                var insert = int.Parse(entry.Key) - position;
                var size = entry.Value(6, 1);
                file.InsertRange(insert, flow0.AsSpan(basePointer, size).ToArray());
                basePointer += size;
            }
            content.Files.Add(Encoding.UTF8.GetString([.. file]));
        }

        // Recursos (imágenes y fuentes) hasta el FDST
        if (header.FirstImage >= 0)
        {
            for (var i = start + header.FirstImage; i < records.Count; i++)
            {
                var record = records[i];
                if (record.Length >= 4 && (record.AsSpan(0, 4).SequenceEqual("FDST"u8) || record.AsSpan(0, 4).SequenceEqual("FLIS"u8) ||
                                           record.AsSpan(0, 4).SequenceEqual("FCIS"u8) || record.AsSpan(0, 4).SequenceEqual("BOUN"u8))) break;
                content.Resources.Add(record);
            }
        }
        return content;
    }

    /// <summary>Bytes que hay que quitar al final de un registro de texto (datos para el índice y caracteres partidos).</summary>
    public static int TrailingSize(byte[] record, int flags)
    {
        var size = 0;
        for (var bit = 15; bit > 0; bit--)
        {
            if ((flags & (1 << bit)) == 0) continue;
            // Tamaño escrito hacia atrás desde el final
            var value = 0;
            var shift = 0;
            for (var k = 1; k <= 4 && record.Length - size - k >= 0; k++)
            {
                var b = record[record.Length - size - k];
                value |= (b & 0x7F) << shift;
                shift += 7;
                if ((b & 0x80) != 0) break;
            }
            size += value;
        }
        if ((flags & 1) != 0 && record.Length - size - 1 >= 0) size += (record[record.Length - size - 1] & 3) + 1;
        return Math.Min(size, record.Length);
    }
}

/// <summary>
/// Cambia los datos de identidad de un MOBI o AZW3 ya hecho (ASIN y tipo), sin tocar nada más: así el Kindle lo trata como
/// libro y le pone su portada.
/// </summary>
public static class MobiPatcher
{
    /// <summary>
    /// Devuelve el libro con ASIN (si no tenía) y tipo EBOK (si no tenía tipo), y el ASIN y el tipo con los que queda. Null si
    /// no se puede (DRM, formato raro).
    /// </summary>
    public static (byte[] Data, string Asin, string CdeType)? EnsureIdentity(byte[] file)
    {
        using var stream = new MemoryStream(file, writable: false);
        var pdb = PdbFile.Open(stream);
        if (pdb is null || pdb.Type != "BOOKMOBI") return null;
        var records = pdb.AllRecords();
        var header = MobiHeader.Parse(records[0]);
        if (header is null || header.Encryption != 0) return null;

        // Sin ASIN, uno sacado del propio archivo: si se vuelve a enviar, es el mismo libro (y la misma miniatura, sin dejar otra suelta).
        var asin = header.Text(113) is { Length: > 0 } existing ? existing
            : header.Text(504) is { Length: > 0 } other ? other
            : new Guid(System.Security.Cryptography.SHA256.HashData(file).AsSpan(0, 16)).ToString();
        var cdeType = header.Text(501) is { Length: 4 } type ? type : "EBOK";

        var changes = new Dictionary<int, byte[]>
        {
            [113] = Encoding.UTF8.GetBytes(asin),
            [501] = Encoding.UTF8.GetBytes(cdeType),
        };
        var patched = Patch(records[0], changes);
        if (patched is null) return null;
        records[0] = patched;

        // Los MOBI mixtos llevan una segunda cabecera (la de KF8), que es la que leen los Kindle actuales.
        if (header.Number(121) is { } boundary && boundary > 0 && boundary < records.Count && MobiHeader.Parse(records[boundary]) is not null)
        {
            var second = Patch(records[boundary], changes);
            if (second is null) return null;
            records[boundary] = second;
        }
        return (Rebuild(file, records), asin, cdeType);
    }

    private static byte[]? Patch(byte[] record, Dictionary<int, byte[]> changes)
    {
        var headerLength = (int)KindleIndex.Get(record, 20);
        var exthStart = 16 + headerLength;
        var flags = KindleIndex.Get(record, 128);
        var nameOffset = (int)KindleIndex.Get(record, 84);
        var nameLength = (int)KindleIndex.Get(record, 88);
        if (exthStart > record.Length || nameOffset < exthStart || nameOffset + nameLength > record.Length) return null;

        var entries = new List<(int Type, byte[] Value)>();
        if ((flags & 0x40) != 0 && record.AsSpan(exthStart, 4).SequenceEqual("EXTH"u8))
        {
            var count = (int)KindleIndex.Get(record, exthStart + 8);
            var p = exthStart + 12;
            for (var i = 0; i < count && p + 8 <= record.Length; i++)
            {
                var type = (int)KindleIndex.Get(record, p);
                var length = (int)KindleIndex.Get(record, p + 4);
                if (length < 8 || p + length > record.Length) return null;
                if (!changes.ContainsKey(type)) entries.Add((type, record.AsSpan(p + 8, length - 8).ToArray()));
                p += length;
            }
        }
        foreach (var (type, value) in changes) entries.Add((type, value));

        var exth = Kf8Writer.BuildExth(entries);
        var result = new MemoryStream();
        result.Write(record, 0, exthStart);
        result.Write(exth);
        var newNameOffset = (int)result.Position;
        result.Write(record, nameOffset, record.Length - nameOffset);
        var bytes = result.ToArray();
        KindleIndex.Put(bytes, 84, (uint)newNameOffset);
        KindleIndex.Put(bytes, 128, flags | 0x40);
        return bytes;
    }

    private static byte[] Rebuild(byte[] original, List<byte[]> records)
    {
        var output = new MemoryStream();
        var header = original.AsSpan(0, 78).ToArray();
        output.Write(header);
        var offset = 78 + 8 * records.Count + 2;
        for (var i = 0; i < records.Count; i++)
        {
            KindleIndex.WriteUInt32(output, (uint)offset);
            KindleIndex.WriteUInt32(output, BinaryPrimitives.ReadUInt32BigEndian(original.AsSpan(78 + 8 * i + 4)));
            offset += records[i].Length;
        }
        output.Write([0, 0]);
        foreach (var record in records) output.Write(record);
        return output.ToArray();
    }
}
