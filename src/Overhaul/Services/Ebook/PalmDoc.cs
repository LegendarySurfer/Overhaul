using System.IO;

namespace Overhaul.Services.Ebook;

/// <summary>
/// La compresión de los libros de Kindle (PalmDOC, una variante sencilla de LZ77): cada bloque de 4096 bytes de texto se
/// comprime por separado.
/// </summary>
public static class PalmDoc
{
    private const int Window = 2047;
    private const int MaxMatch = 10;
    private const int HashSize = 1 << 15;

    public static byte[] Compress(ReadOnlySpan<byte> input)
    {
        var n = input.Length;
        var output = new MemoryStream(n + n / 8 + 16);
        var head = new int[HashSize];
        Array.Fill(head, -1);
        var previous = new int[Math.Max(n, 1)];

        static int Hash(ReadOnlySpan<byte> data, int p) => ((data[p] << 10) ^ (data[p + 1] << 5) ^ data[p + 2]) & (HashSize - 1);

        static void Remember(int p, ReadOnlySpan<byte> data, int[] head, int[] previous)
        {
            if (p + 3 > data.Length) return;
            var h = Hash(data, p);
            previous[p] = head[h];
            head[h] = p;
        }

        var i = 0;
        while (i < n)
        {
            // La coincidencia más larga (3 a 10 bytes) en los 2047 bytes anteriores
            var bestLength = 0;
            var bestDistance = 0;
            if (i + 3 <= n)
            {
                var max = Math.Min(MaxMatch, n - i);
                for (var j = head[Hash(input, i)]; j >= 0 && i - j <= Window; j = previous[j])
                {
                    var length = 0;
                    while (length < max && input[j + length] == input[i + length]) length++;
                    if (length <= bestLength) continue;
                    bestLength = length;
                    bestDistance = i - j;
                    if (length == max) break;
                }
            }
            if (bestLength >= 3)
            {
                var code = 0x8000 | (bestDistance << 3) | (bestLength - 3);
                output.WriteByte((byte)(code >> 8));
                output.WriteByte((byte)code);
                for (var k = 0; k < bestLength; k++) Remember(i + k, input, head, previous);
                i += bestLength;
                continue;
            }

            var c = input[i];
            // Un espacio seguido de un carácter de 0x40 a 0x7F cabe en un byte.
            if (c == 0x20 && i + 1 < n && input[i + 1] is >= 0x40 and <= 0x7F)
            {
                output.WriteByte((byte)(input[i + 1] ^ 0x80));
                Remember(i, input, head, previous);
                Remember(i + 1, input, head, previous);
                i += 2;
                continue;
            }
            if (c == 0 || c is >= 0x09 and <= 0x7F)
            {
                output.WriteByte(c);
                Remember(i, input, head, previous);
                i++;
                continue;
            }

            // Bytes que no se pueden escribir solos (0x01-0x08 y 0x80-0xFF): en tandas de hasta 8, precedidas de su número.
            var start = i;
            while (i < n && i - start < 8 && (input[i] >= 0x80 || input[i] is >= 1 and <= 8))
            {
                Remember(i, input, head, previous);
                i++;
            }
            output.WriteByte((byte)(i - start));
            output.Write(input[start..i]);
        }
        return output.ToArray();
    }

    public static byte[] Decompress(ReadOnlySpan<byte> input)
    {
        var output = new List<byte>(input.Length * 2);
        var i = 0;
        while (i < input.Length)
        {
            var c = input[i++];
            if (c is >= 1 and <= 8)
            {
                for (var k = 0; k < c && i < input.Length; k++) output.Add(input[i++]);
            }
            else if (c < 0x80) output.Add(c);
            else if (c >= 0xC0)
            {
                output.Add(0x20);
                output.Add((byte)(c ^ 0x80));
            }
            else
            {
                if (i >= input.Length) break;
                var code = (c << 8) | input[i++];
                var distance = (code >> 3) & 0x7FF;
                var length = (code & 7) + 3;
                if (distance == 0 || distance > output.Count) throw new BookFormatException("El texto comprimido del libro está dañado.");
                for (var k = 0; k < length; k++) output.Add(output[^distance]);
            }
        }
        return [.. output];
    }
}
