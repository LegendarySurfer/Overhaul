namespace Overhaul;

/// <summary>Una sección del menú lateral.</summary>
public record Section(string Title, string Description, string Glyph, IReadOnlyList<string> Features)
{
    /// <summary>Qué deja de funcionar sin internet (se avisa arriba de la sección), o null si no necesita internet.</summary>
    public string? OfflineNote { get; init; }
}

/// <summary>La página de inicio (tiene su propia vista).</summary>
public sealed record HomeSection(string Title, string Description, string Glyph)
    : Section(Title, Description, Glyph, []);

/// <summary>La sección Preparar USB (tiene su propia vista: Ventoy y discos USB).</summary>
public sealed record PrepareUsbSection(string Title, string Description, string Glyph, IReadOnlyList<string> Features)
    : Section(Title, Description, Glyph, Features);

/// <summary>La sección Apps (tiene su propia vista: catálogo de Ninite, ArtCraft, GitHub, winget y la web de cada fabricante).</summary>
public sealed record AppsSection(string Title, string Description, string Glyph, IReadOnlyList<string> Features)
    : Section(Title, Description, Glyph, Features);

/// <summary>La sección Equipo (tiene su propia vista: estado del equipo e historial).</summary>
public sealed record EquipmentSection(string Title, string Description, string Glyph, IReadOnlyList<string> Features)
    : Section(Title, Description, Glyph, Features);

/// <summary>La sección Actualizar (tiene su propia vista: Windows Update).</summary>
public sealed record UpdateSection(string Title, string Description, string Glyph, IReadOnlyList<string> Features)
    : Section(Title, Description, Glyph, Features);

/// <summary>La sección Red e IoT (tiene su propia vista: escáner de red y placas USB).</summary>
public sealed record NetworkSection(string Title, string Description, string Glyph, IReadOnlyList<string> Features)
    : Section(Title, Description, Glyph, Features);

/// <summary>La sección Ebook (tiene su propia vista: lector conectado, su biblioteca y añadir libros).</summary>
public sealed record EbookSection(string Title, string Description, string Glyph, IReadOnlyList<string> Features)
    : Section(Title, Description, Glyph, Features);

/// <summary>La página de ajustes (tiene su propia vista).</summary>
public sealed record SettingsSection(string Title, string Description, string Glyph)
    : Section(Title, Description, Glyph, []);

public static class Sections
{
    // Iconos: códigos de Segoe Fluent Icons / Segoe MDL2 Assets.
    public static HomeSection Home { get; } = new(
        "Inicio",
        "Deja a punto este equipo desde el USB: aplicaciones, actualizaciones, copias de seguridad y mantenimiento.",
        "");

    public static IReadOnlyList<Section> Tools { get; } =
    [
        new PrepareUsbSection("Preparar USB",
            "Instala o actualiza Ventoy, prepara las carpetas del USB y descarga las ISO de Windows y Linux.",
            "",
            ["Instalar o actualizar Ventoy", "Crear las carpetas para las ISOs de Windows y Linux", "Copiar Overhaul al USB",
             "Descargar ISOs sin formatear el USB"])
        {
            OfflineNote = "Sin internet no se pueden descargar Ventoy ni las ISO. Preparar un USB con el Ventoy ya descargado sí funciona.",
        },
        new EquipmentSection("Equipo",
            "Estado del equipo, su evolución entre chequeos, la ficha completa del hardware y la licencia de Windows.",
            "",
            ["Ficha de hardware y licencia de Windows", "Salud de los discos", "Informe de batería", "Dispositivos sin driver"]),
        new AppsSection("Apps",
            "Elige las aplicaciones que quieres (de Ninite, ArtCraft, GitHub, winget o la web de su fabricante) y se instalan en el equipo.",
            "",
            ["Apps por categorías", "Herramientas de drivers y hardware para este equipo", "Instalación de las seleccionadas", "Apps ya instaladas marcadas"])
        {
            OfflineNote = "Sin internet no se pueden instalar aplicaciones: se descargan de su web oficial al instalarlas.",
        },
        new UpdateSection("Actualizar",
            "Windows Update, las aplicaciones y los drivers del equipo.",
            "",
            ["Windows Update", "Actualizar aplicaciones con winget", "Actualizar aplicaciones de la Microsoft Store", "Drivers del equipo"])
        {
            OfflineNote = "Sin internet no se pueden buscar ni instalar actualizaciones de Windows, de las aplicaciones ni de los drivers.",
        },
        new("Backup",
            "Copia y restauración de los datos del usuario.",
            "",
            ["Carpetas del usuario", "Lista de aplicaciones instaladas", "Perfiles Wi-Fi", "Clave OEM de Windows", "Marcadores de los navegadores"]),
        new("Mantenimiento",
            "Limpieza, reparación y revisión del sistema.",
            "",
            ["Limpieza de temporales", "SFC y DISM", "Comprobar disco (chkdsk)", "Análisis con Microsoft Defender", "Programas de inicio", "Reseteo de red"]),
        new NetworkSection("Red e IoT",
            "Encuentra los aparatos de tu red (ordenadores, móviles, cámaras, placas ESP32…) y habla con las placas conectadas por USB.",
            "",
            ["Escáner de red", "Nombre y fabricante de cada aparato", "Servicios y acceso a su web", "Placas USB y monitor serie"]),
        new EbookSection("Ebook",
            "Tu lector de libros: ve sus libros con portada y añade nuevos, convertidos al formato que mejor lee (Kindle, Kobo, PocketBook, Tolino…).",
            "",
            ["Detecta Kindle (también los de 2024 en adelante), Kobo, PocketBook y Tolino", "Biblioteca del lector con portadas, búsqueda y borrado",
             "Conversión de EPUB, Word, FB2, TXT y HTML a AZW3, EPUB y KEPUB", "Arreglo de las portadas que el Kindle no enseña"]),
    ];

    public static SettingsSection Settings { get; } = new(
        "Ajustes",
        "Configuración y diagnóstico de Overhaul.",
        "");

    public static IReadOnlyList<Section> All { get; } = [Home, .. Tools, Settings];

    public static EquipmentSection Equipment => Tools.OfType<EquipmentSection>().First();

    public static PrepareUsbSection PrepareUsb => Tools.OfType<PrepareUsbSection>().First();
}
