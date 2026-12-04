using static Overhaul.Services.Health.ComponentBuilder;

namespace Overhaul.Services.Health;

/// <summary>Estabilidad: pantallazos azules, apagados inesperados y errores de hardware registrados por Windows.</summary>
internal static class StabilityHealth
{
    public static ComponentHealth Check(HealthProbe probe)
    {
        var b = new ComponentBuilder("estabilidad", "Estabilidad");
        var since = HealthPeriod.Since;
        b.Detail(HealthPeriod.Description);

        var blueScreens = EventLogs.Count("Microsoft-Windows-WER-SystemErrorReporting", since, ids: [1001]);
        // El evento 41 también aparece tras un pantallazo azul: se descuentan.
        var unexpected = Math.Max(0, EventLogs.Count("Microsoft-Windows-Kernel-Power", since, ids: [41]) - blueScreens);
        var hardwareErrors = EventLogs.Count("Microsoft-Windows-WHEA-Logger", since, levels: [1, 2]);
        var correctedErrors = EventLogs.Count("Microsoft-Windows-WHEA-Logger", since, levels: [3]);

        b.Metric(new HealthMetric("estabilidad:pantallazos", "Pantallazos azules", $"{blueScreens}", blueScreens, "", Trend.LowerIsBetter));
        b.Metric(new HealthMetric("estabilidad:apagados", "Apagados inesperados", $"{unexpected}", unexpected, "", Trend.LowerIsBetter));
        b.Metric(new HealthMetric("estabilidad:whea", "Errores de hardware", $"{hardwareErrors + correctedErrors}",
            hardwareErrors + correctedErrors, "", Trend.LowerIsBetter));

        if (blueScreens > 0)
        {
            b.Problem(blueScreens >= 3 ? HealthStatus.Bad : HealthStatus.Warning,
                $"{Times(blueScreens, "pantallazo azul", "pantallazos azules")} desde el {since:dd/MM}.");
        }
        if (hardwareErrors > 0)
        {
            b.Problem(HealthStatus.Bad, $"Windows ha registrado {Times(hardwareErrors, "error grave", "errores graves")} de hardware desde el {since:dd/MM}.");
        }
        if (correctedErrors > 0)
        {
            b.Problem(HealthStatus.Warning, $"El hardware ha corregido {Times(correctedErrors, "error", "errores")} desde el {since:dd/MM}: vigila si aumentan.");
        }
        if (unexpected >= 3)
        {
            b.Problem(HealthStatus.Warning, $"{Times(unexpected, "apagado inesperado", "apagados inesperados")} desde el {since:dd/MM}: cortes de luz, fuente de alimentación o cuelgues.");
        }
        else if (unexpected > 0)
        {
            b.Detail($"{Times(unexpected, "apagado inesperado", "apagados inesperados")} desde el {since:dd/MM}.");
        }

        return b.Build("Sin pantallazos azules ni errores de hardware.");
    }

    private static string Times(int count, string singular, string plural) => $"{count} {(count == 1 ? singular : plural)}";
}

/// <summary>Dispositivos: los que Windows marca con error o sin driver.</summary>
internal static class DeviceHealth
{
    public static ComponentHealth Check(HealthProbe probe)
    {
        var b = new ComponentBuilder("dispositivos", "Dispositivos");
        var rows = Wmi.Query("SELECT Name, ConfigManagerErrorCode FROM Win32_PnPEntity WHERE ConfigManagerErrorCode <> 0");

        // 22 = desactivado a mano; 45 = no conectado ahora mismo. No son averías.
        var problems = rows.Where(r => r.Number("ConfigManagerErrorCode") is not (22 or 45)).ToList();
        var disabled = rows.Count(r => r.Number("ConfigManagerErrorCode") == 22);
        var withoutDriver = problems.Count(r => r.Number("ConfigManagerErrorCode") == 28);

        b.Metric(new HealthMetric("dispositivos:problemas", "Dispositivos con problemas", $"{problems.Count}", problems.Count, "", Trend.LowerIsBetter));
        if (problems.Count > 0)
        {
            var text = withoutDriver == problems.Count
                ? $"{problems.Count} {(problems.Count == 1 ? "dispositivo sin driver" : "dispositivos sin driver")}."
                : $"{problems.Count} {(problems.Count == 1 ? "dispositivo con problemas" : "dispositivos con problemas")}" +
                  (withoutDriver > 0 ? $" ({withoutDriver} sin driver)." : ".");
            b.Problem(HealthStatus.Warning, text);
        }
        foreach (var row in problems)
        {
            var name = row.Text("Name") is { Length: > 0 } n ? n : "Dispositivo desconocido";
            b.Detail($"{name}: {Describe(row.Number("ConfigManagerErrorCode"))}.");
        }
        if (disabled > 0) b.Detail($"{disabled} {(disabled == 1 ? "dispositivo desactivado" : "dispositivos desactivados")} a mano.");

        return b.Build("Todos los dispositivos funcionan y tienen driver.");
    }

    /// <summary>Qué le pasa a un dispositivo según su código de error de Windows (el del Administrador de dispositivos).</summary>
    internal static string Describe(ulong code) => code switch
    {
        1 => "configuración incorrecta",
        3 => "driver dañado o sin memoria suficiente",
        10 => "no se puede iniciar",
        12 => "conflicto de recursos con otro dispositivo",
        14 => "necesita reiniciar el equipo",
        18 or 19 => "hay que reinstalar el driver",
        24 => "no está presente o está mal instalado",
        28 => "sin driver",
        31 => "el driver no funciona",
        37 or 39 => "el driver ha fallado o falta",
        43 => "Windows lo ha detenido porque ha informado de un fallo",
        52 => "el driver no tiene una firma válida",
        _ => $"error {code}",
    };
}

/// <summary>Red: velocidad de enlace de las tarjetas de cable y Wi-Fi conectadas.</summary>
internal static class NetworkHealth
{
    private const int Ethernet = 14;  // NdisPhysicalMedium 802.3
    private const int Wifi = 9;       // NdisPhysicalMedium 802.11

    public static ComponentHealth Check(HealthProbe probe)
    {
        var b = new ComponentBuilder("red", "Red");
        var adapters = Wmi.Query("SELECT InterfaceDescription, MediaConnectState, Speed, NdisPhysicalMedium FROM MSFT_NetAdapter " +
                                 "WHERE HardwareInterface = TRUE", @"root\StandardCimv2")
            .Where(a => a.Number("NdisPhysicalMedium") is Ethernet or Wifi)
            .ToList();
        if (adapters.Count == 0) return b.Unknown("No se ha encontrado ninguna tarjeta de red.");

        var summary = new List<string>();
        foreach (var adapter in adapters)
        {
            var name = adapter.Text("InterfaceDescription");
            var isWifi = adapter.Number("NdisPhysicalMedium") == Wifi;
            if (adapter.Number("MediaConnectState") != 1)
            {
                b.Detail($"{name}: sin conectar.");
                continue;
            }

            var mbps = adapter.Number("Speed") / 1e6;
            var speedText = mbps >= 1000 ? $"{Number(mbps / 1000, "0.#")} Gb/s" : $"{Number(mbps, "0")} Mb/s";
            b.Metric(new HealthMetric($"red:{name}", $"{name} ({(isWifi ? "Wi-Fi" : "cable")})", speedText,
                Math.Round(mbps), "Mb/s", Trend.HigherIsBetter));
            summary.Add($"{(isWifi ? "Wi-Fi" : "cable")} a {speedText}");

            if (!isWifi && mbps < 1000)
            {
                b.Problem(HealthStatus.Warning, $"El cable va a solo {speedText}: revisa el cable, el puerto o el router (lo normal es 1 Gb/s o más).");
            }
            else if (isWifi && mbps < 50)
            {
                b.Problem(HealthStatus.Warning, $"El Wi-Fi conecta a solo {speedText}: señal débil o router lejos.");
            }
        }

        if (summary.Count == 0)
        {
            b.Problem(HealthStatus.Warning, "Ninguna tarjeta de red está conectada.");
            return b.Build("");
        }
        return b.Build($"Conectado por {string.Join(" y ", summary)}.");
    }
}

/// <summary>Batería: capacidad actual frente a la de fábrica y ciclos de carga.</summary>
internal static class BatteryHealth
{
    public static ComponentHealth Check(HealthProbe probe)
    {
        var b = new ComponentBuilder("bateria", "Batería");
        if (Wmi.Query("SELECT DeviceID FROM Win32_Battery").Count == 0) return b.NotApplicable("Este equipo no tiene batería.");

        var design = Wmi.Query("SELECT DesignedCapacity FROM BatteryStaticData", @"root\wmi").Sum(r => (double)r.Number("DesignedCapacity"));
        var full = Wmi.Query("SELECT FullChargedCapacity FROM BatteryFullChargedCapacity", @"root\wmi").Sum(r => (double)r.Number("FullChargedCapacity"));
        var cycles = Wmi.Query("SELECT CycleCount FROM BatteryCycleCount", @"root\wmi").Sum(r => (double)r.Number("CycleCount"));
        if (design <= 0 || full <= 0) return b.Unknown("La batería no informa de su capacidad.");

        var health = Math.Min(100, full / design * 100);
        b.Metric(new HealthMetric("bateria:salud", "Capacidad respecto a la de fábrica", $"{health:0} %", Math.Round(health, 1), "%", Trend.HigherIsBetter));
        b.Metric(new HealthMetric("bateria:capacidad", "Capacidad actual", $"{Number(full / 1000, "0.0")} Wh de {Number(design / 1000, "0.0")} Wh",
            Math.Round(full / 1000, 2), "Wh", Trend.HigherIsBetter));
        if (cycles > 0) b.Metric(new HealthMetric("bateria:ciclos", "Ciclos de carga", $"{cycles:0}", cycles, "ciclos"));

        if (health < 60) b.Problem(HealthStatus.Bad, $"La batería conserva el {health:0} % de su capacidad original: conviene cambiarla.");
        else if (health < 80) b.Problem(HealthStatus.Warning, $"La batería conserva el {health:0} % de su capacidad original: ya se nota el desgaste.");

        return b.Build($"La batería conserva el {health:0} % de su capacidad original" + (cycles > 0 ? $" ({cycles:0} ciclos)." : "."));
    }
}
