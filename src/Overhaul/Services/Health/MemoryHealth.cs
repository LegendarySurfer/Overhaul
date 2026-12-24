using System.Diagnostics;
using static Overhaul.Services.Health.ComponentBuilder;

namespace Overhaul.Services.Health;

/// <summary>RAM: módulos, velocidad real frente a la nominal, canales, errores registrados y velocidad de copia.</summary>
internal static class MemoryHealth
{
    public static ComponentHealth Check(HealthProbe probe)
    {
        var b = new ComponentBuilder("ram", "Memoria");
        var modules = Wmi.Query("SELECT Capacity, Speed, ConfiguredClockSpeed, SMBIOSMemoryType FROM Win32_PhysicalMemory");
        var totalGb = modules.Sum(m => (double)m.Number("Capacity")) / (1UL << 30);
        var type = modules.Select(m => MachineInfo.MemoryType(m.Number("SMBIOSMemoryType"))).FirstOrDefault(t => t.Length > 0) ?? "";
        var rated = modules.Count > 0 ? modules.Max(m => m.Number("Speed")) : 0;
        var configured = modules.Count > 0 ? modules.Max(m => m.Number("ConfiguredClockSpeed")) : 0;
        var speed = configured > 0 ? configured : rated;

        var description = $"{Number(totalGb, "0.#")} GB {type}".Trim() + (speed > 0 ? $" a {speed} MT/s" : "");
        if (modules.Count > 0)
        {
            b.Detail($"{description} en {modules.Count} {(modules.Count == 1 ? "módulo" : "módulos")}.");
            if (configured > 0 && rated > configured + 1)
            {
                b.Problem(HealthStatus.Warning,
                    $"Funciona a {configured} MT/s, pero los módulos admiten {rated} MT/s: si la placa lo permite, activa el perfil XMP o EXPO en la BIOS.");
            }
            if (modules.Count == 1)
            {
                b.Problem(HealthStatus.Warning, "Solo hay un módulo, así que la memoria trabaja en canal simple y rinde menos. Con dos módulos iguales iría en doble canal.");
            }
            else if (modules.Select(m => m.Number("Capacity")).Distinct().Count() > 1)
            {
                b.Detail("Los módulos son de distinto tamaño: parte de la memoria puede trabajar en canal simple.");
            }
        }

        // Errores de memoria que el hardware ha detectado y corregido (WHEA, evento 47).
        var since = HealthPeriod.Since;
        var corrected = EventLogs.Count("Microsoft-Windows-WHEA-Logger", since, ids: [47]);
        b.Metric(new HealthMetric("ram:errores", "Errores de memoria corregidos", $"{corrected}", corrected, "", Trend.LowerIsBetter));
        if (corrected > 0)
        {
            b.Problem(HealthStatus.Warning, $"Windows ha corregido {MachineInfo.Plural(corrected, "error", "errores")} de memoria desde el {since:dd/MM}: puede haber un módulo defectuoso.");
        }

        // Última prueba completa con el Diagnóstico de memoria de Windows.
        var lastTest = LastFullTest();
        if (lastTest is null)
        {
            b.Detail("No hay ninguna prueba completa de memoria registrada desde que se instaló Windows. Puedes programarla con «Programar prueba de memoria…».");
        }
        else if (lastTest.Value.FoundErrors)
        {
            b.Problem(HealthStatus.Bad, $"La prueba completa de memoria del {lastTest.Value.Date:dd/MM/yyyy} encontró errores: hay un módulo defectuoso.");
        }
        else
        {
            b.Detail($"Prueba completa de memoria del {lastTest.Value.Date:dd/MM/yyyy}: sin errores.");
        }

        probe.Report(0.2, "Midiendo la velocidad de la memoria…");
        if (MeasureCopySpeed(probe.Token) is { } gbPerSecond)
        {
            b.Metric(new HealthMetric("ram:copia", "Velocidad de copia", $"{Number(gbPerSecond, "0.0")} GB/s",
                Math.Round(gbPerSecond, 2), "GB/s", Trend.HigherIsBetter, AlertDropPercent: 20, SamePercent: HealthMetric.Measured));
        }

        return b.Build(modules.Count > 0 ? $"{description}, sin errores." : "Sin errores de memoria registrados.");
    }

    /// <summary>La última prueba completa del Diagnóstico de memoria de Windows, o null si no se ha hecho ninguna.</summary>
    public static (DateTime Date, bool FoundErrors)? LastFullTest() =>
        EventLogs.Latest("Microsoft-Windows-MemoryDiagnostics-Results") is { } test ? (test.Time, test.Level is 1 or 2) : null;

    /// <summary>
    /// Copia bloques grandes desde varios hilos durante unos 2 segundos. Devuelve GB/s copiados, o null si no se ha
    /// podido medir (por ejemplo, si falta memoria para los bloques de prueba).
    /// </summary>
    private static double? MeasureCopySpeed(CancellationToken token)
    {
        const int blockSize = 64 << 20;
        var freeBytes = Wmi.First("SELECT FreePhysicalMemory FROM Win32_OperatingSystem").Number("FreePhysicalMemory") * 1024;
        var threads = (int)Math.Clamp(Math.Min(Environment.ProcessorCount / 2, (long)(freeBytes / 4 / (2L * blockSize))), 0, 8);
        if (threads < 1) return null;

        var copied = new long[threads];
        var failed = 0;
        using var ready = new Barrier(threads + 1);
        var workers = Enumerable.Range(0, threads).Select(index => new Thread(() =>
        {
            byte[] source, target;
            try
            {
                source = new byte[blockSize];
                target = new byte[blockSize];
                Random.Shared.NextBytes(source.AsSpan(0, 4096));
                source.AsSpan().CopyTo(target); // Que la memoria esté realmente reservada antes de medir.
            }
            catch (OutOfMemoryException)
            {
                // Sin memoria para los bloques: este hilo se retira y la medida no vale. Una excepción sin capturar
                // en un hilo cerraría Overhaul, y sin retirarse de la barrera los demás esperarían para siempre.
                Interlocked.Exchange(ref failed, 1);
                ready.RemoveParticipant();
                return;
            }
            ready.SignalAndWait();
            var clock = Stopwatch.StartNew();
            while (clock.ElapsedMilliseconds < 2000 && !token.IsCancellationRequested)
            {
                source.AsSpan().CopyTo(target);
                copied[index] += blockSize;
            }
        }) { IsBackground = true }).ToList();

        workers.ForEach(w => w.Start());
        ready.SignalAndWait();
        var total = Stopwatch.StartNew();
        workers.ForEach(w => w.Join());
        var elapsed = total.Elapsed;

        GC.Collect(); // Devolver enseguida los bloques de prueba.
        token.ThrowIfCancellationRequested();
        if (failed != 0)
        {
            Log.Warning("No se ha podido medir la velocidad de la memoria: no hay memoria libre suficiente para la prueba.");
            return null;
        }
        return copied.Sum() / 1e9 / elapsed.TotalSeconds;
    }
}
