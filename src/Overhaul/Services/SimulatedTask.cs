namespace Overhaul.Services;

/// <summary>
/// Tarea larga simulada (Ajustes › Diagnóstico) para comprobar que la ventana no se congela,
/// que el progreso y el registro se actualizan y que la cancelación funciona.
/// </summary>
public static class SimulatedTask
{
    public static Task RunAsync(TaskContext context, int seconds, bool fail)
    {
        Log.Info($"Tarea simulada de unos {seconds} segundos.");
        context.Report("Preparando…");
        Pause(context, 1500);

        var steps = seconds * 4;
        for (var step = 1; step <= steps; step++)
        {
            Pause(context, 250);

            if (fail && step == steps / 2)
            {
                throw new InvalidOperationException("Error simulado a mitad de la tarea.");
            }

            context.Report($"Procesando elemento {step} de {steps}", step * 100.0 / steps);

            if (step == steps * 3 / 4) Log.Warning($"El elemento {step} ha tardado más de lo normal (aviso simulado).");
            else if (step % 20 == 0) Log.Info($"Procesados {step} de {steps} elementos.");
        }

        Log.Success("Tarea simulada terminada.");
        return Task.CompletedTask;
    }

    /// <summary>Espera bloqueando el hilo, como haría una consulta WMI o un programa externo, pero atenta a la cancelación.</summary>
    private static void Pause(TaskContext context, int milliseconds)
    {
        context.Token.WaitHandle.WaitOne(milliseconds);
        context.Token.ThrowIfCancellationRequested();
    }
}
