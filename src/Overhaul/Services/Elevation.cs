using System.ComponentModel;
using System.Diagnostics;
using System.Security.Principal;

namespace Overhaul.Services;

public static class Elevation
{
    private const int ErrorCancelled = 1223; // El usuario ha rechazado el aviso de UAC.

    public static bool IsAdministrator()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }

    /// <summary>Vuelve a abrir Overhaul como administrador. Devuelve false si el usuario rechaza el aviso de Windows.</summary>
    public static bool TryRestartElevated(IEnumerable<string> arguments)
    {
        var startInfo = new ProcessStartInfo(Environment.ProcessPath!)
        {
            UseShellExecute = true,
            Verb = "runas",
            WorkingDirectory = AppPaths.Root,
        };
        foreach (var argument in arguments) startInfo.ArgumentList.Add(argument);

        try
        {
            Process.Start(startInfo)?.Dispose();
            return true;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == ErrorCancelled)
        {
            return false;
        }
    }
}
