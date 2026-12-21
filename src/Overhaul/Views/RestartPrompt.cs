using System.Diagnostics;
using System.Windows;
using Overhaul.Services;

namespace Overhaul.Views;

/// <summary>Reiniciar el equipo después de preguntar (Actualizar, Reparar Windows…).</summary>
internal static class RestartPrompt
{
    /// <param name="from">Un control de la ventana, para que el aviso salga encima de ella.</param>
    /// <param name="reason">Para qué, empezando por «para…»: sale en el aviso de Windows y en el registro.</param>
    public static void Ask(DependencyObject from, string reason)
    {
        var answer = MessageBox.Show(Window.GetWindow(from)!,
            "El equipo se reiniciará en unos segundos. Guarda antes lo que tengas abierto en otros programas.\n\n¿Reiniciar ahora?",
            "Overhaul", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (answer == MessageBoxResult.Yes) Restart(reason);
    }

    /// <summary>Reinicia sin preguntar, para cuando el usuario ya lo ha elegido en otro aviso.</summary>
    public static void Restart(string reason)
    {
        try
        {
            Log.Info($"Reiniciando el equipo {reason}.");
            Process.Start(new ProcessStartInfo("shutdown.exe", $"/r /t 5 /c \"Overhaul: reinicio {reason}.\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
            })?.Dispose();
        }
        catch (Exception ex)
        {
            Log.Error("No se ha podido reiniciar el equipo", ex);
        }
    }
}
