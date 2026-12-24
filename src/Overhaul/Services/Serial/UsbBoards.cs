using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace Overhaul.Services.Serial;

public enum BoardState { Ready, MissingDriver, DriverError, Bootloader }

/// <summary>Un puerto serie del equipo, para el selector del monitor serie.</summary>
public sealed record SerialPortInfo(string Name, string Description)
{
    public string Display => Description.Length > 0 ? $"{Name} · {Description}" : Name;

    /// <summary>Para ordenar COM2 antes que COM10.</summary>
    public int Number => int.TryParse(Name.AsSpan(3), out var number) ? number : int.MaxValue;
}

/// <summary>Una placa (o un adaptador USB-serie) conectada por USB.</summary>
public sealed record UsbBoard
{
    /// <summary>«COM5»; vacío si le falta el driver o está en modo de carga.</summary>
    public string Port { get; init; } = "";

    /// <summary>«Arduino Uno», «Chip USB-serie CH340»…</summary>
    public string Title { get; init; } = "";

    /// <summary>Qué placas lo llevan o qué hay que hacer.</summary>
    public string Detail { get; init; } = "";

    /// <summary>Como la llama Windows: «USB-SERIAL CH340 (COM5)».</summary>
    public string WindowsName { get; init; } = "";

    /// <summary>Fabricante y producto USB: «1A86:7523».</summary>
    public string UsbId { get; init; } = "";

    public BoardState State { get; init; }
    public int ErrorCode { get; init; }
    public string DriverName { get; init; } = "";
    public string DriverUrl { get; init; } = "";

    public bool HasPort => Port.Length > 0;
    public bool HasDriverLink => State is BoardState.MissingDriver or BoardState.DriverError && DriverUrl.Length > 0;
    public bool HasProblem => State is BoardState.MissingDriver or BoardState.DriverError;

    public string StateText => State switch
    {
        BoardState.Ready => $"Lista en {Port}",
        BoardState.MissingDriver => "Falta el driver",
        BoardState.DriverError => $"El driver da error (código {ErrorCode})",
        _ => "En modo de carga",
    };

    public string Glyph => State switch
    {
        BoardState.Ready => "",
        BoardState.Bootloader => "",
        _ => "",
    };

    /// <summary>La línea pequeña de abajo: el nombre de Windows y el identificador USB.</summary>
    public string TechnicalText => $"{WindowsName} · USB {UsbId}";

    /// <summary>Qué hacer si falta el driver o da error.</summary>
    public string Advice => State switch
    {
        BoardState.MissingDriver when DriverUrl.Length > 0 =>
            $"Windows no tiene el driver del chip {DriverName}. Pulsa «Descargar el driver» para bajarlo de su web oficial, instálalo y después desenchufa y vuelve a enchufar la placa.",
        BoardState.MissingDriver =>
            "Windows no tiene su driver. Búscalo en Windows Update (Configuración › Windows Update › Opciones avanzadas › Actualizaciones opcionales).",
        BoardState.DriverError =>
            "Windows tiene un driver, pero no arranca. Prueba otro puerto USB u otro cable; si sigue igual, reinstala el driver" +
            (DriverName.Length > 0 ? $" del chip {DriverName}." : "."),
        _ => "",
    };
}

/// <summary>
/// Las placas conectadas por USB: ESP32, Arduino, Raspberry Pi Pico… y los chips USB-serie que llevan (CH340, CP2102,
/// FTDI). Se reconocen por el fabricante y el producto USB (VID y PID), así que también aparecen las que no tienen
/// driver, para avisar.
/// </summary>
internal static partial class UsbBoards
{
    /// <param name="Pid">Vacío: cualquier producto de ese fabricante.</param>
    private sealed record Chip(string Vid, string Pid, string Title, string Detail, string Driver = "", string DriverUrl = "", bool Bootloader = false);

    private const string WchCh341 = "https://www.wch-ic.com/downloads/CH341SER_EXE.html";
    private const string WchCh343 = "https://www.wch-ic.com/downloads/CH343SER_EXE.html";
    private const string Silabs = "https://www.silabs.com/developer-tools/usb-to-uart-bridge-vcp-drivers";
    private const string Ftdi = "https://ftdichip.com/drivers/vcp-drivers/";

    private const string EspAndArduinoClones = "Lo llevan muchas placas ESP32 y ESP8266 (NodeMCU, Wemos D1 mini…) y los Arduino clónicos.";

    private static readonly Chip[] Chips =
    [
        // Chips USB-serie (la placa en sí no se puede saber: solo el chip)
        new("1A86", "7523", "Placa con chip CH340", EspAndArduinoClones, "CH340", WchCh341),
        new("1A86", "7522", "Placa con chip CH340K", EspAndArduinoClones, "CH340", WchCh341),
        new("1A86", "5523", "Placa con chip CH341", "Adaptadores USB-serie y programadores baratos.", "CH341", WchCh341),
        new("1A86", "55D4", "Placa con chip CH9102", "Lo llevan muchas placas ESP32 recientes.", "CH9102", WchCh343),
        new("1A86", "55D3", "Placa con chip CH343", "Lo llevan algunas placas ESP32 recientes.", "CH343", WchCh343),
        new("10C4", "EA60", "Placa con chip CP2102", "Lo llevan las ESP32 DevKit, NodeMCU y muchas otras placas.", "CP210x", Silabs),
        new("10C4", "EA70", "Placa con chip CP2105", "Adaptadores USB-serie dobles.", "CP210x", Silabs),
        new("10C4", "EA71", "Placa con chip CP2108", "Adaptadores USB-serie cuádruples.", "CP210x", Silabs),
        new("0403", "6001", "Adaptador FTDI FT232R", "Adaptadores USB-serie y Arduino antiguos (Duemilanove, Nano clásico).", "FTDI", Ftdi),
        new("0403", "6010", "Adaptador FTDI FT2232", "ESP-Prog, ESP-WROVER-KIT y depuradores JTAG.", "FTDI", Ftdi),
        new("0403", "6011", "Adaptador FTDI FT4232", "Adaptadores USB-serie cuádruples y depuradores.", "FTDI", Ftdi),
        new("0403", "6014", "Adaptador FTDI FT232H", "Adaptadores USB-serie, I2C y SPI.", "FTDI", Ftdi),
        new("0403", "6015", "Adaptador FTDI FT231X", "Adaptadores USB-serie y placas de Adafruit y SparkFun.", "FTDI", Ftdi),
        new("067B", "2303", "Adaptador Prolific PL2303", "Cables adaptadores USB-serie.", "PL2303"),

        // ESP32 con USB propio
        new("303A", "1001", "ESP32 con USB integrado", "Un ESP32-S3, C3, C6 o H2 conectado por su propio USB (USB JTAG/serial)."),
        new("303A", "0002", "ESP32-S2 con USB integrado", "Un ESP32-S2 conectado por su propio USB."),
        new("303A", "", "Placa de Espressif", "Una placa ESP32 conectada por su propio USB."),

        // Arduino
        new("2341", "0043", "Arduino Uno", "Placa Arduino Uno R3."),
        new("2341", "0001", "Arduino Uno", "Placa Arduino Uno."),
        new("2A03", "0043", "Arduino Uno", "Placa Arduino Uno R3."),
        new("2341", "0042", "Arduino Mega 2560", "Placa Arduino Mega 2560 R3."),
        new("2341", "0010", "Arduino Mega 2560", "Placa Arduino Mega 2560."),
        new("2341", "8036", "Arduino Leonardo", "Placa Arduino Leonardo."),
        new("2341", "0036", "Arduino Leonardo en modo de carga", "Placa Arduino Leonardo esperando un programa."),
        new("2341", "8037", "Arduino Micro", "Placa Arduino Micro."),
        new("2341", "0058", "Arduino Nano Every", "Placa Arduino Nano Every."),
        new("2341", "805A", "Arduino Nano 33 BLE", "Placa Arduino Nano 33 BLE."),
        new("2341", "8057", "Arduino Nano 33 IoT", "Placa Arduino Nano 33 IoT."),
        new("2341", "0070", "Arduino Nano ESP32", "Placa Arduino Nano ESP32 (con un ESP32-S3)."),
        new("2341", "0069", "Arduino Uno R4 Minima", "Placa Arduino Uno R4 Minima."),
        new("2341", "1002", "Arduino Uno R4 WiFi", "Placa Arduino Uno R4 WiFi."),
        new("2341", "8054", "Arduino MKR WiFi 1010", "Placa Arduino MKR WiFi 1010."),
        new("2341", "", "Placa Arduino", "Placa oficial de Arduino."),
        new("2A03", "", "Placa Arduino", "Placa de Arduino.org."),

        // Raspberry Pi Pico
        new("2E8A", "0005", "Raspberry Pi Pico con MicroPython", "Placa Raspberry Pi Pico (RP2040) con MicroPython."),
        new("2E8A", "000A", "Raspberry Pi Pico", "Placa Raspberry Pi Pico (RP2040) con un programa propio."),
        new("2E8A", "0003", "Raspberry Pi Pico en modo de carga",
            "Aparece como una unidad de disco (RPI-RP2): ya se puede grabar en la pestaña «Grabar placas».", Bootloader: true),
        new("2E8A", "000F", "Raspberry Pi Pico 2 en modo de carga",
            "Aparece como una unidad de disco (RP2350): ya se puede grabar en la pestaña «Grabar placas».", Bootloader: true),
        new("2E8A", "", "Placa Raspberry Pi Pico", "Placa con un chip RP2040 o RP2350."),

        // Otros
        new("239A", "", "Placa de Adafruit", "Placa de Adafruit (Feather, QT Py, ItsyBitsy…)."),
        new("1B4F", "", "Placa de SparkFun", "Placa de SparkFun."),
        new("2886", "", "Placa de Seeed Studio", "Placa de Seeed Studio (XIAO, Wio…)."),
        new("16C0", "0483", "Teensy", "Placa Teensy."),
        new("0483", "5740", "Placa STM32", "Placa STM32 con puerto serie por USB."),
        new("1366", "", "Depurador SEGGER J-Link", "Depurador J-Link con puerto serie."),
    ];

    public static (IReadOnlyList<UsbBoard> Boards, IReadOnlyList<SerialPortInfo> Ports) Read()
    {
        var rows = Wmi.Query(
            "SELECT Name, DeviceID, PNPClass, ConfigManagerErrorCode, Manufacturer FROM Win32_PnPEntity " +
            "WHERE PNPClass = 'Ports' OR ConfigManagerErrorCode <> 0 OR DeviceID LIKE 'USB%'");

        var boards = new List<(UsbBoard Board, bool IsInterface)>();
        var ports = new List<SerialPortInfo>();
        foreach (var row in rows)
        {
            var id = row.Text("DeviceID");
            var name = row.Text("Name");
            var usb = UsbIdPattern().Match(id);
            var vid = usb.Success ? usb.Groups[1].Value.ToUpperInvariant() : "";
            var pid = usb.Success ? usb.Groups[2].Value.ToUpperInvariant() : "";
            var chip = usb.Success ? Find(vid, pid) : null;
            var isInterface = id.Contains("&MI_", StringComparison.OrdinalIgnoreCase);
            var error = (int)row.Number("ConfigManagerErrorCode");
            var com = ComPattern().Match(name);

            if (row.Text("PNPClass") == "Ports" && com.Success && error == 0)
            {
                var portName = com.Groups[1].Value.ToUpperInvariant();
                ports.Add(new SerialPortInfo(portName, ComPattern().Replace(name, "").Trim()));
                if (!usb.Success) continue; // El puerto serie de la placa base, el de Bluetooth…
                boards.Add((new UsbBoard
                {
                    Port = portName,
                    Title = chip?.Title ?? "Puerto serie USB",
                    Detail = chip?.Detail ?? (row.Text("Manufacturer") is { Length: > 0 } maker ? $"Fabricante del driver: {maker}." : ""),
                    WindowsName = name,
                    UsbId = $"{vid}:{pid}",
                    State = BoardState.Ready,
                    DriverName = chip?.Driver ?? "",
                    DriverUrl = chip?.DriverUrl ?? "",
                }, isInterface));
            }
            else if (chip is { Bootloader: true })
            {
                if (isInterface) continue; // Una placa en modo de carga trae varias partes: basta con el aparato entero.
                boards.Add((new UsbBoard
                {
                    Title = chip.Title, Detail = chip.Detail, WindowsName = name, UsbId = $"{vid}:{pid}", State = BoardState.Bootloader,
                }, isInterface));
            }
            else if (chip is not null && error != 0)
            {
                boards.Add((new UsbBoard
                {
                    Title = chip.Title,
                    Detail = chip.Detail,
                    WindowsName = name.Length > 0 ? name : id,
                    UsbId = $"{vid}:{pid}",
                    State = error == 28 ? BoardState.MissingDriver : BoardState.DriverError, // 28: el dispositivo no tiene driver.
                    ErrorCode = error,
                    DriverName = chip.Driver,
                    DriverUrl = chip.DriverUrl,
                }, isInterface));
            }
        }

        // Puertos que Windows conoce pero no aparecen como aparato (por ejemplo, puertos virtuales).
        foreach (var name in RegisteredPorts().Where(n => ports.All(p => !p.Name.Equals(n, StringComparison.OrdinalIgnoreCase))))
        {
            ports.Add(new SerialPortInfo(name, ""));
        }

        // Las placas con USB propio (ESP32-S3) traen, además del puerto serie, una parte para depurar que no suele tener
        // driver y no hace falta: si la misma placa ya tiene su puerto, esa parte no se cuenta como problema.
        var ready = boards.Where(b => b.Board.State == BoardState.Ready).Select(b => b.Board.UsbId).ToHashSet();
        var result = boards
            .Where(b => !(b.Board.HasProblem && b.IsInterface && ready.Contains(b.Board.UsbId)))
            .Select(b => b.Board)
            .OrderBy(b => b.State == BoardState.Ready ? 0 : 1)
            .ThenBy(b => b.HasPort ? new SerialPortInfo(b.Port, "").Number : int.MaxValue)
            .ToList();
        return (result, ports.OrderBy(p => p.Number).ToList());
    }

    private static Chip? Find(string vid, string pid) =>
        Chips.FirstOrDefault(c => c.Vid == vid && c.Pid == pid) ?? Chips.FirstOrDefault(c => c.Vid == vid && c.Pid.Length == 0);

    /// <summary>Los puertos COM que tiene Windows registrados (HKLM\HARDWARE\DEVICEMAP\SERIALCOMM).</summary>
    private static IEnumerable<string> RegisteredPorts()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DEVICEMAP\SERIALCOMM");
            if (key is null) return [];
            return key.GetValueNames().Select(n => key.GetValue(n) as string).OfType<string>()
                .Where(n => n.StartsWith("COM", StringComparison.OrdinalIgnoreCase)).Select(n => n.ToUpperInvariant()).ToList();
        }
        catch (Exception)
        {
            return [];
        }
    }

    // «USB\VID_1A86&PID_7523\…» o, en los FTDI, «FTDIBUS\VID_0403+PID_6001+…».
    [GeneratedRegex(@"VID_([0-9A-F]{4})[&+]PID_([0-9A-F]{4})", RegexOptions.IgnoreCase)]
    private static partial Regex UsbIdPattern();

    [GeneratedRegex(@"\s*\((COM\d+)\)", RegexOptions.IgnoreCase)]
    private static partial Regex ComPattern();
}
