using System.Diagnostics;
using System.Globalization;
using System.IO;

namespace Overhaul.Services.Health;

/// <summary>Gráfica: driver correcto, errores del dispositivo, cuelgues del driver y temperatura en reposo (NVIDIA).</summary>
internal static class GpuHealth
{
    public static ComponentHealth Check(HealthProbe probe)
    {
        var b = new ComponentBuilder("grafica", "Gráfica");
        var adapters = Wmi.Query("SELECT Name, PNPDeviceID, ConfigManagerErrorCode, DriverVersion, DriverDate FROM Win32_VideoController")
            .Where(a => a.Text("Name").Length > 0 && !a.Text("Name").Contains("Remote Display", StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (adapters.Count == 0) return b.Unknown("No se ha encontrado ninguna gráfica.");

        var names = adapters.Select(a => MachineInfo.CleanDeviceName(a.Text("Name"))).ToList();
        for (var i = 0; i < adapters.Count; i++)
        {
            var adapter = adapters[i];
            var name = names[i];
            var isBasicDriver = adapter.Text("PNPDeviceID").Contains("BasicDisplay", StringComparison.OrdinalIgnoreCase);
            if (isBasicDriver)
            {
                b.Problem(HealthStatus.Bad, $"{name}: la gráfica no tiene su driver. Búscalo en Actualizar › Drivers o en la web del fabricante (NVIDIA, AMD o Intel).");
                continue;
            }
            if (adapter.Number("ConfigManagerErrorCode") is var code and not 0)
            {
                b.Problem(HealthStatus.Bad, $"{name}: Windows indica un error del dispositivo (código {code}).");
            }

            var date = Wmi.Date(adapter.Text("DriverDate"));
            b.Detail($"{name}: driver {adapter.Text("DriverVersion")}{(date is { } d ? $" del {d:dd/MM/yyyy}" : "")}.");
            if (date is { } driverDate && driverDate < DateTime.Now.AddYears(-2))
            {
                b.Detail($"El driver de {name} tiene más de dos años: conviene actualizarlo.");
            }
        }

        // "El controlador de pantalla dejó de responder y se ha recuperado" (Display, evento 4101).
        var since = HealthPeriod.Since;
        var hangs = EventLogs.Count("Display", since, ids: [4101]);
        b.Metric(new HealthMetric("grafica:cuelgues", "Cuelgues del driver", $"{hangs}", hangs, "", Trend.LowerIsBetter));
        if (hangs >= 5) b.Problem(HealthStatus.Bad, $"El driver de la gráfica se ha colgado {hangs} veces desde el {since:dd/MM}.");
        else if (hangs > 0) b.Problem(HealthStatus.Warning, $"El driver de la gráfica se ha colgado {hangs} {(hangs == 1 ? "vez" : "veces")} desde el {since:dd/MM}.");

        foreach (var (name, celsius) in NvidiaTemperatures(probe.Token))
        {
            b.Metric(new HealthMetric($"grafica:{name}:temperatura", $"{name} · Temperatura en reposo", $"{celsius} °C",
                celsius, "°C", Trend.LowerIsBetter, SamePercent: HealthMetric.Measured));
            if (celsius >= 80) b.Problem(HealthStatus.Bad, $"{name} está a {celsius} °C sin carga: revisa la ventilación.");
            else if (celsius >= 65) b.Problem(HealthStatus.Warning, $"{name} está algo caliente: {celsius} °C sin carga.");
        }

        return b.Build($"{string.Join(" y ", names)}: driver correcto y sin cuelgues.");
    }

    /// <summary>
    /// Temperaturas de las gráficas NVIDIA con nvidia-smi, que instala su driver. Vacío si no hay o si no contesta en
    /// 5 segundos: cuando el driver va mal, nvidia-smi puede quedarse colgado y no debe bloquear el chequeo.
    /// </summary>
    private static List<(string Name, int Celsius)> NvidiaTemperatures(CancellationToken token)
    {
        var result = new List<(string, int)>();
        var tool = Path.Combine(Environment.SystemDirectory, "nvidia-smi.exe");
        if (!File.Exists(tool)) return result;
        try
        {
            using var process = Process.Start(new ProcessStartInfo(tool, "--query-gpu=name,temperature.gpu --format=csv,noheader,nounits")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                CreateNoWindow = true,
            });
            if (process is null) return result;
            var reading = process.StandardOutput.ReadToEndAsync(token);
            using (var limit = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                limit.CancelAfter(TimeSpan.FromSeconds(5));
                try
                {
                    process.WaitForExitAsync(limit.Token).GetAwaiter().GetResult();
                }
                catch (OperationCanceledException)
                {
                    process.Kill(entireProcessTree: true);
                    token.ThrowIfCancellationRequested();
                    Log.Warning("nvidia-smi no ha contestado en 5 segundos: no se mide la temperatura de la gráfica.");
                    return result;
                }
            }
            var output = reading.GetAwaiter().GetResult();
            foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var parts = line.Split(',', StringSplitOptions.TrimEntries);
                if (parts.Length == 2 && int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var celsius))
                {
                    result.Add((parts[0], celsius));
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Debug($"No se ha podido consultar nvidia-smi: {ex.Message}");
        }
        return result;
    }
}
