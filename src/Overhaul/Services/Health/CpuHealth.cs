using System.Diagnostics;
using static Overhaul.Services.Health.ComponentBuilder;

namespace Overhaul.Services.Health;

/// <summary>
/// Procesador: 30 segundos al 100 % en todos los núcleos. Da una puntuación propia (para comparar con
/// chequeos anteriores) y comprueba si mantiene su frecuencia base o la baja por temperatura o energía.
/// </summary>
internal static class CpuHealth
{
    private const int LoadSeconds = 30;
    private const int IterationsPerChunk = 100_000;

    private sealed class StopFlag
    {
        public volatile bool Stop;
    }

    private static ulong _sink; // Para que el compilador no elimine el cálculo.

    public static ComponentHealth Check(HealthProbe probe)
    {
        var b = new ComponentBuilder("cpu", "Procesador");
        var threads = Environment.ProcessorCount;
        var chunks = new long[threads * 16]; // Separados para que los hilos no compitan por la misma línea de caché.
        var stop = new StopFlag();
        var workers = Enumerable.Range(0, threads).Select(index => new Thread(() => Work(index, chunks, stop))
        {
            IsBackground = true,
            Priority = ThreadPriority.BelowNormal, // La ventana sigue respondiendo.
        }).ToList();

        var samples = new List<(double Second, double Percent, double BaseMhz)>();
        var clock = Stopwatch.StartNew();
        workers.ForEach(w => w.Start());
        try
        {
            while (clock.Elapsed.TotalSeconds < LoadSeconds)
            {
                probe.Token.WaitHandle.WaitOne(1000);
                probe.Token.ThrowIfCancellationRequested();
                var counter = Wmi.First("SELECT PercentProcessorPerformance, ProcessorFrequency " +
                                        "FROM Win32_PerfFormattedData_Counters_ProcessorInformation WHERE Name='_Total'");
                var percent = counter.Number("PercentProcessorPerformance");
                var baseMhz = counter.Number("ProcessorFrequency");
                if (percent > 0 && baseMhz > 0) samples.Add((clock.Elapsed.TotalSeconds, percent, baseMhz));

                var remaining = Math.Max(0, LoadSeconds - (int)clock.Elapsed.TotalSeconds);
                probe.Report(clock.Elapsed.TotalSeconds / LoadSeconds, $"Procesador al 100 %: quedan {remaining} s…");
            }
        }
        finally
        {
            stop.Stop = true;
            workers.ForEach(w => w.Join());
        }
        clock.Stop();

        var score = chunks.Sum() * (double)IterationsPerChunk / clock.Elapsed.TotalSeconds / 1e6;
        b.Metric(new HealthMetric("cpu:puntuacion", "Puntuación (todos los núcleos)", $"{Number(score, "N0")} puntos",
            Math.Round(score), "puntos", Trend.HigherIsBetter, AlertDropPercent: 10, SamePercent: HealthMetric.Measured));
        b.Detail($"{threads} hilos al 100 % durante {LoadSeconds} segundos.");

        // Frecuencia sostenida: la media del último tercio de la prueba, cuando ya se ha calentado.
        var sustained = samples.Where(s => s.Second >= LoadSeconds * 2.0 / 3).ToList();
        if (sustained.Count == 0)
        {
            b.Detail("Windows no ha dado la frecuencia del procesador durante la prueba.");
            return b.Build($"Puntuación: {Number(score, "N0")} puntos.");
        }

        var baseClock = sustained.Average(s => s.BaseMhz);
        var percentOfBase = sustained.Average(s => s.Percent);
        var mhz = baseClock * percentOfBase / 100;
        var peak = samples.Max(s => s.BaseMhz * s.Percent / 100);
        b.Metric(new HealthMetric("cpu:frecuencia", "Frecuencia sostenida en carga", $"{Number(mhz, "N0")} MHz",
            Math.Round(mhz), "MHz", Trend.HigherIsBetter, SamePercent: HealthMetric.Measured));
        b.Detail($"Frecuencia base {Number(baseClock, "N0")} MHz · máxima en la prueba {Number(peak, "N0")} MHz.");

        if (percentOfBase < 80)
        {
            b.Problem(HealthStatus.Bad,
                $"En carga baja a {Number(mhz, "N0")} MHz, muy por debajo de su frecuencia base ({Number(baseClock, "N0")} MHz): " +
                "revisa la temperatura (polvo, ventiladores, pasta térmica) o el plan de energía.");
        }
        else if (percentOfBase < 95)
        {
            b.Problem(HealthStatus.Warning,
                $"En carga baja a {Number(mhz, "N0")} MHz, por debajo de su frecuencia base ({Number(baseClock, "N0")} MHz): " +
                "puede estar calentándose demasiado.");
        }

        return b.Build($"Mantiene {Number(mhz, "N0")} MHz en carga (base {Number(baseClock, "N0")} MHz) · {Number(score, "N0")} puntos.");
    }

    private static void Work(int index, long[] chunks, StopFlag stop)
    {
        var x = (ulong)index * 0x9E3779B97F4A7C15UL + 1;
        long done = 0;
        while (!stop.Stop)
        {
            for (var i = 0; i < IterationsPerChunk; i++)
            {
                x ^= x << 13;
                x ^= x >> 7;
                x ^= x << 17;
                x *= 0x2545F4914F6CDD1DUL;
            }
            done++;
        }
        chunks[index * 16] = done;
        _sink ^= x;
    }
}
