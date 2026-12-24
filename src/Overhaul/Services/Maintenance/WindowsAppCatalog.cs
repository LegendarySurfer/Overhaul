namespace Overhaul.Services.Maintenance;

/// <summary>Qué más hay que hacer al quitar una app para que Windows no la vuelva a instalar o no deje avisos.</summary>
public enum WindowsAppCleanup
{
    None,

    /// <summary>Windows Update instala el nuevo Outlook por su cuenta (tarea «OutlookUpdate» del orquestador).</summary>
    OutlookUpdate,

    /// <summary>Lo mismo con Dev Home («DevHomeUpdate»).</summary>
    DevHomeUpdate,

    /// <summary>Sin la Game Bar, los juegos y Win+G piden «una aplicación para abrir este vínculo ms-gamingoverlay».</summary>
    GameBar,
}

/// <summary>
/// Una app que trae Windows (o que Windows instala por su cuenta para anunciarla) y que se puede quitar: su nombre, para
/// qué sirve, si se recomienda quitarla y los paquetes que la forman, por su nombre («Microsoft.BingNews») o por el
/// principio del nombre («king.com.*», todos los juegos de King). Con el principio del nombre, cada juego que haya en el
/// equipo sale aparte, con su nombre y EachDescription, para poder dejar alguno (uno comprado, por ejemplo).
/// </summary>
public sealed record WindowsApp(string Id, string Name, string Description, bool Recommended, string[] Packages,
    WindowsAppCleanup Cleanup = WindowsAppCleanup.None, string? EachDescription = null)
{
    public bool ByPrefix => Packages.Any(pattern => pattern.EndsWith(".*", StringComparison.Ordinal));

    public bool Matches(string packageName) => Packages.Any(pattern => pattern.EndsWith(".*", StringComparison.Ordinal)
        ? packageName.StartsWith(pattern[..^1], StringComparison.OrdinalIgnoreCase)
        : packageName.Equals(pattern, StringComparison.OrdinalIgnoreCase));
}

public sealed record WindowsAppCategory(string Name, string Description, IReadOnlyList<WindowsApp> Apps);

/// <summary>
/// Las apps de serie de Windows 10 y 11 que se pueden quitar sin estropear nada. No están las que Windows necesita (la
/// Store, el Instalador de aplicaciones, Seguridad de Windows, las extensiones de vídeo e imagen…) ni las que casi todo
/// el mundo usa (Fotos, Calculadora, Bloc de notas, Paint, Recortes, Cámara, Reproductor multimedia, Terminal…).
/// </summary>
public static class WindowsAppCatalog
{
    public static IReadOnlyList<WindowsAppCategory> Categories { get; } =
    [
        new("Retiradas por Microsoft",
            "Ya no funcionan o Microsoft ha dejado de mantenerlas: no se pierde nada al quitarlas.",
            [
                new("correo", "Correo y Calendario", "Dejaron de enviar y recibir correo a finales de 2024; las sustituye el nuevo Outlook.", true,
                    ["microsoft.windowscommunicationsapps"]),
                new("skype", "Skype", "Microsoft cerró Skype en mayo de 2025.", true, ["Microsoft.SkypeApp"]),
                new("chat-teams", "Chat de Teams", "La versión personal de Teams que traía Windows 11, ya retirada. No es el Teams del trabajo o las clases.", true,
                    ["MicrosoftTeams"]),
                new("cortana", "Cortana", "Microsoft la retiró en 2023.", true, ["Microsoft.549981C3F5F10"]),
                new("contactos", "Contactos", "Se retiró junto con Correo y Calendario.", true, ["Microsoft.People"]),
                new("onenote-10", "OneNote para Windows 10", "Sin soporte desde octubre de 2025. Las notas siguen en OneDrive y se abren con el OneNote de Microsoft 365.", true,
                    ["Microsoft.Office.OneNote"]),
                new("paint-3d", "Paint 3D", "Retirado en 2024. El Paint de siempre no se toca.", true, ["Microsoft.MSPaint"]),
                new("dev-home", "Dev Home", "Herramienta para programadores que Microsoft retiró en 2025.", true, ["Microsoft.Windows.DevHome"],
                    WindowsAppCleanup.DevHomeUpdate),
                new("realidad-mixta", "Portal de realidad mixta", "Para las gafas de realidad mixta de Windows, que Microsoft ya no mantiene.", true,
                    ["Microsoft.MixedReality.Portal"]),
                new("windows-10", "Mensajes, Planes móviles, Wallet y Print 3D", "Apps antiguas de Windows 10 que ya no sirven.", true,
                    ["Microsoft.Messaging", "Microsoft.OneConnect", "Microsoft.Wallet", "Microsoft.Print3D"]),
            ]),

        new("Juegos y apps de otras empresas",
            "Windows las instala por su cuenta para anunciarlas. Si alguna la instalaste tú y la usas, desmárcala.",
            [
                new("king", "Candy Crush y otros juegos de King", "Candy Crush Saga, Candy Crush Soda Saga, Bubble Witch…", true, ["king.com.*"],
                    EachDescription: "Juego de King que Windows instala para anunciarlo."),
                new("juegos", "Otros juegos de prueba", "Asphalt, March of Empires, Disney Magic Kingdoms, Hidden City, FarmVille…", true,
                    ["A278AB0D.*", "GAMELOFTSA.*", "828B5831.*", "flaregamesGmbH.*", "Playtika.*", "ZyngaInc.*"],
                    EachDescription: "Juego que Windows instala para anunciarlo."),
                new("streaming", "Netflix, Prime Video y Disney+", "Si tienes cuenta, se ven igual en el navegador.", true,
                    ["4DF9E0F8.Netflix", "AmazonVideo.PrimeVideo", "Disney.37853FC22B2CE"]),
                new("redes", "Instagram, Facebook, Messenger y TikTok", "Se usan igual en el navegador o en el móvil.", true,
                    ["Facebook.InstagramBeta", "Facebook.Instagram", "Facebook.Facebook", "FACEBOOK.317180B0BB486", "BytedancePte.Ltd.TikTok"]),
                new("linkedin", "LinkedIn", "Se usa igual en el navegador.", true, ["7EE7776C.LinkedInforWindows"]),
                new("otras", "Otras apps de prueba", "Duolingo, PicsArt, Photoshop Express, Shazam, Booking.com, Twitter…", true,
                    ["D5EA27B7.Duolingo-LearnLanguagesforFree", "2FE3CB00.PicsArt-PhotoStudio", "AdobeSystemsIncorporated.AdobePhotoshopExpress",
                     "ShazamEntertainmentLtd.Shazam", "PricelinePartnerNetwork.Booking.comBigsavingsonhot", "9E2F88E3.Twitter",
                     "Flipboard.Flipboard", "PandoraMediaInc.29680B314EFC2", "Fitbit.FitbitCoach", "46928bounde.EclipseManager",
                     "ActiproSoftwareLLC.562882FEEB491"]),
                new("spotify", "Spotify", "Si la usas, déjala: al quitarla se borra la música descargada.", false, ["SpotifyAB.SpotifyMusic"]),
                new("whatsapp", "WhatsApp", "Al quitarla se cierra la sesión y se borran los chats guardados en este equipo.", false,
                    ["5319275A.WhatsAppDesktop"]),
            ]),

        new("Apps de Microsoft",
            "Vienen con Windows. Las recomendadas casi nadie las usa; las demás, quítalas solo si no te sirven.",
            [
                new("clipchamp", "Clipchamp", "Editor de vídeo en línea de Microsoft.", true, ["Clipchamp.Clipchamp"]),
                new("noticias", "Microsoft Noticias", "Noticias de MSN.", true, ["Microsoft.BingNews", "Microsoft.News"]),
                new("tiempo", "El Tiempo", "El tiempo de MSN. El de la barra de tareas es de los widgets y no se toca.", true, ["Microsoft.BingWeather"]),
                new("msn", "Deportes, Dinero y otras de MSN", "Apps de MSN con noticias de deportes, bolsa, viajes y recetas.", true,
                    ["Microsoft.BingSports", "Microsoft.BingFinance", "Microsoft.BingTravel", "Microsoft.BingFoodAndDrink", "Microsoft.BingHealthAndFitness"]),
                new("bing", "Búsqueda de Bing", "App de búsqueda de Bing. La búsqueda de Windows sigue funcionando.", true, ["Microsoft.BingSearch"]),
                new("sugerencias", "Sugerencias", "Consejos y anuncios de Windows (en Windows 10, «Introducción»).", true, ["Microsoft.Getstarted"]),
                new("office", "Microsoft 365 Copilot (Office)", "Un acceso a Office en la web con anuncios de la suscripción. No quita Word ni Excel.", true,
                    ["Microsoft.MicrosoftOfficeHub"]),
                new("opiniones", "Centro de opiniones", "Para enviar comentarios a Microsoft.", true, ["Microsoft.WindowsFeedbackHub"]),
                new("mapas", "Mapas", "Mapas de Bing. Se ven igual en el navegador.", true, ["Microsoft.WindowsMaps"]),
                new("power-automate", "Power Automate", "Automatiza tareas repetitivas; casi nadie la usa en casa.", true, ["Microsoft.PowerAutomateDesktop"]),
                new("visor-3d", "Visor 3D", "Abre modelos en 3D.", true, ["Microsoft.Microsoft3DViewer"]),
                new("sway", "Sway", "Presentaciones en la web de Microsoft.", true, ["Microsoft.Office.Sway"]),
                new("velocidad", "Network Speed Test", "Mide la velocidad de internet; se hace igual en el navegador.", true, ["Microsoft.NetworkSpeedTest"]),
                new("copilot", "Copilot", "El asistente de inteligencia artificial de Microsoft.", false, ["Microsoft.Copilot"]),
                new("outlook", "Outlook (nuevo)", "El correo nuevo de Microsoft. Windows lo instala solo; al quitarlo deja de hacerlo.", false,
                    ["Microsoft.OutlookForWindows"], WindowsAppCleanup.OutlookUpdate),
                new("teams", "Microsoft Teams", "Si la usas para el trabajo o las clases, déjala.", false, ["MSTeams"]),
                new("enlace-movil", "Enlace Móvil", "Muestra en el ordenador los mensajes, las fotos y las llamadas del móvil.", false, ["Microsoft.YourPhone"]),
                new("to-do", "Microsoft To Do", "Lista de tareas.", false, ["Microsoft.Todos"]),
                new("sticky-notes", "Sticky Notes", "Notas rápidas en el escritorio.", false, ["Microsoft.MicrosoftStickyNotes"]),
                new("journal", "Journal y Whiteboard", "Notas a mano y pizarra para dibujar con lápiz.", false, ["Microsoft.MicrosoftJournal", "Microsoft.Whiteboard"]),
                new("peliculas", "Películas y TV", "Reproductor de vídeo. En Windows 10 es el que abre los vídeos; en Windows 11, el Reproductor multimedia.", false,
                    ["Microsoft.ZuneVideo"]),
                new("family", "Microsoft Family", "Control parental. Si lo usas con los niños, déjala.", false, ["MicrosoftCorporationII.MicrosoftFamily"]),
                new("widgets", "Widgets", "El panel del tiempo y las noticias de la barra de tareas.", false, ["MicrosoftWindows.Client.WebExperience"]),
                new("asistencia", "Asistencia rápida", "Para que alguien te ayude conectándose a tu equipo.", false, ["MicrosoftCorporationII.QuickAssist"]),
                new("ayuda", "Obtener ayuda", "Windows 11 la usa para los solucionadores de problemas: mejor dejarla.", false, ["Microsoft.GetHelp"]),
            ]),

        new("Xbox y juegos",
            "Quítalas si no juegas en este ordenador.",
            [
                new("xbox", "Xbox", "La app de Xbox, para Game Pass y la tienda de juegos de Xbox. Si juegas con Game Pass, déjala.", true,
                    ["Microsoft.GamingApp", "Microsoft.XboxApp"]),
                new("xbox-cuenta", "Inicio de sesión de Xbox", "Lo que usan los juegos, la Game Bar y el Solitario para entrar con tu cuenta de Microsoft. Quítalo solo si no juegas en este ordenador.", false,
                    ["Microsoft.Xbox.TCUI", "Microsoft.XboxIdentityProvider"]),
                new("game-assist", "Game Assist", "Un navegador de Edge para usar dentro de los juegos.", true, ["Microsoft.Edge.GameAssist"]),
                new("game-bar", "Xbox Game Bar", "Graba la pantalla (Win+Alt+R) y muestra los FPS en los juegos.", false, ["Microsoft.XboxGamingOverlay", "Microsoft.XboxGameOverlay", "Microsoft.XboxSpeechToTextOverlay"],
                    WindowsAppCleanup.GameBar),
                new("solitario", "Microsoft Solitaire Collection", "Solitario, Spider, FreeCell… con anuncios.", false, ["Microsoft.MicrosoftSolitaireCollection"]),
            ]),
    ];

    public static IEnumerable<WindowsApp> All => Categories.SelectMany(c => c.Apps);

    /// <summary>La app de la lista a la que pertenece un paquete, o null si no es de ninguna.</summary>
    public static WindowsApp? Find(string packageName) => All.FirstOrDefault(app => app.Matches(packageName));
}
