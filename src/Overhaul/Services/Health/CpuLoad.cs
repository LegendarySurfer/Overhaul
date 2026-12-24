using System.Runtime.InteropServices;

namespace Overhaul.Services.Health;

/// <summary>
/// Cuánto trabaja el procesador, con GetSystemTimes (no depende del idioma de Windows, como los contadores de
/// rendimiento). Para que el chequeo no mida con el equipo ocupado: el resultado se guarda y se compara con el siguiente.
/// </summary>
internal static class CpuLoad
{
    private const double IdleBelow = 25;
    private static readonly TimeSpan Sample = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(60);

    /// <summary>
    /// Espera a que el procesador esté por debajo del 25 % (mirando cada 3 segundos), como mucho un minuto. Si no baja,
    /// sigue igualmente y lo apunta en el registro.
    /// </summary>
    public static void WaitUntilIdle(TaskContext context)
    {
        var started = DateTime.Now;
        while (true)
        {
            var load = Measure(context.Token);
            if (load is null || load < IdleBelow) return;
            if (DateTime.Now - started >= MaxWait)
            {
                Log.Warning($"El procesador sigue ocupado ({load:0} %) tras un minuto esperando: el chequeo se hace igualmente y puede salir algo peor.");
                return;
            }
            context.Report($"Esperando a que el procesador esté libre (ahora al {load:0} %)…");
        }
    }

    /// <summary>El uso del procesador durante 3 segundos, en %; null si Windows no lo dice.</summary>
    private static double? Measure(CancellationToken token)
    {
        if (!GetSystemTimes(out var idle1, out var kernel1, out var user1)) return null;
        token.WaitHandle.WaitOne(Sample);
        token.ThrowIfCancellationRequested();
        if (!GetSystemTimes(out var idle2, out var kernel2, out var user2)) return null;
        // El tiempo de kernel incluye el de reposo.
        var total = (kernel2 - kernel1) + (user2 - user1);
        return total <= 0 ? null : 100.0 * (total - (idle2 - idle1)) / total;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemTimes(out long idle, out long kernel, out long user);
}
