using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Overhaul.Services.Ebook;

/// <summary>Las imágenes de los libros: qué son, y cómo dejarlas listas para el lector (formato, tamaño, portada y miniaturas).</summary>
public static class BookImages
{
    /// <summary>
    /// Los errores de una imagen que no se puede leer (dañada, sin códec en Windows, con medidas imposibles…),
    /// para tratarla como imagen que falta y no como fallo del programa.
    /// </summary>
    public static bool IsUnreadable(Exception ex) => ex is NotSupportedException or FileFormatException or InvalidOperationException or ArgumentException
        or IOException or OverflowException or System.Runtime.InteropServices.COMException;

    // Lo que admite un Kindle sin problemas: más grande se reduce (la pantalla más grande, la del Scribe, es de 1860×2480).
    private const int MaxSide = 2560;
    private const int MaxBytes = 2_500_000;

    /// <summary>El tipo de una imagen por sus primeros bytes, o null si no es una imagen conocida.</summary>
    public static string? Sniff(ReadOnlySpan<byte> data)
    {
        if (data.Length < 12) return null;
        if (data[0] == 0xFF && data[1] == 0xD8 && data[2] == 0xFF) return "image/jpeg";
        if (data[..8].SequenceEqual((ReadOnlySpan<byte>)[0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A])) return "image/png";
        if (data[..4].SequenceEqual("GIF8"u8)) return "image/gif";
        if (data[..2].SequenceEqual("BM"u8)) return "image/bmp";
        if (data[..4].SequenceEqual("RIFF"u8) && data[8..12].SequenceEqual("WEBP"u8)) return "image/webp";
        if (data[..4].SequenceEqual("II*\0"u8) || data[..4].SequenceEqual("MM\0*"u8)) return "image/tiff";
        return null;
    }

    /// <summary>Si un JPEG es progresivo (los Kindle antiguos no los muestran bien).</summary>
    public static bool IsProgressiveJpeg(ReadOnlySpan<byte> data)
    {
        var i = 2;
        while (i + 4 <= data.Length && data[i] == 0xFF)
        {
            var marker = data[i + 1];
            if (marker == 0xC2) return true;
            if (marker is 0xC0 or 0xC1 or 0xDA) return false;
            i += 2 + ((data[i + 2] << 8) | data[i + 3]);
        }
        return false;
    }

    /// <summary>
    /// Deja una imagen lista para un Kindle: JPEG (no progresivo, en RGB), PNG o GIF, y no más grande de lo que hace falta.
    /// Devuelve los bytes y el tipo; si no se puede leer, null.
    /// </summary>
    public static (byte[] Data, string MediaType)? ForKindle(byte[] data)
    {
        var type = Sniff(data);
        if (type is null) return null;
        try
        {
            // Primero solo la cabecera: la mayoría de las imágenes ya valen tal cual y no hace falta decodificarlas.
            var frame = Open(data);
            var big = Math.Max(frame.PixelWidth, frame.PixelHeight) > MaxSide || data.Length > MaxBytes;
            var odd = type is "image/bmp" or "image/webp" or "image/tiff" ||
                      (type == "image/jpeg" && (IsProgressiveJpeg(data) || frame.Format == PixelFormats.Cmyk32));
            if (!big && !odd) return (data, type);

            var source = Fit(frame, MaxSide, MaxSide);
            // Las que tienen transparencia o son dibujos (PNG, GIF) siguen en PNG; las fotos, en JPEG.
            if (type is "image/png" or "image/gif" or "image/bmp" or "image/tiff" && (HasAlpha(source) || !big))
            {
                var png = EncodePng(source);
                if (png.Length <= MaxBytes) return (png, "image/png");
            }
            return (EncodeJpeg(source, 85), "image/jpeg");
        }
        catch (Exception ex) when (IsUnreadable(ex))
        {
            // Sin códec para esa imagen (por ejemplo WebP sin la extensión de Windows): si ya es de un tipo que el Kindle lee, tal cual.
            return type is "image/jpeg" or "image/png" or "image/gif" ? (data, type) : null;
        }
    }

    /// <summary>La portada en JPEG para el libro: la original si ya vale, o convertida (con fondo blanco si era transparente).</summary>
    public static byte[] CoverJpeg(byte[] data)
    {
        var frame = Open(data);
        if (Sniff(data) == "image/jpeg" && !IsProgressiveJpeg(data) && frame.Format != PixelFormats.Cmyk32 &&
            Math.Max(frame.PixelWidth, frame.PixelHeight) <= MaxSide && data.Length <= MaxBytes)
        {
            return data;
        }
        return EncodeJpeg(Fit(frame, 1600, MaxSide), 90);
    }

    /// <summary>Miniatura en JPEG de la altura dada (el ancho, proporcional).</summary>
    public static byte[] Thumbnail(byte[] data, int height, int quality = 90)
    {
        var frame = Decode(data);
        var width = Math.Max(1, (int)Math.Round(frame.PixelWidth * (double)height / frame.PixelHeight));
        return EncodeJpeg(Fit(frame, width, height, upscale: true), quality);
    }

    /// <summary>Ancho y alto de una imagen (leídos de su cabecera), o null si no se puede leer.</summary>
    public static (int Width, int Height)? Size(byte[] data)
    {
        try
        {
            var frame = Open(data);
            return (frame.PixelWidth, frame.PixelHeight);
        }
        catch (Exception ex) when (IsUnreadable(ex))
        {
            return null;
        }
    }

    /// <summary>Si la imagen se puede decodificar entera (una cabecera buena no basta: el resto puede estar dañado).</summary>
    public static bool CanDecode(byte[] data)
    {
        try
        {
            Decode(data);
            return true;
        }
        catch (Exception ex) when (IsUnreadable(ex))
        {
            return false;
        }
    }

    /// <summary>Una imagen pequeña para mostrar en pantalla (se puede usar desde cualquier hilo).</summary>
    public static BitmapSource? ForDisplay(byte[]? data, int width)
    {
        if (data is null || Sniff(data) is null) return null;
        try
        {
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            image.DecodePixelWidth = width;
            image.StreamSource = new MemoryStream(data);
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch (Exception ex) when (IsUnreadable(ex))
        {
            return null;
        }
    }

    // ---- Interno ----

    // Solo abre la imagen: las medidas y el formato salen de la cabecera, y los píxeles se decodifican cuando se usan.
    private static BitmapFrame Open(byte[] data) =>
        BitmapDecoder.Create(new MemoryStream(data, writable: false), BitmapCreateOptions.PreservePixelFormat | BitmapCreateOptions.IgnoreColorProfile,
            BitmapCacheOption.None).Frames[0];

    private static BitmapSource Decode(byte[] data)
    {
        var decoder = BitmapDecoder.Create(new MemoryStream(data), BitmapCreateOptions.PreservePixelFormat | BitmapCreateOptions.IgnoreColorProfile,
            BitmapCacheOption.OnLoad);
        var frame = decoder.Frames[0];
        frame.Freeze();
        return frame;
    }

    // Reduce (o amplía, si se pide) para caber en width×height, conservando la proporción, y pasa a 32 bits (BGRA, con su
    // transparencia: el fondo blanco lo pone EncodeJpeg; el PNG la conserva).
    private static BitmapSource Fit(BitmapSource source, int width, int height, bool upscale = false)
    {
        var scale = Math.Min((double)width / source.PixelWidth, (double)height / source.PixelHeight);
        if (!upscale) scale = Math.Min(scale, 1);
        BitmapSource result = source;
        if (Math.Abs(scale - 1) > 0.001)
        {
            var scaled = new TransformedBitmap(source, new ScaleTransform(scale, scale));
            scaled.Freeze();
            result = scaled;
        }
        var converted = new FormatConvertedBitmap(result, PixelFormats.Bgra32, null, 0);
        converted.Freeze();
        return converted;
    }

    private static bool HasAlpha(BitmapSource source)
    {
        var stride = source.PixelWidth * 4;
        var pixels = new byte[stride * source.PixelHeight];
        source.CopyPixels(pixels, stride, 0);
        for (var i = 3; i < pixels.Length; i += 4)
        {
            if (pixels[i] != 255) return true;
        }
        return false;
    }

    private static byte[] EncodePng(BitmapSource source)
    {
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(source));
        using var output = new MemoryStream();
        encoder.Save(output);
        return output.ToArray();
    }

    // JPEG normal (no progresivo) en RGB; lo transparente queda blanco.
    private static byte[] EncodeJpeg(BitmapSource source, int quality)
    {
        var bgra = source.Format == PixelFormats.Bgra32 ? source : new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
        var width = bgra.PixelWidth;
        var height = bgra.PixelHeight;
        var stride = width * 4;
        var pixels = new byte[stride * height];
        bgra.CopyPixels(pixels, stride, 0);
        var rgb = new byte[width * 3 * height];
        for (int i = 0, j = 0; i < pixels.Length; i += 4, j += 3)
        {
            var alpha = pixels[i + 3];
            for (var c = 0; c < 3; c++) rgb[j + c] = (byte)((pixels[i + c] * alpha + 255 * (255 - alpha)) / 255);
        }
        var flat = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgr24, null, rgb, width * 3);
        var encoder = new JpegBitmapEncoder { QualityLevel = quality };
        encoder.Frames.Add(BitmapFrame.Create(flat));
        using var output = new MemoryStream();
        encoder.Save(output);
        return output.ToArray();
    }

    /// <summary>Una portada sencilla con el título y el autor, para los libros que no traen ninguna.</summary>
    public static byte[] GenerateCover(string title, string author)
    {
        byte[] Render()
        {
            const int width = 1200;
            const int height = 1800;
            var visual = new DrawingVisual();
            using (var dc = visual.RenderOpen())
            {
                var background = new LinearGradientBrush(Color.FromRgb(0x2B, 0x3A, 0x55), Color.FromRgb(0x14, 0x1C, 0x2B), 90);
                dc.DrawRectangle(background, null, new Rect(0, 0, width, height));
                var accent = new SolidColorBrush(Color.FromRgb(0xE0, 0xB8, 0x5C));
                dc.DrawRectangle(accent, null, new Rect(120, 560, width - 240, 6));
                var typeface = new Typeface(new FontFamily("Georgia"), FontStyles.Normal, FontWeights.Bold, FontStretches.Normal);
                var titleText = new FormattedText(title, System.Globalization.CultureInfo.CurrentCulture, FlowDirection.LeftToRight, typeface, 110,
                    Brushes.White, 1.0)
                {
                    MaxTextWidth = width - 240,
                    MaxTextHeight = 820,
                    TextAlignment = TextAlignment.Center,
                    Trimming = TextTrimming.WordEllipsis,
                };
                dc.DrawText(titleText, new Point(120, 620));
                var authorText = new FormattedText(author, System.Globalization.CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                    new Typeface("Georgia"), 64, accent, 1.0)
                {
                    MaxTextWidth = width - 240,
                    MaxTextHeight = 260,
                    TextAlignment = TextAlignment.Center,
                    Trimming = TextTrimming.WordEllipsis,
                };
                dc.DrawText(authorText, new Point(120, 1480));
            }
            var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(visual);
            bitmap.Freeze();
            return EncodeJpeg(new FormatConvertedBitmap(bitmap, PixelFormats.Bgra32, null, 0), 90);
        }

        // WPF solo dibuja en hilos STA: si este no lo es, en uno propio.
        if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA) return Render();
        byte[]? result = null;
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try { result = Render(); }
            catch (Exception ex) { error = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (error is not null) throw error;
        return result!;
    }
}
