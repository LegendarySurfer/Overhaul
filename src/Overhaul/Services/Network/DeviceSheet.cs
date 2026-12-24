using System.ComponentModel;

namespace Overhaul.Services.Network;

/// <summary>Un apartado de la ficha: un título y su texto.</summary>
public sealed record SheetSection(string Title, string Text);

/// <summary>
/// La ficha de un aparato (menú ⋯ › Ficha del aparato): todo lo que se sabe de él junto, las IP que ha tenido en esta red
/// y, si se pide, todos sus puertos abiertos (no solo los conocidos que se prueban al escanear).
/// </summary>
public sealed class DeviceSheet : INotifyPropertyChanged
{
    private readonly CancellationTokenSource _closing = new();
    private bool _scanning;

    public DeviceSheet(DeviceView device)
    {
        Device = device;
        Sections = BuildSections(device);
        if (device.IsOffline) PortsText = "Está desconectado: para buscar sus puertos tiene que estar encendido y conectado a la red.";
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public DeviceView Device { get; }
    public string Title => Device.HasName ? Device.Name : Device.Ip;
    public string Subtitle => MachineInfo.JoinParts(Device.Role, Device.HasName ? Device.Ip : "", Device.Vendor,
        Device.IsOffline ? "desconectado" : Device.IsRestored ? "conectado en el último escaneo" : "conectado");
    public IReadOnlyList<SheetSection> Sections { get; }
    public IReadOnlyList<DeviceService> Webs => Device.Services.Where(s => s.IsWeb).ToList();
    public bool HasWebs => Webs.Count > 0;

    private static List<SheetSection> BuildSections(DeviceView device)
    {
        var sections = new List<SheetSection> { new("Nombre", device.NameDetail) };
        if (device.IsNew) sections.Add(new SheetSection("Aparato nuevo", device.NewDetail));
        sections.Add(new SheetSection("Fabricante y modelo", device.VendorDetail));
        sections.Add(new SheetSection("Dirección y respuesta", $"IP: {device.Ip}\nMAC: {device.Mac}\n{device.ResponseDetail}"));

        var risky = device.Services.Where(s => s.HasWarning).ToList();
        if (risky.Count > 0)
        {
            sections.Add(new SheetSection("Conviene revisar", string.Join("\n", risky.Select(s => $"• {s.Label}: {s.Warning}"))));
        }
        sections.Add(new SheetSection("Servicios",
            device.Services.Count > 0 ? string.Join("\n", device.Services.Select(DeviceView.ServiceLine))
            : device.IsOffline ? "No se sabe: está desconectado."
            : "No se ha encontrado ninguno de los habituales. Puedes buscar todos sus puertos abiertos más abajo."));

        var history = new List<string>();
        if (device.SeenText.Length > 0) history.Add(device.SeenText);
        if (device.IpHistory.Count > 0) history.Add("IP que ha tenido en esta red:\n" + string.Join("\n", device.IpHistory.Select(ip => $"• {ip}")));
        sections.Add(new SheetSection("Historial en esta red",
            history.Count > 0 ? string.Join("\n", history)
            : device.Device.IsThisComputer ? "Es este equipo." : "No hay historial: Overhaul no lo recuerda (hace falta su MAC)."));
        return sections;
    }

    // ---- Todos los puertos ----

    /// <summary>Se pueden buscar sus puertos si está conectado (o lo estaba en el último escaneo) y se sabe su IP.</summary>
    public bool CanScanPorts => Device.IsOnline && Device.CanPing && !_scanning;

    public string PortsText { get; private set; } =
        $"Al escanear solo se prueban los puertos habituales. Aquí se prueban {ServiceScanner.AllPortsCount}: del 1 al 1024 y otros " +
        "conocidos. Tarda unos segundos.";

    public IReadOnlyList<string> Ports { get; private set; } = [];
    public bool HasPorts => Ports.Count > 0;

    public async Task ScanPortsAsync()
    {
        if (!CanScanPorts) return;
        _scanning = true;
        Notify(nameof(CanScanPorts));
        var address = Device.Device.Address;
        try
        {
            var progress = new Progress<(int Done, int Total)>(p =>
            {
                PortsText = $"Probando puertos… {p.Done} de {p.Total}";
                Notify(nameof(PortsText));
            });
            var open = await ServiceScanner.ScanAllPortsAsync(address, progress, _closing.Token);
            Ports = open.Select(p => $"{p.Port} · {p.Label}: {p.Description}").ToList();
            PortsText = open.Count == 0
                ? $"No tiene ninguno abierto de los {ServiceScanner.AllPortsCount} que se han probado (o un cortafuegos no deja verlos)."
                : $"{MachineInfo.Plural(open.Count, "puerto abierto", "puertos abiertos")} de los {ServiceScanner.AllPortsCount} que se han probado:";
            Log.Info($"Puertos abiertos de {address}: {(open.Count == 0 ? "ninguno" : string.Join(", ", open.Select(p => p.Port)))}.");
        }
        catch (OperationCanceledException)
        {
            return; // Se ha cerrado la ficha.
        }
        catch (Exception ex)
        {
            PortsText = $"No se han podido probar sus puertos: {ex.Message}";
        }
        finally
        {
            _scanning = false;
        }
        Notify(nameof(Ports), nameof(HasPorts), nameof(PortsText), nameof(CanScanPorts));
    }

    /// <summary>Al cerrar la ficha: se deja de probar puertos.</summary>
    public void Close() => _closing.Cancel();

    /// <summary>Toda la ficha como texto, para copiarla.</summary>
    public string AllText
    {
        get
        {
            var parts = new List<string> { Title, Subtitle };
            parts.AddRange(Sections.Select(s => $"{s.Title}\n{s.Text}"));
            if (Ports.Count > 0) parts.Add("Puertos abiertos\n" + string.Join("\n", Ports));
            return string.Join("\n\n", parts);
        }
    }

    private void Notify(params string[] names)
    {
        foreach (var name in names) PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
