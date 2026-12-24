using System.IO;

namespace Overhaul.Services.Maintenance;

public enum StartupAdvice { None, CanDisable, Keep }

/// <summary>Lo que se sabe de un programa de arranque conocido: su nombre en español, para qué sirve y qué conviene hacer.</summary>
public sealed record StartupInfo(string? Name, string Description, StartupAdvice Advice);

/// <summary>
/// Programas de arranque conocidos. Se reconocen por el archivo que abren, por el nombre de la entrada (Edge pone
/// MicrosoftEdgeAutoLaunch_…) o por la familia del paquete de la Store. Lo que no está aquí sale sin recomendación, salvo
/// lo que instalan los drivers (System32\DriverStore), que mejor no tocar.
/// </summary>
public static class StartupCatalog
{
    private const string Lighter = "Lo puedes abrir tú cuando lo necesites: desactivarlo solo hace que el ordenador arranque más ligero.";

    /// <summary>Por nombre del archivo (en minúsculas).</summary>
    private static readonly Dictionary<string, StartupInfo> ByFile = new(StringComparer.OrdinalIgnoreCase)
    {
        // Mejor dejarlo
        ["securityhealthsystray.exe"] = new("Seguridad de Windows", "El icono de Seguridad de Windows junto al reloj: avisa si el antivirus o el firewall tienen algún problema.", StartupAdvice.Keep),
        ["rtkauduservice64.exe"] = new("Audio Realtek", "El servicio del audio Realtek: sin él pueden dejar de ir los auriculares, el micrófono o las teclas de volumen.", StartupAdvice.Keep),
        ["ravcpl64.exe"] = new("Audio Realtek", "El panel del audio Realtek: detecta cuándo enchufas los auriculares o el micrófono.", StartupAdvice.Keep),
        ["ravbg64.exe"] = new("Audio Realtek", "Parte del audio Realtek: detecta cuándo enchufas los auriculares o el micrófono.", StartupAdvice.Keep),
        ["wavessvc64.exe"] = new("Audio Waves MaxxAudio", "Ajusta el sonido de los altavoces y detecta los auriculares (Dell y otros portátiles): sin él puede sonar peor.", StartupAdvice.Keep),
        ["syntpenh.exe"] = new("Touchpad Synaptics", "Los gestos del touchpad (desplazar con dos dedos, tocar para hacer clic…).", StartupAdvice.Keep),
        ["etdctrl.exe"] = new("Touchpad Elan", "Los gestos del touchpad (desplazar con dos dedos, tocar para hacer clic…).", StartupAdvice.Keep),
        ["avastui.exe"] = new("Avast Antivirus", "El antivirus: sin él no ves sus avisos.", StartupAdvice.Keep),
        ["avgui.exe"] = new("AVG Antivirus", "El antivirus: sin él no ves sus avisos.", StartupAdvice.Keep),
        ["egui.exe"] = new("ESET", "El antivirus: sin él no ves sus avisos.", StartupAdvice.Keep),
        ["avpui.exe"] = new("Kaspersky", "El antivirus: sin él no ves sus avisos.", StartupAdvice.Keep),
        ["bdagent.exe"] = new("Bitdefender", "El antivirus: sin él no ves sus avisos.", StartupAdvice.Keep),
        ["mbamtray.exe"] = new("Malwarebytes", "El icono de Malwarebytes y su protección en tiempo real.", StartupAdvice.Keep),
        ["mcuicnt.exe"] = new("McAfee", "El antivirus: sin él no ves sus avisos.", StartupAdvice.Keep),

        // Según lo uses
        ["onedrive.exe"] = new("OneDrive", "Sincroniza tus archivos con la nube de Microsoft. Si guardas cosas en OneDrive, déjalo; si no lo usas, se puede desactivar.", StartupAdvice.None),
        ["dropbox.exe"] = new("Dropbox", "Sincroniza tus archivos con Dropbox. Si lo usas, déjalo.", StartupAdvice.None),
        ["googledrivefs.exe"] = new("Google Drive", "Sincroniza tus archivos con Google Drive. Si lo usas, déjalo.", StartupAdvice.None),
        ["lghub.exe"] = new("Logitech G HUB", "Aplica los perfiles del ratón y el teclado Logitech: sin él se usan los de fábrica.", StartupAdvice.None),
        ["icue.exe"] = new("Corsair iCUE", "Aplica las luces y perfiles de los periféricos Corsair: sin él se usan los de fábrica.", StartupAdvice.None),
        ["keepass.exe"] = new("KeePass", "El gestor de contraseñas. Con «--preload» solo lo deja precargado para que se abra antes.", StartupAdvice.None),

        // Se puede desactivar
        ["msedge.exe"] = new("Microsoft Edge (precarga)", "Deja Edge cargado en segundo plano para que se abra antes; gasta memoria aunque no lo uses.", StartupAdvice.CanDisable),
        ["ms-teams.exe"] = new("Microsoft Teams", "Abre Teams al iniciar sesión. " + Lighter, StartupAdvice.CanDisable),
        ["teams.exe"] = new("Microsoft Teams", "Abre Teams al iniciar sesión. " + Lighter, StartupAdvice.CanDisable),
        ["spotify.exe"] = new("Spotify", Lighter, StartupAdvice.CanDisable),
        ["discord.exe"] = new("Discord", Lighter, StartupAdvice.CanDisable),
        ["steam.exe"] = new("Steam", Lighter, StartupAdvice.CanDisable),
        ["epicgameslauncher.exe"] = new("Epic Games Launcher", Lighter, StartupAdvice.CanDisable),
        ["eadesktop.exe"] = new("EA app", Lighter, StartupAdvice.CanDisable),
        ["upc.exe"] = new("Ubisoft Connect", Lighter, StartupAdvice.CanDisable),
        ["battle.net.exe"] = new("Battle.net", Lighter, StartupAdvice.CanDisable),
        ["galaxyclient.exe"] = new("GOG Galaxy", Lighter, StartupAdvice.CanDisable),
        ["skype.exe"] = new("Skype", Lighter, StartupAdvice.CanDisable),
        ["zoom.exe"] = new("Zoom", Lighter, StartupAdvice.CanDisable),
        ["telegram.exe"] = new("Telegram", Lighter, StartupAdvice.CanDisable),
        ["slack.exe"] = new("Slack", Lighter, StartupAdvice.CanDisable),
        ["whatsapp.exe"] = new("WhatsApp", Lighter, StartupAdvice.CanDisable),
        ["ccleaner.exe"] = new("CCleaner", "Su vigilancia en segundo plano y sus avisos; no hace falta para limpiar.", StartupAdvice.CanDisable),
        ["ccleaner64.exe"] = new("CCleaner", "Su vigilancia en segundo plano y sus avisos; no hace falta para limpiar.", StartupAdvice.CanDisable),
        ["utorrent.exe"] = new("µTorrent", Lighter, StartupAdvice.CanDisable),
        ["qbittorrent.exe"] = new("qBittorrent", Lighter, StartupAdvice.CanDisable),
        ["ituneshelper.exe"] = new("Ayudante de iTunes", "Abre iTunes al conectar un iPhone o iPad; no hace falta para usar iTunes.", StartupAdvice.CanDisable),
        ["jusched.exe"] = new("Actualizador de Java", "Solo busca versiones nuevas de Java.", StartupAdvice.CanDisable),
        ["adobegcclient.exe"] = new("Adobe (comprobación de licencia)", "Comprueba que el software de Adobe es original; no hace falta para usarlo.", StartupAdvice.CanDisable),
        ["creative cloud.exe"] = new("Adobe Creative Cloud", Lighter, StartupAdvice.CanDisable),
        ["browser_assistant.exe"] = new("Asistente del navegador Opera", "Solo deja Opera precargado y busca sus actualizaciones.", StartupAdvice.CanDisable),
        ["cortana.exe"] = new("Cortana", "Microsoft ya la ha retirado.", StartupAdvice.CanDisable),
    };

    /// <summary>Por el principio del nombre de la entrada o del archivo de la carpeta Inicio.</summary>
    private static readonly (string Prefix, StartupInfo Info)[] ByEntryName =
    [
        ("MicrosoftEdgeAutoLaunch_", ByFile["msedge.exe"]),
        ("Discord", ByFile["discord.exe"]),
        ("Steam", ByFile["steam.exe"]),
        ("Spotify", ByFile["spotify.exe"]),
        ("com.squirrel.Teams", ByFile["teams.exe"]),
    ];

    /// <summary>Por la familia del paquete de la Store (sin el «_editor» del final).</summary>
    private static readonly Dictionary<string, StartupInfo> ByPackage = new(StringComparer.OrdinalIgnoreCase)
    {
        ["MSTeams"] = new("Microsoft Teams", "Abre Teams al iniciar sesión. " + Lighter, StartupAdvice.CanDisable),
        ["Microsoft.YourPhone"] = new("Enlace Móvil", "Conecta tu móvil con el PC. Si no lo usas, se puede desactivar.", StartupAdvice.CanDisable),
        ["Microsoft.Todos"] = new("Microsoft To Do", Lighter, StartupAdvice.CanDisable),
        ["Microsoft.WindowsTerminal"] = new("Terminal", Lighter, StartupAdvice.CanDisable),
        ["Microsoft.PowerAutomateDesktop"] = new("Power Automate", Lighter, StartupAdvice.CanDisable),
        ["Microsoft.MicrosoftOfficeHub"] = new("Microsoft 365 Copilot", "La app de inicio de Office; no hace falta para usar Word, Excel u Outlook.", StartupAdvice.CanDisable),
        ["Microsoft.Copilot"] = new("Copilot", Lighter, StartupAdvice.CanDisable),
        ["Microsoft.GamingApp"] = new("Xbox", Lighter, StartupAdvice.CanDisable),
        ["Microsoft.SkypeApp"] = new("Skype", Lighter, StartupAdvice.CanDisable),
        ["SpotifyAB.SpotifyMusic"] = new("Spotify", Lighter, StartupAdvice.CanDisable),
        ["5319275A.WhatsAppDesktop"] = new("WhatsApp", Lighter, StartupAdvice.CanDisable),
        ["TelegramMessengerLLP.TelegramDesktop"] = new("Telegram", Lighter, StartupAdvice.CanDisable),
        ["AppUp.IntelGraphicsExperience"] = new("Centro de comandos de gráficos Intel", "El panel de ajustes de la gráfica Intel; la gráfica funciona igual sin él.", StartupAdvice.CanDisable),
        ["NVIDIACorp.NVIDIAControlPanel"] = new("Panel de control de NVIDIA", "El panel de ajustes de la gráfica NVIDIA; la gráfica funciona igual sin él.", StartupAdvice.CanDisable),
        ["RealtekSemiconductorCorp.RealtekAudioControl"] = new("Realtek Audio Console", "El panel de ajustes del audio Realtek.", StartupAdvice.None),
    };

    private static readonly StartupInfo Driver = new(null,
        "Lo instaló un driver del equipo (sonido, touchpad, teclas especiales…): mejor no tocarlo.", StartupAdvice.Keep);

    public static StartupInfo? Find(StartupEntry entry)
    {
        if (entry.Source == StartupSource.Package)
        {
            return ByPackage.TryGetValue(entry.Command.Split('_')[0], out var package) ? package : null;
        }
        if (entry.File is { } file && ByFile.TryGetValue(Path.GetFileName(file), out var known)) return known;
        foreach (var (prefix, info) in ByEntryName)
        {
            if (entry.EntryName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return info;
        }
        return entry.File?.Contains(@"\DriverStore\", StringComparison.OrdinalIgnoreCase) == true ? Driver : null;
    }
}
