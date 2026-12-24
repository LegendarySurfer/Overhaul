using Overhaul.Services.Checks;
using Overhaul.Services.Maintenance;
using static Overhaul.Services.Health.ComponentBuilder;

namespace Overhaul.Services.Health;

/// <summary>
/// Discos internos: salud según Windows, SMART, desgaste, datos escritos, temperatura, velocidad de lectura y errores del
/// sistema de archivos (estos solo se enseñan: se revisan y se reparan en Mantenimiento › Reparar discos).
/// </summary>
internal static class DiskHealth
{
    private const string StorageScope = @"root\Microsoft\Windows\Storage";

    private enum DiskKind { Nvme, SataSsd, Hdd, Unknown }

    public static ComponentHealth Check(HealthProbe probe)
    {
        var builder = new ComponentBuilder("discos", "Discos");

        // Los mismos discos que en Inicio y en la ficha: ni USB, ni tarjetas SD/MMC, ni discos virtuales.
        var disks = MachineInfo.InternalDisks("FriendlyName, SerialNumber, MediaType, Size, HealthStatus");
        if (disks.Count == 0) return builder.Unknown("No se han podido leer los discos.");

        var counters = Wmi.Query("SELECT * FROM MSFT_StorageReliabilityCounter", StorageScope)
            .GroupBy(c => c.Text("DeviceId"))
            .ToDictionary(g => g.Key, g => g.First());
        if (counters.Count == 0) builder.Detail("Windows no ha dado los contadores SMART de los discos.");
        var ata = AtaSmart.ReadAll();

        var withoutSmart = new List<string>();
        for (var i = 0; i < disks.Count; i++)
        {
            probe.Token.ThrowIfCancellationRequested();
            var disk = disks[i];
            var share = 1.0 / disks.Count;
            probe.Report(i * share, $"Comprobando {disk.Text("FriendlyName")}…");
            if (!CheckDisk(builder, disk, counters.GetValueOrDefault(disk.Text("DeviceId")), ata, probe, i * share, share))
            {
                withoutSmart.Add(disk.Text("FriendlyName"));
            }
        }
        CheckFileSystems(builder);

        return builder.Build(GoodSummary(disks.Count, withoutSmart));
    }

    /// <summary>
    /// El resumen cuando no hay problemas. Si algún disco no da datos SMART (desgaste, sectores, temperatura…), solo se
    /// sabe lo que marca Windows, y el resumen lo dice para no dar más seguridad de la que hay.
    /// </summary>
    private static string GoodSummary(int count, IReadOnlyList<string> withoutSmart)
    {
        if (withoutSmart.Count == 0) return count == 1 ? "El disco está en buen estado." : $"Los {count} discos están en buen estado.";
        if (withoutSmart.Count == count)
        {
            return count == 1
                ? "Windows no marca ningún problema en el disco, pero no da datos SMART para comprobarlo a fondo."
                : $"Windows no marca ningún problema en los {count} discos, pero no dan datos SMART para comprobarlos a fondo.";
        }
        var names = string.Join(" y ", withoutSmart);
        return $"Los {count} discos están en buen estado ({names}, solo según Windows: no {(withoutSmart.Count == 1 ? "da" : "dan")} datos SMART).";
    }

    /// <summary>Comprueba un disco. Devuelve si ha dado datos SMART (contadores de Windows, registro NVMe o atributos ATA).</summary>
    private static bool CheckDisk(ComponentBuilder b, WmiRow disk, WmiRow? counters, Dictionary<int, AtaSmartData> ata,
        HealthProbe probe, double progressStart, double progressShare)
    {
        var number = (int)disk.Number("DeviceId");
        var name = disk.Text("FriendlyName");
        var serial = disk.Text("SerialNumber");
        var key = "disco:" + (serial.Length > 0 ? serial : name); // El número de serie no cambia al formatear.
        var size = disk.Number("Size");
        var kind = disk.Number("BusType") == 17 ? DiskKind.Nvme
            : disk.Number("MediaType") == 4 ? DiskKind.SataSsd
            : disk.Number("MediaType") == 3 ? DiskKind.Hdd
            : DiskKind.Unknown;
        b.Detail($"{name}: {KindText(kind)} de {MachineInfo.FormatDecimalSize(size)}.");

        switch (disk.Number("HealthStatus"))
        {
            case 1:
                b.Problem(HealthStatus.Warning, $"Windows marca {name} con advertencias de salud.");
                break;
            case 2:
                b.Problem(HealthStatus.Bad, $"Windows marca {name} como averiado: haz copia de seguridad cuanto antes.");
                break;
        }

        // Contadores de Windows (sirven para cualquier tipo de disco que los informe).
        double? wear = Positive(counters?.NumberOrNull("Wear"), allowZero: true);
        double? temperature = Positive(counters?.NumberOrNull("Temperature"));
        double? hours = Positive(counters?.NumberOrNull("PowerOnHours"), allowZero: true);
        var readErrors = counters?.NumberOrNull("ReadErrorsUncorrected");
        var hasSmart = wear is not null || temperature is not null || hours is not null || readErrors is not null;
        if ((readErrors ?? 0) > 0)
        {
            b.Problem(HealthStatus.Bad, $"{name} tiene errores de lectura que no ha podido corregir.");
        }

        // NVMe: su registro de salud estándar.
        if (kind == DiskKind.Nvme && NativeDisk.ReadNvmeHealth(number) is { } nvme)
        {
            hasSmart = true;
            wear = nvme.PercentageUsed;
            if (nvme.TemperatureCelsius > 0) temperature = nvme.TemperatureCelsius;
            hours = nvme.PowerOnHours;

            if (nvme.CriticalWarning != 0)
            {
                b.Problem(HealthStatus.Bad, $"{name} avisa de un problema grave (código {nvme.CriticalWarning:X2}): haz copia de seguridad cuanto antes.");
            }
            if (nvme.AvailableSpareThreshold > 0 && nvme.AvailableSpare < nvme.AvailableSpareThreshold)
            {
                b.Problem(HealthStatus.Bad, $"{name} se ha quedado sin bloques de reserva ({nvme.AvailableSpare} %).");
            }
            if (nvme.MediaErrors > 0)
            {
                b.Problem(HealthStatus.Warning,
                    $"{name} ha registrado {nvme.MediaErrors} {(nvme.MediaErrors == 1 ? "error" : "errores")} de integridad de datos.");
            }
            b.Metric(new HealthMetric($"{key}:escritos", $"{name} · Datos escritos", $"{Number(nvme.TerabytesWritten, "0.00")} TB",
                Math.Round(nvme.TerabytesWritten, 3), "TB"));
            if (nvme.UnsafeShutdowns > 0)
            {
                b.Detail($"{name}: {Number(nvme.UnsafeShutdowns, "N0")} {(nvme.UnsafeShutdowns == 1 ? "apagado" : "apagados")} sin cerrar bien en toda su vida.");
            }
        }

        // SATA y discos duros: atributos SMART clásicos.
        if (ata.TryGetValue(number, out var smart))
        {
            hasSmart = true;
            if (smart.PredictFailure)
            {
                b.Problem(HealthStatus.Bad, $"El SMART de {name} predice una avería: haz copia de seguridad cuanto antes.");
            }
            if (smart.Uncorrectable > 0)
            {
                b.Problem(HealthStatus.Bad,
                    $"{name} tiene {smart.Uncorrectable} {(smart.Uncorrectable == 1 ? "sector ilegible" : "sectores ilegibles")}.");
            }
            if (smart.Pending > 0)
            {
                b.Problem(HealthStatus.Warning,
                    $"{name} tiene {smart.Pending} {(smart.Pending == 1 ? "sector pendiente" : "sectores pendientes")} de reasignar.");
            }
            if (smart.Reallocated > 0)
            {
                b.Problem(smart.Reallocated > 100 ? HealthStatus.Bad : HealthStatus.Warning,
                    $"{name} ha sustituido {smart.Reallocated} {(smart.Reallocated == 1 ? "sector dañado" : "sectores dañados")}.");
            }
            temperature ??= smart.Temperature;
            hours ??= smart.PowerOnHours;
            b.Metric(new HealthMetric($"{key}:reasignados", $"{name} · Sectores reasignados", $"{smart.Reallocated ?? 0}",
                smart.Reallocated ?? 0, "", Trend.LowerIsBetter));
        }

        if (wear is { } w)
        {
            b.Metric(new HealthMetric($"{key}:desgaste", $"{name} · Desgaste", $"{w:0} %", w, "%", Trend.LowerIsBetter));
            if (w >= 90) b.Problem(HealthStatus.Bad, $"{name} ha consumido el {w:0} % de su vida útil: conviene cambiarlo.");
            else if (w >= 70) b.Problem(HealthStatus.Warning, $"{name} ha consumido el {w:0} % de su vida útil.");
        }

        if (temperature is { } t and > 0)
        {
            b.Metric(new HealthMetric($"{key}:temperatura", $"{name} · Temperatura en reposo", $"{t:0} °C", t, "°C", Trend.LowerIsBetter,
                SamePercent: HealthMetric.Measured));
            var (warning, bad) = kind == DiskKind.Hdd ? (50, 60) : (60, 70);
            if (t >= bad) b.Problem(HealthStatus.Bad, $"{name} está a {t:0} °C sin carga: revisa la ventilación.");
            else if (t >= warning) b.Problem(HealthStatus.Warning, $"{name} está algo caliente: {t:0} °C sin carga.");
        }

        if (hours is { } h)
        {
            b.Metric(new HealthMetric($"{key}:horas", $"{name} · Horas encendido", $"{Number(h, "N0")} h", h, "h"));
        }

        // Velocidad de lectura (solo lectura, sin caché).
        probe.Report(progressStart + progressShare * 0.3, $"Midiendo la lectura de {name}…");
        if (NativeDisk.MeasureSequentialRead(number, size, probe.Token) is { } speed)
        {
            b.Metric(new HealthMetric($"{key}:lectura", $"{name} · Lectura secuencial", $"{Number(speed, "N0")} MB/s",
                Math.Round(speed), "MB/s", Trend.HigherIsBetter, AlertDropPercent: 25, SamePercent: HealthMetric.Measured));
            var (warning, bad) = kind switch
            {
                DiskKind.Nvme => (1000, 500),
                DiskKind.SataSsd => (400, 250),
                DiskKind.Hdd => (90, 50),
                _ => (0, 0),
            };
            if (speed < bad) b.Problem(HealthStatus.Bad, $"{name} lee a solo {Number(speed, "N0")} MB/s, muy por debajo de lo normal para un {KindText(kind)}.");
            else if (speed < warning) b.Problem(HealthStatus.Warning, $"{name} lee a {Number(speed, "N0")} MB/s, algo lento para un {KindText(kind)}.");
        }
        else
        {
            b.Detail($"{name}: no se ha podido medir la velocidad de lectura.");
        }
        return hasSmart;
    }

    /// <summary>
    /// Errores del sistema de archivos de cada volumen: lo que ya sabe Windows (sin revisar nada, es instantáneo) y lo que
    /// dijo la última revisión de Mantenimiento › Reparar discos, la que también enseña Inicio.
    /// </summary>
    private static void CheckFileSystems(ComponentBuilder b)
    {
        List<CheckableVolume>? volumes;
        try
        {
            volumes = DiskCheck.Volumes();
        }
        catch (Exception ex)
        {
            Log.Debug($"No se ha podido mirar si los discos tienen errores en el sistema de archivos: {ex.Message}");
            return;
        }
        if (volumes is null || volumes.Count == 0) return;

        var flagged = false;
        foreach (var volume in volumes)
        {
            if (volume.Condition == VolumeCondition.RepairNeeded)
            {
                b.Problem(HealthStatus.Bad,
                    $"Windows ha visto errores en el sistema de archivos de {volume.Letter}: (se reparan en Mantenimiento › Reparar discos).");
                flagged = true;
            }
            else if (volume.Condition == VolumeCondition.ScanNeeded)
            {
                b.Problem(HealthStatus.Warning, $"Windows recomienda revisar {volume.Letter}: en busca de errores (en Mantenimiento › Reparar discos).");
                flagged = true;
            }
        }

        CheckResult? last = null;
        try
        {
            CheckResults.LoadAsync().GetAwaiter().GetResult().TryGetValue(CheckResults.DiskCheck, out last);
        }
        catch (Exception ex)
        {
            Log.Debug($"No se ha podido leer la última revisión de los discos: {ex.Message}");
        }
        if (last is null)
        {
            b.Detail("Errores del sistema de archivos: los discos aún no se han revisado (se hace en Mantenimiento › Reparar discos).");
        }
        else if (last.Status == CheckStatus.Bad && !flagged)
        {
            b.Problem(HealthStatus.Bad, $"{last.Summary.TrimEnd('.')} (Mantenimiento › Reparar discos).");
        }
        else
        {
            b.Detail($"Errores del sistema de archivos, última revisión ({last.Date.ToString("d 'de' MMMM", MachineInfo.Spanish)}): {last.Summary}");
        }
    }

    private static double? Positive(ulong? value, bool allowZero = false) =>
        value is { } v && (allowZero || v > 0) ? v : null;

    private static string KindText(DiskKind kind) => kind switch
    {
        DiskKind.Nvme => "SSD NVMe",
        DiskKind.SataSsd => "SSD SATA",
        DiskKind.Hdd => "disco duro",
        _ => "disco",
    };
}

/// <summary>Atributos SMART de un disco SATA o disco duro, leídos con el driver estándar de Windows.</summary>
internal sealed record AtaSmartData(bool PredictFailure, long? Reallocated, long? Pending, long? Uncorrectable,
    double? PowerOnHours, double? Temperature);

internal static class AtaSmart
{
    /// <summary>SMART de los discos ATA/SATA, por número de disco. Vacío si no hay o no hay permisos.</summary>
    public static Dictionary<int, AtaSmartData> ReadAll()
    {
        try
        {
            return Read();
        }
        catch (Exception ex)
        {
            Log.Debug($"No se ha podido leer el SMART de los discos SATA: {ex.Message}");
            return new Dictionary<int, AtaSmartData>();
        }
    }

    private static Dictionary<int, AtaSmartData> Read()
    {
        var result = new Dictionary<int, AtaSmartData>();
        var smart = Wmi.Query("SELECT InstanceName, VendorSpecific FROM MSStorageDriver_ATAPISmartData", @"root\wmi");
        if (smart.Count == 0) return result;
        var predict = Wmi.Query("SELECT InstanceName, PredictFailure FROM MSStorageDriver_FailurePredictStatus", @"root\wmi");

        // Las instancias de root\wmi se llaman como el PNPDeviceID del disco, más un sufijo.
        foreach (var drive in Wmi.Query("SELECT Index, PNPDeviceID FROM Win32_DiskDrive"))
        {
            var device = drive.Text("PNPDeviceID");
            if (device.Length == 0) continue;
            bool Matches(WmiRow row) => row.Text("InstanceName").StartsWith(device, StringComparison.OrdinalIgnoreCase);

            if (smart.FirstOrDefault(Matches)?.Value("VendorSpecific") is not byte[] data) continue;
            var attributes = Parse(data);
            long? Raw(byte id) => attributes.TryGetValue(id, out var value) ? value : null;

            result[(int)drive.Number("Index")] = new AtaSmartData(
                PredictFailure: predict.FirstOrDefault(Matches)?.Value("PredictFailure") is true,
                Reallocated: Raw(5),
                Pending: Raw(197),
                Uncorrectable: Raw(198),
                PowerOnHours: Raw(9) is { } hours ? hours & 0xFFFFFFFF : null,
                Temperature: Raw(194) is { } temperature ? temperature & 0xFF : null);
        }
        return result;
    }

    /// <summary>Tabla SMART: 30 atributos de 12 bytes a partir del byte 2 (id, flags, valor, peor, 6 bytes de valor bruto, reservado).</summary>
    private static Dictionary<byte, long> Parse(byte[] data)
    {
        var attributes = new Dictionary<byte, long>();
        for (var offset = 2; offset + 12 <= data.Length && offset < 2 + 30 * 12; offset += 12)
        {
            var id = data[offset];
            if (id == 0) continue;
            long raw = 0;
            for (var i = 5; i >= 0; i--) raw = (raw << 8) | data[offset + 5 + i];
            attributes[id] = raw;
        }
        return attributes;
    }
}
