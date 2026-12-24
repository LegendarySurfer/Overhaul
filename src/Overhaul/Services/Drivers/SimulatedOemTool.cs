#if DEBUG
using Overhaul.Services.Updates;

namespace Overhaul.Services.Drivers;

/// <summary>
/// Solo en Debug, con OVERHAUL_FABRICANTE_SIMULAR=HP, Dell o Lenovo: una herramienta del fabricante de mentira, que tarda
/// un poco y devuelve una lista de ejemplo, para probar la tarjeta en cualquier equipo. No instala nada.
/// </summary>
internal sealed class SimulatedOemTool(string brand) : IOemTool
{
    private readonly IOemTool _real = brand switch
    {
        "Dell" => new DellCommandUpdate(),
        "Lenovo" => new LenovoSystemUpdate(),
        _ => new HpImageAssistant(),
    };

    public string Name => _real.Name + " (simulado)";
    public string Description => _real.Description;
    public string Intro => _real.Intro;
    public bool ListsUpdates => _real.ListsUpdates;
    public bool InstallsByKind => _real.InstallsByKind;
    public IReadOnlyList<OemUpdate> Choices => _real.Choices;

    public async Task<IReadOnlyList<OemUpdate>> ScanAsync(TaskContext context, bool updateTool = true)
    {
        context.Report($"{Name} está analizando el equipo…");
        await Task.Delay(TimeSpan.FromSeconds(2), context.Token);
        var day = new DateTime(2026, 10, 14);
        return
        [
            new("sp160001", "Intel Wireless LAN Driver", OemKind.Driver, "23.110.0.5", "22.250.1.2", "Recommended", day, 48_200_000),
            new("sp160002", "Realtek High Definition Audio Driver", OemKind.Driver, "6.0.9821.1", "", "Routine", day.AddDays(-30), 310_000_000),
            new("sp160003", $"{brand} System BIOS", OemKind.Bios, "01.21.00", "01.17.00", "Critical", day.AddDays(-5), 25_400_000),
            new("sp160004", "Intel Management Engine Firmware", OemKind.Firmware, "16.1.32.2473", "16.1.30.2307", "Recommended", null, 12_000_000),
            new("sp160005", $"{brand} Notifications", OemKind.Software, "1.3.4", "", "Routine", null, null),
        ];
    }

    public async Task<OemInstall> InstallAsync(IReadOnlyList<OemUpdate> updates, TaskContext context)
    {
        context.Report($"{Name} está instalando… (no se instala nada)");
        await Task.Delay(TimeSpan.FromSeconds(3));
        var results = updates.Select(u => u.Kind switch
        {
            OemKind.Bios => new OemResult(u, UpdateItemState.NeedsReboot, "Instalada: falta reiniciar"),
            OemKind.Software => new OemResult(u, UpdateItemState.Failed, "No se ha podido instalar"),
            _ => new OemResult(u, UpdateItemState.Installed, "Instalada"),
        }).ToList();
        return new OemInstall(results, ListsUpdates ? [] : [$"{_real.Name} ha instalado (simulado): Intel Graphics Driver 31.0 · Installed."]);
    }
}
#endif
