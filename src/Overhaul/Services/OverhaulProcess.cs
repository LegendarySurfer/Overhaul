using System.ComponentModel;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.IO;

namespace Overhaul.Services;

/// <summary>Abrir otro Overhaul: la copia temporal, el del USB al volver o la versión nueva al actualizarse.</summary>
public static class OverhaulProcess
{
    /// <summary>
    /// «--esperar &lt;id del proceso&gt;»: el Overhaul nuevo espera a que se cierre el que lo ha abierto. Lo usan la copia
    /// temporal y el actualizador, también entre versiones distintas: no cambiarlo.
    /// </summary>
    public const string WaitArgument = "--esperar";

    /// <summary>
    /// Abre un exe con sus argumentos, con su carpeta como carpeta de trabajo. Este Overhaul ya es administrador: el nuevo
    /// también lo será, sin otro aviso de Windows. Devuelve false (con el error) si no se ha podido abrir.
    /// </summary>
    public static bool TryStart(string exe, IEnumerable<string> arguments, [NotNullWhen(false)] out Exception? error)
    {
        try
        {
            var startInfo = new ProcessStartInfo(exe) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(exe)! };
            foreach (var argument in arguments) startInfo.ArgumentList.Add(argument);
            Process.Start(startInfo)?.Dispose();
            error = null;
            return true;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException)
        {
            error = ex;
            return false;
        }
    }
}
