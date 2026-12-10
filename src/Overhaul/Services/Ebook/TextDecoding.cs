using System.Text;
using System.Text.RegularExpressions;

namespace Overhaul.Services.Ebook;

/// <summary>Convierte a texto los archivos de los libros, adivinando su codificación si no la dicen.</summary>
public static partial class TextDecoding
{
    // Las codificaciones antiguas (Windows-1252 y demás) las registra App al arrancar.
    private static readonly UTF8Encoding StrictUtf8 = new(false, throwOnInvalidBytes: true);

    public static string Decode(byte[] data)
    {
        if (data.Length >= 3 && data[0] == 0xEF && data[1] == 0xBB && data[2] == 0xBF) return Encoding.UTF8.GetString(data, 3, data.Length - 3);
        if (data.Length >= 2 && data[0] == 0xFF && data[1] == 0xFE) return Encoding.Unicode.GetString(data, 2, data.Length - 2);
        if (data.Length >= 2 && data[0] == 0xFE && data[1] == 0xFF) return Encoding.BigEndianUnicode.GetString(data, 2, data.Length - 2);

        // Lo que diga el propio archivo (<?xml encoding="…"?> o <meta charset="…">), mirando solo el principio.
        var head = Encoding.ASCII.GetString(data, 0, Math.Min(data.Length, 2048));
        var declared = DeclaredEncoding().Match(head);
        if (declared.Success)
        {
            var name = declared.Groups[1].Value.Trim().ToLowerInvariant();
            // Si la declaración se ha podido leer como ASCII, el archivo no es UTF-16 ni UTF-32 (sin BOM): esa declaración está mal.
            // «ASCII» suele querer decir «no lo sé»: se adivina como si no dijera nada. Latin-1, como los navegadores: Windows-1252.
            if (name is "iso-8859-1" or "latin1" or "l1" or "iso8859-1" or "cp1252" or "windows-1252") return Encoding.GetEncoding(1252).GetString(data);
            if (!name.StartsWith("utf-16", StringComparison.Ordinal) && !name.StartsWith("utf-32", StringComparison.Ordinal) &&
                name is not ("utf-8" or "utf8" or "unicode" or "ucs-2" or "us-ascii" or "ascii"))
            {
                try { return Encoding.GetEncoding(name).GetString(data); }
                catch (ArgumentException) { }
            }
        }
        try { return StrictUtf8.GetString(data); }
        catch (DecoderFallbackException) { return Encoding.GetEncoding(1252).GetString(data); }
    }

    [GeneratedRegex("""(?:encoding|charset)\s*=\s*["']?([A-Za-z0-9_\-]+)""", RegexOptions.IgnoreCase)]
    private static partial Regex DeclaredEncoding();
}
