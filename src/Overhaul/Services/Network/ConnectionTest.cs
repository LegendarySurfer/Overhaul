using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;

namespace Overhaul.Services.Network;

/// <summary>
/// Va sumando pings: cuántos se han enviado y respondido, lo que tardan y cuánto varía de uno a otro (la fluctuación o
/// «jitter», que es lo que corta las videollamadas y los juegos aunque la media sea buena).
/// </summary>
public sealed class PingCounter
{
    private long _total;
    private long _jitterTotal;
    private long? _previous;
    private int _jitterSamples;

    public int Sent { get; private set; }
    public int Received { get; private set; }
    public long? Last { get; private set; }
    public long Min { get; private set; }
    public long Max { get; private set; }
    public long Average => Received > 0 ? _total / Received : 0;
    public long Jitter => _jitterSamples > 0 ? _jitterTotal / _jitterSamples : 0;
    public int Lost => Sent - Received;
    public int LostPercent => Sent == 0 ? 0 : (int)Math.Round(Lost * 100.0 / Sent);

    public void Add(long? ms)
    {
        Sent++;
        Last = ms;
        if (ms is not { } value)
        {
            _previous = null;
            return;
        }
        Min = Received == 0 ? value : Math.Min(Min, value);
        Max = Math.Max(Max, value);
        Received++;
        _total += value;
        if (_previous is { } previous)
        {
            _jitterTotal += Math.Abs(value - previous);
            _jitterSamples++;
        }
        _previous = value;
    }

    /// <summary>«Han respondido 19 de 20 (5 % perdido). Mínimo 3 ms, media 4 ms, máximo 9 ms; fluctúa 1 ms.»</summary>
    public string Long => Received == 0 ? $"No ha respondido a ninguno de los {Sent} pings."
        : $"Han respondido {Received} de {Sent} ({LostPercent} % perdido). Mínimo {Ms(Min)}, media {Ms(Average)}, máximo {Ms(Max)}; " +
          $"fluctúa {Ms(Jitter)} de un ping a otro.";

    /// <summary>«12 ms», o «menos de 1 ms» (Windows da 0 a lo que tarda menos de un milisegundo). Para los textos largos.</summary>
    public static string Ms(long ms) => ms < 1 ? "menos de 1 ms" : $"{ms} ms";

    /// <summary>Lo mismo en corto, para la columna Respuesta: «12 ms» o «&lt; 1 ms».</summary>
    public static string ShortMs(long ms) => ms < 1 ? "< 1 ms" : $"{ms} ms";
}

/// <summary>Una línea de la prueba de conexión: qué se ha probado y cómo ha ido.</summary>
public sealed record ConnectionCheck(string What, string Result, bool IsBad);

/// <summary>El resultado de la prueba de conexión: cada comprobación y lo que se deduce de todas.</summary>
public sealed record ConnectionReport(IReadOnlyList<ConnectionCheck> Checks, string Verdict, bool IsBad, DateTime At);

/// <summary>
/// ¿Falla el Wi-Fi o falla internet? Se hace ping a la vez al router y a dos servidores DNS públicos (Cloudflare y
/// Google), y se traducen dos nombres de webs. Si el router va mal, el problema está en casa (el Wi-Fi o el cable); si
/// el router va bien y lo de fuera no, está en el router o en el operador; si solo fallan los nombres, en los DNS.
/// </summary>
internal static class ConnectionTest
{
    private const int Pings = 20;
    private static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan DnsTimeout = TimeSpan.FromSeconds(5);

    private static readonly (string Ip, string Name)[] PublicServers = [("1.1.1.1", "Cloudflare (1.1.1.1)"), ("8.8.8.8", "Google (8.8.8.8)")];
    private static readonly string[] Names = ["www.google.com", "www.microsoft.com"];

    public static async Task<ConnectionReport> RunAsync(LocalNetwork network, TaskContext context)
    {
        var token = context.Token;
        context.Report("Haciendo ping al router y a internet…");
        var router = network.Gateway is { } gateway ? PingAsync(gateway, token) : Task.FromResult(new PingCounter());
        var outside = PublicServers.Select(s => PingAsync(IPAddress.Parse(s.Ip), token)).ToList();
        var names = Names.Select(n => ResolveAsync(n, token)).ToList();
        await Task.WhenAll(outside.Append(router));
        var resolved = await Task.WhenAll(names);

        var checks = new List<ConnectionCheck>();
        var routerStats = await router;
        var routerBad = network.Gateway is not null && IsBad(routerStats, local: true);
        if (network.Gateway is { } address)
        {
            checks.Add(new ConnectionCheck($"Router ({address})", routerStats.Long, routerBad));
        }
        var outsideStats = new List<PingCounter>();
        for (var i = 0; i < PublicServers.Length; i++)
        {
            var stats = await outside[i];
            outsideStats.Add(stats);
            checks.Add(new ConnectionCheck($"Internet: {PublicServers[i].Name}", stats.Long, IsBad(stats, local: false)));
        }
        for (var i = 0; i < Names.Length; i++)
        {
            var (ok, text) = resolved[i];
            checks.Add(new ConnectionCheck($"Nombres de webs (DNS): {Names[i]}", text, !ok));
        }

        var (verdict, bad) = Diagnose(network, routerStats, outsideStats, resolved.All(r => r.Ok));
        if (!bad && OddServer(outsideStats) is { } odd)
        {
            verdict += $" {PublicServers[odd].Name} no responde bien desde esta red, pero el otro sí: puede que tu red o tu operador lo bloqueen.";
        }
        Log.Info($"Prueba de conexión: {verdict} " + string.Join(" ", checks.Select(c => $"{c.What}: {c.Result}")));
        return new ConnectionReport(checks, verdict, bad, DateTime.Now);
    }

    private static async Task<PingCounter> PingAsync(IPAddress address, CancellationToken token)
    {
        var counter = new PingCounter();
        for (var i = 0; i < Pings; i++)
        {
            var started = Stopwatch.StartNew();
            counter.Add(await NetworkScanner.PingOnceAsync(address, token));
            var wait = Interval - started.Elapsed;
            if (wait > TimeSpan.Zero && i < Pings - 1) await Task.Delay(wait, token);
        }
        return counter;
    }

    /// <summary>
    /// Traduce el nombre preguntando a los servidores DNS, sin la caché de Windows: si no, una web visitada hace poco
    /// saldría bien aunque el DNS estuviera caído.
    /// </summary>
    private static async Task<(bool Ok, string Text)> ResolveAsync(string name, CancellationToken token)
    {
        var watch = Stopwatch.StartNew();
        var query = Task.Run(() => QueryWithoutCache(name));
        var done = await Task.WhenAny(query, Task.Delay(DnsTimeout, token));
        token.ThrowIfCancellationRequested();
        if (done != query) return (false, $"No ha contestado en {DnsTimeout.TotalSeconds:0} segundos.");
        var (address, error) = await query;
        return address is not null
            ? (true, $"Traducido en {watch.ElapsedMilliseconds} ms ({address}).")
            : (false, $"No se ha podido traducir: {error}");
    }

    /// <summary>La primera dirección IPv4 del nombre (DnsQuery con DNS_QUERY_BYPASS_CACHE), o por qué no la hay.</summary>
    private static (IPAddress? Address, string Error) QueryWithoutCache(string name)
    {
        var status = DnsQuery_W(name, DnsTypeA, DnsQueryBypassCache, IntPtr.Zero, out var records, IntPtr.Zero);
        if (status != 0) return (null, new Win32Exception(status).Message);
        try
        {
            // DNS_RECORD: pNext, pName, wType, wDataLength, Flags, dwTtl, dwReserved y los datos (la IPv4, en un registro A).
            var typeOffset = 2 * IntPtr.Size;
            var dataOffset = typeOffset + 16;
            for (var record = records; record != IntPtr.Zero; record = Marshal.ReadIntPtr(record))
            {
                if ((ushort)Marshal.ReadInt16(record, typeOffset) != DnsTypeA) continue; // Los CNAME van delante.
                var bytes = new byte[4];
                Marshal.Copy(record + dataOffset, bytes, 0, 4);
                return (new IPAddress(bytes), "");
            }
            return (null, "no ha devuelto ninguna dirección.");
        }
        finally
        {
            DnsRecordListFree(records, DnsFreeRecordList);
        }
    }

    private const ushort DnsTypeA = 1;
    private const uint DnsQueryBypassCache = 0x8;
    private const int DnsFreeRecordList = 1;

    [DllImport("dnsapi.dll", CharSet = CharSet.Unicode)]
    private static extern int DnsQuery_W(string name, ushort type, uint options, IntPtr servers, out IntPtr results, IntPtr reserved);

    [DllImport("dnsapi.dll")]
    private static extern void DnsRecordListFree(IntPtr records, int freeType);

    /// <summary>Hacia el router (local) se espera mucho menos que hacia internet.</summary>
    private static bool IsBad(PingCounter stats, bool local) =>
        stats.Received == 0 || stats.LostPercent >= (local ? 10 : 5) || stats.Average > (local ? 50 : 150) || stats.Jitter > (local ? 30 : 50);

    private static PingCounter? Best(IReadOnlyList<PingCounter> outside) => outside.Where(s => s.Received > 0)
        .OrderBy(s => IsBad(s, local: false)).ThenBy(s => s.LostPercent).ThenBy(s => s.Average).FirstOrDefault();

    /// <summary>El servidor de internet que va mal cuando el otro va bien (o null si van igual).</summary>
    private static int? OddServer(IReadOnlyList<PingCounter> outside)
    {
        var bad = Enumerable.Range(0, outside.Count).Where(i => IsBad(outside[i], local: false)).ToList();
        return bad.Count == 1 && outside.Count > 1 ? bad[0] : null;
    }

    private static (string Verdict, bool Bad) Diagnose(LocalNetwork network, PingCounter router, IReadOnlyList<PingCounter> outside, bool namesOk)
    {
        var internetDown = outside.All(s => s.Received == 0);
        // Internet se juzga por el servidor que mejor va: hay redes y operadores que bloquean o desvían uno de ellos (el
        // 1.1.1.1 sobre todo), y eso no quiere decir que internet vaya mal. Del otro se avisa aparte (OddServer).
        var best = Best(outside);
        var internetBad = best is null || IsBad(best, local: false);
        var wifi = network.Kind == "Wi-Fi";

        if (network.Gateway is null)
        {
            return internetDown
                ? ("Esta red no tiene router y no llega a internet.", true)
                : ("Esta red no tiene router, pero llega a internet por otro sitio.", false);
        }
        if (router.Received == 0)
        {
            return internetDown
                ? ("No responde ni el router ni internet: comprueba que estás conectado a la red buena y que el router está encendido; " +
                   "si lo está, reinícialo.", true)
                : ("El router no responde al ping (algunos lo tienen bloqueado), pero internet funciona.", false);
        }
        if (IsBad(router, local: true))
        {
            var why = router.LostPercent >= 10 ? $"se pierde el {router.LostPercent} % de los paquetes"
                : router.Jitter > 30 ? $"la respuesta varía mucho (fluctúa {PingCounter.Ms(router.Jitter)})"
                : $"tarda mucho en responder ({PingCounter.Ms(router.Average)} de media)";
            return ($"Falla la conexión con el router: {why}. El problema está en casa, no en internet. " +
                    (wifi ? "Acércate al router, quita obstáculos o prueba con cable; si hay muchas redes cerca, cambia el canal del Wi-Fi."
                          : "Prueba con otro cable u otra toma del router."), true);
        }
        if (internetDown)
        {
            return ("La red de casa va bien, pero no llega a internet: el fallo está en el router o en el operador. Reinicia el router; " +
                    "si sigue igual, llama a tu operador.", true);
        }
        if (internetBad)
        {
            return ($"La red de casa va bien, pero la conexión a internet {(best!.LostPercent >= 5 ? "pierde paquetes" : "va lenta o a tirones")}. " +
                    "Suele ser cosa del operador, o de alguien que está usando mucho internet en casa (descargas, copias en la nube).", true);
        }
        if (!namesOk)
        {
            return ("Internet funciona, pero falla la traducción de los nombres de las webs (DNS): por eso las páginas no cargan. " +
                    "Prueba a reiniciar el router o a poner los DNS 1.1.1.1 y 8.8.8.8 en el router o en Windows.", true);
        }
        return ($"Todo bien: el router responde en {PingCounter.Ms(router.Average)} e internet en {PingCounter.Ms(best?.Average ?? 0)}, " +
                "sin pérdidas que importen.", false);
    }
}
