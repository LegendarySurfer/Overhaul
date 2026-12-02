using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Management;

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

        foreach (var adapter in adapters)
        {
            var name = adapter.Text("Name");
            var isBasicDriver = adapter.Text("PNPDeviceID").Contains("BasicDisplay", StringComparison.OrdinalIgnoreCase);
            if (isBasicDriver)
            {
                b.Problem(HealthStatus.Bad, $"{name}: la gráfica no tiene su driver. Instala el del fabricante (NVIDIA, AMD o Intel).");
                continue;
            }
            if (adapter.Number("ConfigManagerErrorCode") is var code and not 0)
            {
                b.Problem(HealthStatus.Bad, $"{name}: Windows indica un error del dispositivo (código {code}).");
            }

            var date = ParseCimDate(adapter.Text("DriverDate"));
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

        foreach (var (name, celsius) in NvidiaTemperatures())
        {
            b.Metric(new HealthMetric($"grafica:{name}:temperatura", $"{name} · Temperatura en reposo", $"{celsius} °C",
                celsius, "°C", Trend.LowerIsBetter));
            if (celsius >= 80) b.Problem(HealthStatus.Bad, $"{name} está a {celsius} °C sin carga: revisa la ventilación.");
            else if (celsius >= 65) b.Problem(HealthStatus.Warning, $"{name} está algo caliente: {celsius} °C sin carga.");
        }

        var names = string.Join(" y ", adapters.Select(a => a.Text("Name")));
        return b.Build($"{names}: driver correcto y sin cuelgues.");
    }

    /// <summary>Temperaturas de las gráficas NVIDIA con nvidia-smi, que instala su driver. Vacío si no hay.</summary>
    private static List<(string Name, int Celsius)> NvidiaTemperatures()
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
            var output = process.StandardOutput.ReadToEnd();
            if (!process.WaitForExit(5000)) process.Kill();
            foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var parts = line.Split(',', StringSplitOptions.TrimEntries);
                if (parts.Length == 2 && int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var celsius))
                {
                    result.Add((parts[0], celsius));
                }
            }
        }
        catch (Exception ex)
        {
            Log.Debug($"No se ha podido consultar nvidia-smi: {ex.Message}");
        }
        return result;
    }

    private static DateTime? ParseCimDate(string value)
    {
        try
        {
            return value.Length > 0 ? ManagementDateTimeConverter.ToDateTime(value) : null;
        }
        catch (Exception)
        {
            return null;
        }
    }
}
