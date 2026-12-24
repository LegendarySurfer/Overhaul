using System.Diagnostics;
using System.IO;
using System.Text;

namespace Overhaul.Services.Usb;

/// <summary>
/// Expulsar un USB con seguridad. El USB desde el que se ejecuta Overhaul no se puede expulsar con Overhaul abierto: se
/// deja preparado un script que espera a que Overhaul se cierre, lo expulsa y avisa de cuándo se puede retirar.
/// </summary>
public static class UsbEject
{
    private const string ScriptName = "expulsar.ps1";
    private const string SourceName = "DeviceEject.cs";

    /// <summary>Expulsa un USB (que no sea el de Overhaul). Si Windows no deja, lanza una excepción con el motivo.</summary>
    public static async Task EjectAsync(UsbDisk disk, TaskContext context)
    {
        if (disk.HostsOverhaul) throw new InvalidOperationException("Overhaul se está ejecutando desde él.");
        if (disk.DevicePath.Length == 0) throw new InvalidOperationException("Windows no da la ruta del dispositivo.");

        context.Report("Pidiendo a Windows que lo expulse…");
        var dryRun = DryRun;
        var (reason, device) = await Task.Run(() =>
        {
            var why = DeviceEject.Eject(disk.DevicePath, attempts: 3, dryRun, out var ejected);
            return (why, ejected);
        });
        if (reason.Length > 0) throw new InvalidOperationException($"No se puede expulsar {disk.Name}: {reason}.");

        if (dryRun)
        {
            Log.Warning($"Prueba (OVERHAUL_EXPULSAR_EN_SECO): se expulsaría {device}. No se ha expulsado nada.");
            return;
        }
        Log.Debug($"Expulsado: {device}.");
        Log.Success($"{disk.Name} expulsado: ya puedes retirarlo.");
    }

    /// <summary>
    /// Para el USB desde el que se ejecuta Overhaul: deja en %TEMP% un script que espera a que Overhaul se cierre, expulsa
    /// el USB y avisa. Devuelve true si el script se ha puesto en marcha: entonces hay que cerrar Overhaul.
    /// </summary>
    public static bool CloseAndEject(UsbDisk disk)
    {
        if (disk.DevicePath.Length == 0)
        {
            Log.Warning($"No se puede expulsar {disk.Name}: Windows no da la ruta del dispositivo.");
            return false;
        }
        try
        {
            // Fuera del USB (el script no puede estar en lo que va a expulsar) y en una carpeta propia, que el script borra.
            var folder = Path.Combine(Path.GetTempPath(), $"Overhaul-expulsar-{Environment.ProcessId}");
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, SourceName), NativeSource(), new UTF8Encoding(true));
            // Con BOM: Windows PowerShell 5.1 lee los .ps1 sin BOM como ANSI y estropearía las tildes de los avisos.
            File.WriteAllText(Path.Combine(folder, ScriptName), Script, new UTF8Encoding(true));

            var startInfo = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"))
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                // No en su carpeta: Windows no deja borrar la carpeta en la que trabaja un programa.
                WorkingDirectory = Path.GetTempPath(),
            };
            foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-WindowStyle", "Hidden",
                         "-File", Path.Combine(folder, ScriptName), "-WaitFor", Environment.ProcessId.ToString(),
                         "-Disk", disk.DevicePath, "-Name", disk.Name })
            {
                startInfo.ArgumentList.Add(argument);
            }
            if (DryRun) startInfo.ArgumentList.Add("-DryRun");
            Process.Start(startInfo)?.Dispose();

            Log.Info($"Overhaul se cierra para expulsar {disk.Name}: cuando se pueda retirar, aparecerá un aviso." +
                     (DryRun ? " (Prueba: OVERHAUL_EXPULSAR_EN_SECO, no se expulsará nada.)" : ""));
            return true;
        }
        catch (Exception ex)
        {
            Log.Error($"No se ha podido preparar la expulsión de {disk.Name}", ex);
            return false;
        }
    }

    /// <summary>El código de DeviceEject, que va dentro de Overhaul.exe para que el script lo compile.</summary>
    private static string NativeSource()
    {
        using var stream = typeof(UsbEject).Assembly.GetManifestResourceStream(SourceName)
                           ?? throw new InvalidOperationException($"Falta {SourceName} dentro de Overhaul.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    /// <summary>
    /// Solo en Debug: con OVERHAUL_EXPULSAR_EN_SECO=1 se busca el dispositivo pero no se expulsa nada, para probar los botones
    /// sin tener que volver a conectar el USB.
    /// </summary>
    private static bool DryRun
    {
        get
        {
#if DEBUG
            return Environment.GetEnvironmentVariable("OVERHAUL_EXPULSAR_EN_SECO") == "1";
#else
            return false;
#endif
        }
    }

    private const string Script = """
        # Overhaul: expulsa el USB desde el que se ejecutaba Overhaul, en cuanto Overhaul se cierra, y avisa de cuándo se puede
        # retirar. Lo crea Overhaul («Cerrar y expulsar») en una carpeta temporal, que se borra al terminar.
        param([int]$WaitFor, [string]$Disk, [string]$Name, [switch]$DryRun)

        $folder = $PSScriptRoot
        try {
            Add-Type -Path (Join-Path $folder 'DeviceEject.cs')
            if ($WaitFor -gt 0) { Wait-Process -Id $WaitFor -Timeout 120 -ErrorAction SilentlyContinue }

            # Al cerrarse Overhaul, Windows tarda un poco en soltar sus archivos: se reintenta durante unos 10 segundos.
            $device = ''
            $reason = [Overhaul.Services.Usb.DeviceEject]::Eject($Disk, 6, $DryRun.IsPresent, [ref]$device)
            if ($reason -ne '') {
                [Overhaul.Services.Usb.DeviceEject]::ShowMessage(
                    "No se ha podido expulsar $($Name): $reason.`n`nCuando nada lo esté usando, expúlsalo con el icono «Quitar hardware de forma segura» de la barra de tareas.",
                    'Overhaul', $true)
            } elseif ($DryRun) {
                [Overhaul.Services.Usb.DeviceEject]::ShowMessage(
                    "Prueba: se expulsaría $device.`n`nNo se ha expulsado nada.", 'Overhaul', $false)
            } else {
                [Overhaul.Services.Usb.DeviceEject]::ShowMessage("Ya puedes retirar $Name.", 'Overhaul', $false)
            }
        } catch {
            Add-Type -AssemblyName PresentationFramework
            [System.Windows.MessageBox]::Show(
                "No se ha podido expulsar $($Name): $($_.Exception.Message)`n`nExpúlsalo con el icono «Quitar hardware de forma segura» de la barra de tareas.",
                'Overhaul', 'OK', 'Warning') | Out-Null
        } finally {
            Remove-Item -LiteralPath $folder -Recurse -Force -ErrorAction SilentlyContinue
        }
        """;
}
