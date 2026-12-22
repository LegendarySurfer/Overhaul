using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Text;

namespace Overhaul.Services.Network;

/// <summary>Un servidor (o aparato) con el que ha hablado un aparato de la red durante la grabación.</summary>
public sealed record TrafficPeer(IPAddress Address, string Name, long Bytes)
{
    public string Text => (Name.Length > 0 ? $"{Name} ({Address})" : Address.ToString()) + $" · {TrafficCapture.Size(Bytes)}";
}

/// <summary>Con quién ha hablado un aparato de la red, de más a menos tráfico.</summary>
public sealed record TrafficDevice(IPAddress Address, long Bytes, IReadOnlyList<TrafficPeer> Peers);

/// <summary>
/// Graba el tráfico de red con pktmon, que viene con Windows 10 y 11 (necesita administrador), y lo pasa a .pcapng para
/// abrirlo con Wireshark. Al terminar, resume con qué servidores ha hablado cada aparato de la red (con el nombre que
/// pidió al DNS, si se vio en la grabación). Solo se ve lo que pasa por las tarjetas de red de este equipo: su propio
/// tráfico, lo que se envía a todos (difusión) y, si comparte internet (zona con cobertura inalámbrica móvil), el de los
/// aparatos conectados a él.
/// </summary>
internal static class TrafficCapture
{
    /// <summary>Lo más que ocupa la grabación: al llegar, pktmon sigue grabando encima de lo más antiguo.</summary>
    private const int MaxMegabytes = 256;

    private static string EtlPath => Path.Combine(Path.GetTempPath(), "overhaul-trafico.etl");

    public static bool IsRunning { get; private set; }

    /// <summary>
    /// Siempre con su ruta completa: con el nombre solo, Windows lo buscaría antes en la carpeta de Overhaul (el USB), y
    /// como administrador se ejecutaría cualquier pktmon.exe que alguien dejara ahí.
    /// </summary>
    private static string Pktmon => Path.Combine(Environment.SystemDirectory, "PktMon.exe");

    public static bool IsAvailable => File.Exists(Pktmon);

    /// <summary>Empieza a grabar (solo en las tarjetas de red, para no repetir cada paquete en cada capa de Windows).</summary>
    public static async Task StartAsync(CancellationToken token)
    {
        TryDelete(EtlPath);
        var (exit, output) = await PktmonAsync(token, "start", "--capture", "--comp", "nics", "--pkt-size", "0",
            "--file-name", EtlPath, "--file-size", MaxMegabytes.ToString());
        if (exit != 0)
        {
            throw new InvalidOperationException($"pktmon no ha podido empezar (código {exit}): {output.Trim()} Si ya estaba grabando " +
                                                "(lo ha empezado otro programa), páralo con «pktmon stop» y vuelve a probar.");
        }
        IsRunning = true;
        Log.Info("Empieza la grabación del tráfico de red (pktmon).");
    }

    /// <summary>Para la grabación y la guarda como .pcapng en destination.</summary>
    public static async Task StopAsync(string destination, CancellationToken token)
    {
        try
        {
            var (stopped, why) = await PktmonAsync(CancellationToken.None, "stop");
            if (stopped != 0) Log.Warning($"pktmon no ha confirmado que ha parado (código {stopped}): {why.Trim()}");
        }
        finally
        {
            IsRunning = false;
        }
        if (!File.Exists(EtlPath)) throw new FileNotFoundException("pktmon no ha dejado ningún archivo: no se ha grabado nada.");
        var (exit, output) = await PktmonAsync(token, "etl2pcap", EtlPath, "--out", destination);
        TryDelete(EtlPath);
        if (exit != 0 || !File.Exists(destination)) throw new InvalidOperationException($"No se ha podido convertir la grabación (código {exit}): {output.Trim()}");
        Log.Success($"Grabación del tráfico guardada en {destination} ({Size(new FileInfo(destination).Length)}).");
    }

    /// <summary>Al cerrar Overhaul: que pktmon no se quede grabando.</summary>
    public static void StopIfRunning()
    {
        if (!IsRunning) return;
        try
        {
            using var process = Process.Start(new ProcessStartInfo(Pktmon, "stop") { UseShellExecute = false, CreateNoWindow = true });
            process?.WaitForExit(10_000);
        }
        catch (Exception ex)
        {
            Log.Warning($"No se ha podido parar la grabación del tráfico: {ex.Message}");
        }
        IsRunning = false;
        TryDelete(EtlPath);
    }

    private static async Task<(int ExitCode, string Output)> PktmonAsync(CancellationToken token, params string[] arguments)
    {
        var start = new ProcessStartInfo(Pktmon);
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        return await ProcessRunner.RunAsync(start, token, TimeSpan.FromMinutes(5), captureOutput: true);
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception)
        {
            // Se borrará en la próxima grabación.
        }
    }

    public static string Size(long bytes) =>
        bytes >= 1 << 30 ? $"{bytes / (double)(1 << 30):0.0} GB"
        : bytes >= 1 << 20 ? $"{bytes / (double)(1 << 20):0.0} MB"
        : bytes >= 1 << 10 ? $"{bytes / 1024.0:0} KB"
        : $"{bytes} bytes";

    // ---- Resumen ----

    /// <summary>
    /// Lee el .pcapng y cuenta, para cada aparato de la red, con qué direcciones de fuera ha hablado y cuánto. Los nombres
    /// salen de las respuestas DNS que haya en la propia grabación (sin preguntar a nadie).
    /// </summary>
    public static IReadOnlyList<TrafficDevice> Summarize(string pcapng, LocalNetwork network, int peersPerDevice = 8)
    {
        var names = new Dictionary<IPAddress, string>();
        var traffic = new Dictionary<IPAddress, Dictionary<IPAddress, long>>(); // Bytes de cada aparato con cada dirección de fuera.
        var recent = new Dictionary<(uint, uint, ushort, ushort), long>(); // Para no contar dos veces el mismo paquete.

        foreach (var (time, packet) in ReadPackets(pcapng))
        {
            if (Ipv4(packet) is not { } ip) continue;
            var key = (ip.Source, ip.Destination, ip.Id, ip.Length);
            if (ip.Id != 0 && recent.TryGetValue(key, out var seen) && time - seen < 1_000_000) continue;
            recent[key] = time;
            if (recent.Count > 100_000) recent.Clear();

            if (ip.Protocol == 17 && ip.SourcePort == 53) ReadDnsAnswers(ip.Payload, names);

            var source = NetworkScanner.ToIp(ip.Source);
            var destination = NetworkScanner.ToIp(ip.Destination);
            var (local, remote) = network.Contains(source) && IsOutside(destination, network) ? (source, destination)
                : network.Contains(destination) && IsOutside(source, network) ? (destination, source)
                : (null, null);
            if (local is null || remote is null) continue;
            if (!traffic.TryGetValue(local, out var peers)) traffic[local] = peers = [];
            peers[remote] = peers.GetValueOrDefault(remote) + ip.Length;
        }

        return traffic
            .Select(device => new TrafficDevice(device.Key, device.Value.Values.Sum(), device.Value
                .OrderByDescending(p => p.Value)
                .Take(peersPerDevice)
                .Select(p => new TrafficPeer(p.Key, names.GetValueOrDefault(p.Key, ""), p.Value))
                .ToList()))
            .OrderByDescending(d => d.Bytes)
            .ToList();
    }

    /// <summary>Fuera de la red y no es una difusión ni multidifusión.</summary>
    private static bool IsOutside(IPAddress address, LocalNetwork network)
    {
        var bytes = address.GetAddressBytes();
        return !network.Contains(address) && bytes[0] is < 224 and not 0 and not 127 && !(bytes[0] == 169 && bytes[1] == 254);
    }

    private sealed record Ipv4Packet(uint Source, uint Destination, ushort Id, ushort Length, byte Protocol, int SourcePort, byte[] Payload);

    /// <summary>La cabecera IPv4 de una trama Ethernet (con o sin VLAN), o null si no es IPv4.</summary>
    private static Ipv4Packet? Ipv4(byte[] frame)
    {
        var offset = 12;
        if (frame.Length < 34) return null;
        var type = BinaryPrimitives.ReadUInt16BigEndian(frame.AsSpan(offset));
        if (type == 0x8100 && frame.Length >= 38)
        {
            offset += 4;
            type = BinaryPrimitives.ReadUInt16BigEndian(frame.AsSpan(offset));
        }
        if (type != 0x0800) return null;
        var start = offset + 2;
        if (frame.Length < start + 20 || frame[start] >> 4 != 4) return null;
        var headerLength = (frame[start] & 0x0F) * 4;
        var length = BinaryPrimitives.ReadUInt16BigEndian(frame.AsSpan(start + 2));
        var id = BinaryPrimitives.ReadUInt16BigEndian(frame.AsSpan(start + 4));
        var protocol = frame[start + 9];
        var source = BinaryPrimitives.ReadUInt32BigEndian(frame.AsSpan(start + 12));
        var destination = BinaryPrimitives.ReadUInt32BigEndian(frame.AsSpan(start + 16));
        var transport = start + headerLength;
        var sourcePort = 0;
        var payload = Array.Empty<byte>();
        if (protocol == 17 && frame.Length >= transport + 8)
        {
            sourcePort = BinaryPrimitives.ReadUInt16BigEndian(frame.AsSpan(transport));
            // Solo hacen falta las respuestas DNS (para poner nombre a las direcciones): el resto no se copia.
            if (sourcePort == 53) payload = frame[(transport + 8)..];
        }
        return new Ipv4Packet(source, destination, id, length, protocol, sourcePort, payload);
    }

    /// <summary>Los paquetes del .pcapng (bloques «Enhanced Packet»), con su hora en microsegundos.</summary>
    private static IEnumerable<(long Time, byte[] Data)> ReadPackets(string path)
    {
        using var stream = File.OpenRead(path);
        using var reader = new BinaryReader(stream);
        var linkTypes = new List<ushort>();
        while (stream.Position + 12 <= stream.Length)
        {
            var blockStart = stream.Position;
            var type = reader.ReadUInt32();
            var length = reader.ReadUInt32();
            if (length < 12 || blockStart + length > stream.Length) yield break;
            if (type == 0x0A0D0D0A)
            {
                linkTypes.Clear(); // Sección nueva: sus interfaces empiezan de cero.
            }
            else if (type == 1)
            {
                linkTypes.Add(reader.ReadUInt16());
            }
            else if (type == 6 && length >= 32)
            {
                var interfaceId = reader.ReadUInt32();
                var time = ((long)reader.ReadUInt32() << 32) | reader.ReadUInt32();
                var captured = reader.ReadUInt32();
                reader.ReadUInt32(); // Longitud original.
                if (captured <= length - 32 && interfaceId < linkTypes.Count && linkTypes[(int)interfaceId] == 1)
                {
                    yield return (time, reader.ReadBytes((int)captured));
                }
            }
            stream.Position = blockStart + length;
        }
    }

    /// <summary>Apunta qué nombre corresponde a cada dirección según las respuestas DNS (registros A).</summary>
    private static void ReadDnsAnswers(byte[] dns, Dictionary<IPAddress, string> names)
    {
        try
        {
            if (dns.Length < 12) return;
            var questions = BinaryPrimitives.ReadUInt16BigEndian(dns.AsSpan(4));
            var answers = BinaryPrimitives.ReadUInt16BigEndian(dns.AsSpan(6));
            var offset = 12;
            var asked = "";
            for (var i = 0; i < questions; i++)
            {
                var name = ReadName(dns, ref offset);
                if (i == 0) asked = name;
                offset += 4;
            }
            for (var i = 0; i < answers && offset + 10 <= dns.Length; i++)
            {
                ReadName(dns, ref offset);
                var type = BinaryPrimitives.ReadUInt16BigEndian(dns.AsSpan(offset));
                var dataLength = BinaryPrimitives.ReadUInt16BigEndian(dns.AsSpan(offset + 8));
                offset += 10;
                if (type == 1 && dataLength == 4 && offset + 4 <= dns.Length && asked.Length > 0)
                {
                    names[new IPAddress(dns.AsSpan(offset, 4))] = asked;
                }
                offset += dataLength;
            }
        }
        catch (Exception ex) when (ex is ArgumentOutOfRangeException or IndexOutOfRangeException)
        {
            // Una respuesta cortada (la grabación guarda los paquetes enteros, pero puede faltar el final).
        }
    }

    private static string ReadName(byte[] data, ref int offset)
    {
        var labels = new List<string>();
        var position = offset;
        var jumped = false;
        for (var guard = 0; guard < 64; guard++)
        {
            var length = data[position];
            if (length == 0)
            {
                position++;
                break;
            }
            if ((length & 0xC0) == 0xC0)
            {
                var pointer = ((length & 0x3F) << 8) | data[position + 1];
                if (!jumped) offset = position + 2;
                jumped = true;
                position = pointer;
                continue;
            }
            labels.Add(Encoding.ASCII.GetString(data, position + 1, length));
            position += length + 1;
        }
        if (!jumped) offset = position;
        return string.Join('.', labels);
    }
}
