using System.Diagnostics;
using System.IO;
using System.Text;

namespace Overhaul.Services;

/// <summary>
/// El programa ha pasado su tiempo límite y se ha dejado seguir (ProcessRunner con killOnTimeout: false), porque cortarlo a
/// medias sería peor. Process es el programa, que sigue en marcha: quien lo recibe se encarga de liberarlo.
/// </summary>
internal sealed class ProcessStillRunningException(Process process, TimeSpan timeout)
    : TimeoutException($"{Path.GetFileName(process.StartInfo.FileName)} lleva más de {timeout.TotalMinutes:0} minutos y sigue en marcha")
{
    public Process Process { get; } = process;
}

/// <summary>Ejecutar un programa sin ventana, con tiempo límite y cancelable (winget, las herramientas de los fabricantes…).</summary>
internal static class ProcessRunner
{
    /// <summary>
    /// Ejecuta el programa sin ventana y espera a que termine; con captureOutput devuelve también lo que escribe (UTF-8).
    /// Cancelar lo cierra junto con lo que haya abierto y lanza OperationCanceledException. Si pasa el tiempo límite, con
    /// killOnTimeout lo cierra y lanza TimeoutException; si no, lo deja seguir y lanza ProcessStillRunningException.
    /// Si el programa no se puede abrir, lanza la Win32Exception de Process.Start (por ejemplo, la 740 si pide
    /// administrador).
    /// </summary>
    public static async Task<(int ExitCode, string Output)> RunAsync(ProcessStartInfo startInfo, CancellationToken token, TimeSpan timeout,
        bool captureOutput = false, bool killOnTimeout = true)
    {
        startInfo.UseShellExecute = false;
        startInfo.CreateNoWindow = true;
        if (captureOutput)
        {
            startInfo.RedirectStandardOutput = true;
            startInfo.RedirectStandardError = true;
            startInfo.StandardOutputEncoding = Encoding.UTF8;
            startInfo.StandardErrorEncoding = Encoding.UTF8;
        }
        var name = Path.GetFileName(startInfo.FileName);
        var process = Process.Start(startInfo) ?? throw new InvalidOperationException($"no se ha podido abrir {name}");
        var stillRunning = false;
        try
        {
            var output = captureOutput ? process.StandardOutput.ReadToEndAsync(CancellationToken.None) : Task.FromResult("");
            var error = captureOutput ? process.StandardError.ReadToEndAsync(CancellationToken.None) : Task.FromResult("");

            using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
            limit.CancelAfter(timeout);
            try
            {
                await process.WaitForExitAsync(limit.Token);
            }
            catch (OperationCanceledException)
            {
                if (!token.IsCancellationRequested && !killOnTimeout)
                {
                    stillRunning = true;
                    throw new ProcessStillRunningException(process, timeout);
                }
                try { process.Kill(entireProcessTree: true); } catch (Exception) { /* Ya había terminado. */ }
                token.ThrowIfCancellationRequested();
                throw new TimeoutException($"{name} no ha terminado en {timeout.TotalMinutes:0} minutos y se ha detenido");
            }
            return (process.ExitCode, await output + await error);
        }
        finally
        {
            if (!stillRunning) process.Dispose();
        }
    }
}
