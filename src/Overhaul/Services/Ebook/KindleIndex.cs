using System.Buffers.Binary;
using System.IO;
using System.Text;

namespace Overhaul.Services.Ebook;

/// <summary>Un campo de las entradas de un índice: su número, cuántos valores lleva y su máscara en el byte de control (uno o varios bits).</summary>
public sealed record IndexTag(int Tag, int ValuesPerEntry, int Mask);

/// <summary>Una entrada de un índice: su clave y los valores de cada campo.</summary>
public sealed class IndexEntry(string key)
{
    public string Key { get; } = key;
    public Dictionary<int, List<int>> Values { get; } = [];

    public IndexEntry With(int tag, params int[] values)
    {
        Values[tag] = [.. values];
        return this;
    }

    public int Value(int tag, int index = 0) => Values.TryGetValue(tag, out var list) && index < list.Count ? list[index] : -1;
}

/// <summary>
/// Los índices de los libros de Kindle (registros INDX con su tabla TAGX e IDXT, y las cadenas en registros CNCX): cómo se
/// escriben y cómo se leen. Los usa el formato KF8 para los trozos de texto, los capítulos, el índice y la guía.
/// </summary>
public static class KindleIndex
{
    private const int HeaderLength = 0xC0;
    private const int MaxEntriesBytes = 0xF000;
    private const string Base32Digits = "0123456789ABCDEFGHIJKLMNOPQRSTUV";

    /// <summary>Escribe un índice: el registro de cabecera y los de datos (las entradas deben venir ordenadas por clave).</summary>
    public static List<byte[]> Build(IReadOnlyList<IndexTag> tags, IReadOnlyList<IndexEntry> entries, int cncxRecords)
    {
        // Entradas repartidas en registros de datos de menos de 64 KB (las posiciones de IDXT son de 16 bits).
        var groups = new List<List<byte[]>>();
        var groupKeys = new List<string>();
        var current = new List<byte[]>();
        var lastKey = "";
        var size = 0;
        foreach (var entry in entries)
        {
            var bytes = EncodeEntry(tags, entry);
            if (current.Count > 0 && size + bytes.Length + 2 * (current.Count + 1) > MaxEntriesBytes)
            {
                groups.Add(current);
                groupKeys.Add(lastKey);
                current = [];
                size = 0;
            }
            current.Add(bytes);
            size += bytes.Length;
            lastKey = entry.Key;
        }
        if (current.Count > 0)
        {
            groups.Add(current);
            groupKeys.Add(lastKey);
        }

        var records = new List<byte[]> { BuildHeader(tags, groups, groupKeys, entries.Count, cncxRecords) };
        foreach (var group in groups) records.Add(BuildData(group));
        return records;
    }

    private static byte[] EncodeEntry(IReadOnlyList<IndexTag> tags, IndexEntry entry)
    {
        var output = new MemoryStream();
        var key = Encoding.UTF8.GetBytes(entry.Key);
        output.WriteByte((byte)key.Length);
        output.Write(key);
        var control = 0;
        foreach (var tag in tags)
        {
            if (!entry.Values.TryGetValue(tag.Tag, out var values) || values.Count == 0) continue;
            var count = values.Count / tag.ValuesPerEntry;
            var shift = System.Numerics.BitOperations.TrailingZeroCount(tag.Mask);
            if ((count << shift) > tag.Mask) throw new InvalidOperationException($"Demasiados valores para el campo {tag.Tag} del índice.");
            control |= count << shift;
        }
        output.WriteByte((byte)control);
        foreach (var tag in tags)
        {
            if (!entry.Values.TryGetValue(tag.Tag, out var values)) continue;
            foreach (var value in values) WriteVarint(output, value);
        }
        return output.ToArray();
    }

    private static byte[] BuildHeader(IReadOnlyList<IndexTag> tags, List<List<byte[]>> groups, List<string> lastKeys, int total, int cncxRecords)
    {
        var output = new MemoryStream();
        var header = new byte[HeaderLength];
        "INDX"u8.CopyTo(header);
        Put(header, 4, HeaderLength);
        Put(header, 16, 2);
        Put(header, 24, (uint)groups.Count);
        Put(header, 28, 65001);
        Put(header, 32, 0xFFFFFFFF);
        Put(header, 36, (uint)total);
        Put(header, 52, (uint)cncxRecords);
        Put(header, 180, HeaderLength);
        output.Write(header);

        // TAGX: los campos de las entradas
        output.Write("TAGX"u8);
        WriteUInt32(output, (uint)(12 + 4 * (tags.Count + 1)));
        WriteUInt32(output, 1);
        foreach (var tag in tags) output.Write([(byte)tag.Tag, (byte)tag.ValuesPerEntry, (byte)tag.Mask, 0]);
        output.Write([0, 0, 0, 1]);

        // La última clave de cada registro de datos y cuántas entradas tiene
        var offsets = new List<int>();
        for (var g = 0; g < groups.Count; g++)
        {
            offsets.Add((int)output.Position);
            var key = Encoding.UTF8.GetBytes(lastKeys[g]);
            output.WriteByte((byte)key.Length);
            output.Write(key);
            WriteUInt16(output, (ushort)groups[g].Count);
        }
        Pad(output);
        var idxt = (int)output.Position;
        output.Write("IDXT"u8);
        foreach (var offset in offsets) WriteUInt16(output, (ushort)offset);
        Pad(output);

        var result = output.ToArray();
        Put(result, 20, (uint)idxt);
        return result;
    }

    private static byte[] BuildData(List<byte[]> entries)
    {
        var output = new MemoryStream();
        var header = new byte[HeaderLength];
        "INDX"u8.CopyTo(header);
        Put(header, 4, HeaderLength);
        Put(header, 12, 1);
        Put(header, 24, (uint)entries.Count);
        Put(header, 28, 0xFFFFFFFF);
        Put(header, 32, 0xFFFFFFFF);
        output.Write(header);
        var offsets = new List<int>();
        foreach (var entry in entries)
        {
            offsets.Add((int)output.Position);
            output.Write(entry);
        }
        Pad(output);
        var idxt = (int)output.Position;
        output.Write("IDXT"u8);
        foreach (var offset in offsets) WriteUInt16(output, (ushort)offset);
        Pad(output);
        var result = output.ToArray();
        Put(result, 20, (uint)idxt);
        return result;
    }

    // ---- Lectura ----

    /// <summary>Lee un índice a partir de su registro de cabecera. Devuelve las entradas y las cadenas de sus registros CNCX.</summary>
    public static (List<IndexEntry> Entries, Dictionary<int, string> Strings) Read(IReadOnlyList<byte[]> records, int headerIndex)
    {
        var header = records[headerIndex];
        if (header.Length < HeaderLength || !header.AsSpan(0, 4).SequenceEqual("INDX"u8)) throw new BookFormatException("Índice dañado en el libro.");
        var headerLength = (int)Get(header, 4);
        var dataRecords = (int)Get(header, 24);
        var cncxCount = (int)Get(header, 52);
        if (!header.AsSpan(headerLength, 4).SequenceEqual("TAGX"u8)) throw new BookFormatException("Índice sin tabla TAGX en el libro.");
        var tagxLength = (int)Get(header, headerLength + 4);
        var controlBytes = (int)Get(header, headerLength + 8);
        var tags = new List<(int Tag, int Values, int Mask, bool End)>();
        for (var p = headerLength + 12; p + 4 <= headerLength + tagxLength; p += 4)
        {
            tags.Add((header[p], header[p + 1], header[p + 2], header[p + 3] == 1));
        }

        var strings = new Dictionary<int, string>();
        for (var c = 0; c < cncxCount; c++)
        {
            var record = records[headerIndex + 1 + dataRecords + c];
            var p = 0;
            while (p < record.Length && record[p] != 0)
            {
                var start = p;
                var length = ReadVarint(record, ref p);
                if (p + length > record.Length) break;
                strings[c * 0x10000 + start] = Encoding.UTF8.GetString(record, p, length);
                p += length;
            }
        }

        var entries = new List<IndexEntry>();
        for (var r = 0; r < dataRecords; r++)
        {
            var data = records[headerIndex + 1 + r];
            var idxt = (int)Get(data, 20);
            var count = (int)Get(data, 24);
            for (var k = 0; k < count; k++)
            {
                var start = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(idxt + 4 + 2 * k));
                var end = k + 1 < count ? BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(idxt + 6 + 2 * k)) : idxt;
                var p = (int)start;
                var keyLength = data[p];
                var entry = new IndexEntry(Encoding.UTF8.GetString(data, p + 1, keyLength));
                p += 1 + keyLength;
                var control = data.AsSpan(p, controlBytes).ToArray();
                p += controlBytes;
                var controlIndex = 0;
                var pending = new List<(int Tag, int Values, int Count, bool IsByteCount)>();
                foreach (var (tag, values, mask, end_) in tags)
                {
                    if (end_)
                    {
                        controlIndex++;
                        continue;
                    }
                    var bits = control[controlIndex] & mask;
                    if (bits == 0) continue;
                    if (bits == mask && System.Numerics.BitOperations.PopCount((uint)mask) > 1)
                    {
                        pending.Add((tag, values, ReadVarint(data, ref p), true));
                        continue;
                    }
                    pending.Add((tag, values, bits >> System.Numerics.BitOperations.TrailingZeroCount(mask), false));
                }
                foreach (var (tag, values, amount, isByteCount) in pending)
                {
                    var list = new List<int>();
                    if (isByteCount)
                    {
                        var stop = p + amount;
                        while (p < stop) list.Add(ReadVarint(data, ref p));
                    }
                    else
                    {
                        for (var v = 0; v < amount * values; v++) list.Add(ReadVarint(data, ref p));
                    }
                    entry.Values[tag] = list;
                }
                if (p > end) throw new BookFormatException("Entrada de índice dañada en el libro.");
                entries.Add(entry);
            }
        }
        return (entries, strings);
    }

    // ---- Utilidades ----

    /// <summary>Entero de longitud variable con 7 bits por byte; el último byte lleva el bit alto.</summary>
    public static void WriteVarint(Stream output, int value)
    {
        Span<byte> buffer = stackalloc byte[5];
        var k = buffer.Length;
        buffer[--k] = (byte)((value & 0x7F) | 0x80);
        value >>>= 7;
        while (value > 0)
        {
            buffer[--k] = (byte)(value & 0x7F);
            value >>>= 7;
        }
        output.Write(buffer[k..]);
    }

    public static int ReadVarint(byte[] data, ref int position)
    {
        var value = 0;
        while (position < data.Length)
        {
            var b = data[position++];
            value = (value << 7) | (b & 0x7F);
            if ((b & 0x80) != 0) break;
        }
        return value;
    }

    public static string ToBase32(int value, int width)
    {
        var chars = new char[width];
        for (var i = width - 1; i >= 0; i--)
        {
            chars[i] = Base32Digits[value & 31];
            value >>= 5;
        }
        return new string(chars);
    }

    public static string ToBase32(int value)
    {
        if (value == 0) return "0";
        var text = new StringBuilder();
        while (value > 0)
        {
            text.Insert(0, Base32Digits[value & 31]);
            value >>= 5;
        }
        return text.ToString();
    }

    public static int FromBase32(string text)
    {
        var value = 0;
        foreach (var c in text.ToUpperInvariant()) value = value * 32 + Base32Digits.IndexOf(c);
        return value;
    }

    internal static void Put(byte[] buffer, int offset, uint value) => BinaryPrimitives.WriteUInt32BigEndian(buffer.AsSpan(offset), value);

    internal static uint Get(byte[] buffer, int offset) => BinaryPrimitives.ReadUInt32BigEndian(buffer.AsSpan(offset));

    internal static void WriteUInt32(Stream output, uint value)
    {
        Span<byte> buffer = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(buffer, value);
        output.Write(buffer);
    }

    internal static void WriteUInt16(Stream output, ushort value)
    {
        Span<byte> buffer = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(buffer, value);
        output.Write(buffer);
    }

    private static void Pad(Stream output)
    {
        while (output.Position % 4 != 0) output.WriteByte(0);
    }
}

/// <summary>Las cadenas de un índice (registros CNCX): cada una se guarda una vez y se referencia por su posición.</summary>
public sealed class CncxBuilder
{
    private const int RecordLimit = 0xF000;
    private readonly Dictionary<string, int> _offsets = new(StringComparer.Ordinal);
    private readonly List<MemoryStream> _records = [new()];

    public int Add(string text)
    {
        if (_offsets.TryGetValue(text, out var existing)) return existing;
        var bytes = Encoding.UTF8.GetBytes(text);
        if (bytes.Length > 500) bytes = Encoding.UTF8.GetBytes(text[..Math.Min(text.Length, 160)]);
        var record = _records[^1];
        if (record.Length + bytes.Length + 5 > RecordLimit)
        {
            record = new MemoryStream();
            _records.Add(record);
        }
        var offset = (_records.Count - 1) * 0x10000 + (int)record.Length;
        KindleIndex.WriteVarint(record, bytes.Length);
        record.Write(bytes);
        _offsets[text] = offset;
        return offset;
    }

    public List<byte[]> Records()
    {
        if (_records[0].Length == 0) return [];
        return _records.Select(r =>
        {
            while (r.Length % 4 != 0) r.WriteByte(0);
            return r.ToArray();
        }).ToList();
    }
}
