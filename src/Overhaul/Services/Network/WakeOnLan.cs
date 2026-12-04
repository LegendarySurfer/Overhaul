using System.Globalization;
using System.Net;
using System.Net.Sockets;

namespace Overhaul.Services.Network;

/// <summary>
/// Encender un PC a distancia (Wake-on-LAN): se envía a toda la red el «paquete mágico», que lleva 16 veces la MAC del
/// equipo. Su tarjeta de red lo reconoce aunque esté apagado, si el encendido por red está activado en la BIOS y en Windows.
/// </summary>
internal static class WakeOnLan
{
    public static void Send(string mac, LocalNetwork network)
    {
        var bytes = mac.Split('-', ':').Select(part => byte.Parse(part, NumberStyles.HexNumber, CultureInfo.InvariantCulture)).ToArray();
        if (bytes.Length != 6) throw new ArgumentException($"MAC no válida: {mac}", nameof(mac));

        var packet = new byte[6 + 16 * 6];
        Array.Fill(packet, (byte)0xFF, 0, 6);
        for (var i = 0; i < 16; i++) bytes.CopyTo(packet, 6 + i * 6);

        // Desde la tarjeta de esta red, a la difusión general y a la de la propia red, por los puertos habituales (9 y 7).
        using var udp = new UdpClient(new IPEndPoint(network.Address, 0)) { EnableBroadcast = true };
        foreach (var target in new[] { IPAddress.Broadcast, network.Broadcast }.Distinct())
        {
            foreach (var port in new[] { 9, 7 })
            {
                udp.Send(packet, packet.Length, new IPEndPoint(target, port));
            }
        }
    }
}
