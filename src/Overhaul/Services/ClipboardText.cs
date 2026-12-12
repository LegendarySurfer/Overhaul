using System.Windows;

namespace Overhaul.Services;

/// <summary>Copiar texto al portapapeles sin que un fallo tumbe nada (otro programa puede tenerlo abierto en ese momento).</summary>
public static class ClipboardText
{
    public static void Copy(string? text)
    {
        if (string.IsNullOrEmpty(text)) return;
        try
        {
            Clipboard.SetText(text);
        }
        catch (Exception ex)
        {
            Log.Warning($"No se ha podido copiar al portapapeles: {ex.Message}");
        }
    }
}
