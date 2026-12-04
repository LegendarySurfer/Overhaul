using System.Net;
using System.Text.RegularExpressions;

namespace Overhaul.Services.Apps;

public enum AppSource { Ninite, ArtCraft, GitHub }

/// <summary>Una app que se puede instalar.</summary>
/// <param name="Key">Nombre de la app en Ninite (chrome, 7zip…), repositorio de ArtCraft (photocraft…) o repositorio
/// de GitHub con su dueño (hydralauncher/hydra).</param>
/// <param name="Detect">Cómo reconocerla en la lista de programas instalados de Windows.</param>
/// <param name="Status">Estado de desarrollo ("Alfa", "En desarrollo"…); vacío si es una versión completa.</param>
/// <param name="IconUrl">Logo oficial de la app (vacío si no se conoce).</param>
public sealed record CatalogApp(
    string Id,
    AppSource Source,
    string Key,
    string Name,
    string Category,
    string Description,
    Regex Detect,
    string Status,
    string Version,
    string IconUrl)
{
    /// <summary>De dónde sale: Ninite, ArtCraft o GitHub.</summary>
    public string SourceName => Source.ToString();
}

public sealed record CatalogCategory(string Id, string Name, IReadOnlyList<CatalogApp> Apps);

/// <summary>
/// Catálogo de la sección Apps: una selección de las apps más útiles de Ninite, todas las de ArtCraft y unas pocas que
/// solo se publican en GitHub, por categorías.
/// Al cargarse consulta ninite.com (para ocultar las que ya no ofrezca y saber su versión) y getartcraft.com/apps
/// (para saber el estado de cada app: cuando una deja de estar en alfa o en desarrollo, deja de mostrarse).
/// </summary>
public static partial class AppCatalog
{
    private const string Other = "otras";

    // Orden de las categorías: lo básico primero.
    private static readonly (string Id, string Name)[] Categories =
    [
        ("navegadores", "Navegadores"),
        ("mensajeria", "Mensajería y videollamadas"),
        ("multimedia", "Música, vídeo y audio"),
        ("imagen", "Imagen y diseño"),
        ("documentos", "Documentos y oficina"),
        ("utilidades", "Utilidades"),
        ("compresion", "Compresión"),
        ("seguridad", "Seguridad y contraseñas"),
        ("nube", "Nube y descargas"),
        ("juegos", "Juegos"),
        ("ia", "Inteligencia artificial"),
        ("desarrollo", "Desarrollo"),
        ("iot", "Electrónica e IoT"),
        ("componentes", "Componentes de Windows"),
        (Other, "Otras"),
    ];

    // Selección de Ninite: nombre en Ninite, nombre visible, categoría y cómo se llama una vez instalada.
    private static readonly (string Slug, string Name, string Category, string Detect)[] NiniteApps =
    [
        ("chrome", "Chrome", "navegadores", @"^Google Chrome\b"),
        ("firefox", "Firefox", "navegadores", @"^Mozilla Firefox\b"),
        ("brave", "Brave", "navegadores", @"^Brave\b"),
        ("operaChromium", "Opera", "navegadores", @"^Opera(?! GX)\b"),

        ("whatsapp", "WhatsApp", "mensajeria", @"^WhatsApp\b"),
        ("discord", "Discord", "mensajeria", @"^Discord\b"),
        ("telegram", "Telegram", "mensajeria", @"^Telegram Desktop\b"),
        ("zoom", "Zoom", "mensajeria", @"^Zoom\b"),
        ("teams", "Teams", "mensajeria", @"^Microsoft Teams\b"),
        ("thunderbird", "Thunderbird", "mensajeria", @"^Mozilla Thunderbird\b"),

        ("vlc", "VLC", "multimedia", @"^VLC media player\b"),
        ("spotify", "Spotify", "multimedia", @"^Spotify\b"),
        ("audacity", "Audacity", "multimedia", @"^Audacity\b"),
        ("obsstudio", "OBS Studio", "multimedia", @"^OBS Studio\b"),
        ("handbrake", "HandBrake", "multimedia", @"^HandBrake\b"),

        ("paint.net", "Paint.NET", "imagen", @"^paint\.net\b"),
        ("gimp", "GIMP", "imagen", @"^GIMP\b"),
        ("krita", "Krita", "imagen", @"^Krita\b"),
        ("inkscape", "Inkscape", "imagen", @"^Inkscape\b"),
        ("blender", "Blender", "imagen", @"^Blender\b"),

        ("libreoffice", "LibreOffice", "documentos", @"^LibreOffice\b"),
        ("sumatrapdf", "SumatraPDF", "documentos", @"^SumatraPDF\b"),
        ("foxit", "Foxit PDF Reader", "documentos", @"^Foxit PDF Reader\b"),
        ("pdf24creator", "PDF24 Creator", "documentos", @"^PDF24 Creator\b"),

        ("powertoys", "PowerToys", "utilidades", @"^PowerToys\b"),
        ("everything", "Everything", "utilidades", @"^Everything\b"),
        ("wiztree", "WizTree", "utilidades", @"^WizTree\b"),
        ("revo", "Revo Uninstaller", "utilidades", @"^Revo Uninstaller\b"),
        ("anydesk", "AnyDesk", "utilidades", @"^AnyDesk\b"),
        ("teamviewer15", "TeamViewer", "utilidades", @"^TeamViewer\b"),

        ("7zip", "7-Zip", "compresion", @"^7-Zip\b"),
        ("winrar", "WinRAR", "compresion", @"^WinRAR\b"),

        ("malwarebytes", "Malwarebytes", "seguridad", @"^Malwarebytes\b"),
        ("bitwarden", "Bitwarden", "seguridad", @"^Bitwarden\b"),
        ("keepassxc", "KeePassXC", "seguridad", @"^KeePassXC\b"),

        ("googledrivefordesktop", "Google Drive", "nube", @"^Google Drive\b"),
        ("dropbox", "Dropbox", "nube", @"^Dropbox\b"),
        ("qbittorrent", "qBittorrent", "nube", @"^qBittorrent\b"),

        ("steam", "Steam", "juegos", @"^Steam\b"),
        ("epic", "Epic Games Launcher", "juegos", @"^Epic Games Launcher\b"),

        ("chatgpt", "ChatGPT", "ia", @"^ChatGPT\b"),
        ("claude", "Claude", "ia", @"^Claude\b"),

        ("vscode", "Visual Studio Code", "desarrollo", @"^Microsoft Visual Studio Code\b"),
        ("notepadplusplus", "Notepad++", "desarrollo", @"^Notepad\+\+"),
        ("git", "Git", "desarrollo", @"^Git\b(?!Hub)"),
        ("pythonx3", "Python 3", "desarrollo", @"^Python 3\.\d+.*\(64-bit\)"),
        ("filezilla", "FileZilla", "desarrollo", @"^FileZilla\b"),

        ("arduinoide2", "Arduino IDE 2", "iot", @"^Arduino IDE\b"),
        ("advancedipscanner", "Advanced IP Scanner", "iot", @"^Advanced IP Scanner\b"),
        ("wireshark", "Wireshark", "iot", @"^Wireshark\b"),

        ("vcredistx15", "Visual C++ 2015-2022 (64 bits)", "componentes", @"^Microsoft Visual C\+\+ 2015-20\d\d .*\(x64\)"),
        ("vcredist15", "Visual C++ 2015-2022 (32 bits)", "componentes", @"^Microsoft Visual C\+\+ 2015-20\d\d .*\(x86\)"),
        (".netx8", ".NET Desktop Runtime 8", "componentes", @"^Microsoft Windows Desktop Runtime - 8\..*\(x64\)"),
        (".netx10", ".NET Desktop Runtime 10", "componentes", @"^Microsoft Windows Desktop Runtime - 10\..*\(x64\)"),
        ("adoptjavax21", "Java 21", "componentes", @"^Eclipse Temurin JRE .*21\..*\(x64\)"),
    ];

    // Descripción de las apps de Ninite menos conocidas: sale al pasar el ratón y el buscador también la tiene en cuenta.
    private static readonly Dictionary<string, string> NiniteDescriptions = new()
    {
        ["arduinoide2"] = "Programa placas Arduino, ESP32 y compatibles.",
        ["advancedipscanner"] = "Encuentra los aparatos de tu red (sensores, cámaras, placas ESP32…) con su IP y su fabricante.",
        ["wireshark"] = "Muestra el tráfico de red para ver qué datos envía cada aparato. Para capturar necesita Npcap, que se instala aparte.",
    };

    // Apps que no están en Ninite y se instalan con el instalador oficial de su página de GitHub. Todas están hechas con
    // electron-builder, que en cada versión publica un latest.yml con el nombre del instalador y su huella.
    // Repositorio, nombre visible, categoría, descripción, cómo se llama una vez instalada y logo.
    private static readonly (string Repo, string Name, string Category, string Description, string Detect, string IconUrl)[] GitHubApps =
    [
        ("hydralauncher/hydra", "Hydra Launcher", "juegos",
            "Lanzador de videojuegos de código abierto: reúne tus juegos en una biblioteca, con logros y tiempo de juego.",
            @"^Hydra(?: \d[\d.]*)?$", "https://raw.githubusercontent.com/hydralauncher/hydra/main/build/icon.png"),
    ];

    // Apps de ArtCraft (repositorio en github.com/storytold), con el estado conocido por si su web no se puede leer.
    private static readonly (string Repo, string Name, string Category, string Description, string KnownStatus)[] ArtCraftApps =
    [
        ("artcraft", "ArtCraft Studio", "ia", "Estudio de imagen y vídeo con IA.", ""),
        ("photocraft", "PhotoCraft", "imagen", "Editor de imágenes, alternativa a Photoshop.", "Early alpha"),
        ("vectorcraft", "VectorCraft", "imagen", "Ilustración vectorial, alternativa a Illustrator.", "In development"),
        ("lightcraft", "LightCraft", "imagen", "Biblioteca de fotos y revelado RAW, alternativa a Lightroom.", "In development"),
        ("figcraft", "FigCraft", "imagen", "Diseño de interfaces, alternativa a Figma.", "Early alpha"),
        ("texturecraft", "TextureCraft", "imagen", "Pintura de texturas 3D.", "In development"),
        ("materialcraft", "MaterialCraft", "imagen", "Materiales procedurales para 3D.", "In development"),
        ("cadcraft", "CADCraft", "imagen", "CAD y dibujo técnico.", "In development"),
        ("filmcraft", "FilmCraft", "multimedia", "Editor de vídeo, alternativa a Premiere Pro.", "In development"),
        ("effectcraft", "EffectCraft", "multimedia", "Gráficos animados y efectos visuales, alternativa a After Effects.", "In development"),
        ("anicraft", "AniCraft", "multimedia", "Animación vectorial 2D.", "Early alpha"),
        ("soundcraft", "SoundCraft", "multimedia", "Estudio de grabación y edición de audio.", "In development"),
        ("pdfcraft", "PdfCraft", "documentos", "Leer, organizar, unir, dividir y proteger PDF.", "Early alpha"),
        ("wordcraft", "WordCraft", "documentos", "Procesador de textos.", "In development"),
        ("gridcraft", "GridCraft", "documentos", "Hojas de cálculo.", "In development"),
        ("deckcraft", "DeckCraft", "documentos", "Presentaciones.", "In development"),
        ("designcraft", "DesignCraft", "documentos", "Maquetación y publicación, alternativa a InDesign.", "In development"),
        ("craft-anything", "Craft Anything", "desarrollo", "Explorar y crear software.", "Early alpha"),
    ];

    public static async Task<IReadOnlyList<CatalogCategory>> LoadAsync(CancellationToken token)
    {
        var niniteTask = LoadNiniteVersionsAsync(token);
        var artcraftTask = LoadArtCraftPageAsync(token);
        var ninite = await niniteTask;
        var artcraft = await artcraftTask;

        var apps = new List<CatalogApp>();
        foreach (var app in NiniteApps)
        {
            if (ninite is not null && !ninite.ContainsKey(app.Slug))
            {
                Log.Debug($"Ninite ya no ofrece «{app.Name}» ({app.Slug}): no se muestra.");
                continue;
            }
            var info = ninite?.GetValueOrDefault(app.Slug);
            apps.Add(new CatalogApp($"ninite:{app.Slug}", AppSource.Ninite, app.Slug, app.Name, app.Category,
                NiniteDescriptions.GetValueOrDefault(app.Slug, ""),
                Pattern(app.Detect), "", info?.Version ?? "", info?.IconUrl ?? ""));
        }

        foreach (var app in GitHubApps)
        {
            apps.Add(new CatalogApp($"github:{app.Repo}", AppSource.GitHub, app.Repo, app.Name, app.Category, app.Description,
                Pattern(app.Detect), "", "", app.IconUrl));
        }

        foreach (var app in ArtCraftApps)
        {
            // Si la web se ha leído bien, manda lo que diga; si no, el último estado conocido.
            var status = artcraft is null || !artcraft.Statuses.ContainsKey(app.Repo)
                ? app.KnownStatus
                : artcraft.Statuses[app.Repo];
            apps.Add(new CatalogApp($"artcraft:{app.Repo}", AppSource.ArtCraft, app.Repo, app.Name, app.Category, app.Description,
                Pattern($@"^{Regex.Escape(app.Name.Replace(" Studio", ""))}\b(?! Launcher)"), TranslateStatus(status), "",
                ArtCraftIcon(app.Repo)));
        }

        // Apps nuevas de ArtCraft que aún no conoce Overhaul: aparecen solas, en "Otras".
        foreach (var (repo, name) in artcraft?.Names ?? [])
        {
            if (ArtCraftApps.Any(a => a.Repo == repo)) continue;
            apps.Add(new CatalogApp($"artcraft:{repo}", AppSource.ArtCraft, repo, name, Other, "Nueva app de ArtCraft.",
                Pattern($@"^{Regex.Escape(name)}\b"), TranslateStatus(artcraft!.Statuses.GetValueOrDefault(repo, "")), "",
                ArtCraftIcon(repo)));
        }

        return Categories
            .Select(c => new CatalogCategory(c.Id, c.Name, apps.Where(a => a.Category == c.Id).ToList()))
            .Where(c => c.Apps.Count > 0)
            .ToList();
    }

    /// <summary>Logo de una app de ArtCraft: el de su web o, para ArtCraft Studio (que solo lo tiene en SVG), el PNG de su repositorio.</summary>
    private static string ArtCraftIcon(string repo) => repo == "artcraft"
        ? "https://raw.githubusercontent.com/storytold/artcraft/main/crates/desktop/artcraft/icons/128x128.png"
        : $"https://getartcraft.com/images/apps/{repo}/icon.webp";

    private sealed record NiniteInfo(string Version, string IconUrl);

    /// <summary>Versión y logo de cada app según ninite.com (por su nombre en Ninite), o null si la página no se puede leer.</summary>
    private static async Task<Dictionary<string, NiniteInfo>?> LoadNiniteVersionsAsync(CancellationToken token)
    {
        try
        {
            var html = await Web.GetStringAsync("https://ninite.com/", token);
            var versions = new Dictionary<string, NiniteInfo>(StringComparer.OrdinalIgnoreCase);
            foreach (Match match in NiniteApp().Matches(html))
            {
                var title = WebUtility.HtmlDecode(match.Groups["title"].Value);
                // Algunas traen una nota al final que se quita antes de buscar la versión:
                // «Network Protocol Analyzer 4.6.10 (32-bit machines get 3.6.24)».
                var version = TrailingVersion().Match(TrailingNote().Replace(title, "")) is { Success: true } v ? v.Value.Trim() : "";
                var icon = match.Groups["icon"].Success ? new Uri(new Uri("https://ninite.com/"), match.Groups["icon"].Value).AbsoluteUri : "";
                versions[match.Groups["slug"].Value] = new NiniteInfo(version, icon);
            }
            if (versions.Count > 0) return versions;
            Log.Warning("No se ha reconocido el catálogo de ninite.com: se muestran todas las apps de la selección.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !token.IsCancellationRequested)
        {
            Log.Warning($"No se ha podido consultar ninite.com: {ex.Message}");
        }
        return null;
    }

    private sealed record ArtCraftPage(Dictionary<string, string> Statuses, List<(string Repo, string Name)> Names);

    /// <summary>Estado de cada app según getartcraft.com/apps (vacío = versión completa), o null si no se puede leer.</summary>
    private static async Task<ArtCraftPage?> LoadArtCraftPageAsync(CancellationToken token)
    {
        try
        {
            var html = await Web.GetStringAsync("https://getartcraft.com/apps", token);
            var cards = ArtCraftCard().Matches(html);
            var statuses = new Dictionary<string, string>();
            var names = new List<(string, string)>();
            for (var i = 0; i < cards.Count; i++)
            {
                var repo = cards[i].Groups["slug"].Value;
                var end = i + 1 < cards.Count ? cards[i + 1].Index : html.Length;
                var card = html[cards[i].Index..end];
                var label = StatusLabel().Match(card);
                if (label.Success) statuses[repo] = label.Groups[1].Value;
                else statuses.TryAdd(repo, "");
                if (CardName().Match(card) is { Success: true } name && !names.Any(n => n.Item1 == repo))
                {
                    names.Add((repo, WebUtility.HtmlDecode(name.Groups[1].Value.Trim())));
                }
            }
            // Si no aparece ni una etiqueta, la página habrá cambiado: mejor el último estado conocido que decir que todo está terminado.
            if (statuses.Count > 0 && statuses.Values.Any(s => s.Length > 0)) return new ArtCraftPage(statuses, names);
            Log.Warning("No se ha reconocido el estado de las apps en getartcraft.com: se usa el último conocido.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !token.IsCancellationRequested)
        {
            Log.Warning($"No se ha podido consultar getartcraft.com: {ex.Message}");
        }
        return null;
    }

    private static string TranslateStatus(string label) => label.Trim().ToLowerInvariant() switch
    {
        "" => "",
        "early alpha" or "alpha" => "Alfa",
        "beta" => "Beta",
        "in development" => "En desarrollo",
        "preview" => "Vista previa",
        "experimental" => "Experimental",
        "coming soon" => "Próximamente",
        "release candidate" => "Casi terminada",
        _ => label.Trim(),
    };

    private static Regex Pattern(string pattern) => new(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    [GeneratedRegex("""title="(?<title>[^"]*)"[^>]*>\s*<input[^>]*value="(?<slug>[^"]+)"[^>]*>(?:\s*<img[^>]*src="(?<icon>[^"]+)")?""", RegexOptions.Singleline)]
    private static partial Regex NiniteApp();

    [GeneratedRegex(@"\s\d[\w.\-]*$")]
    private static partial Regex TrailingVersion();

    [GeneratedRegex(@"\s*\([^)]*\)\s*$")]
    private static partial Regex TrailingNote();

    [GeneratedRegex("""data-track-app_name="(?<slug>[a-z0-9-]+)"[^>]*href="/apps/\k<slug>"[^>]*>""")]
    private static partial Regex ArtCraftCard();

    [GeneratedRegex(@">\s*(Early alpha|Alpha|Beta|In development|Preview|Experimental|Coming soon|Release candidate)\s*<", RegexOptions.IgnoreCase)]
    private static partial Regex StatusLabel();

    [GeneratedRegex(@"<span[^>]*>([^<]+)</span>\s*</a>")]
    private static partial Regex CardName();
}
