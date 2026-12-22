namespace Overhaul;

/// <summary>Una sección del menú lateral. Cada una tiene su propia vista (ver las plantillas de MainWindow.xaml).</summary>
public abstract record Section(string Title, string Description, string Glyph)
{
    /// <summary>Qué deja de funcionar sin internet (se avisa arriba de la sección), o null si no necesita internet.</summary>
    public string? OfflineNote { get; init; }
}

/// <summary>La página de inicio (tiene su propia vista).</summary>
public sealed record HomeSection(string Title, string Description, string Glyph)
    : Section(Title, Description, Glyph);

/// <summary>La sección Apps (tiene su propia vista: catálogo de Ninite, ArtCraft, GitHub, winget y la web de cada fabricante).</summary>
public sealed record AppsSection(string Title, string Description, string Glyph)
    : Section(Title, Description, Glyph);

/// <summary>La sección Equipo (tiene su propia vista: estado del equipo e historial).</summary>
public sealed record EquipmentSection(string Title, string Description, string Glyph)
    : Section(Title, Description, Glyph);

/// <summary>La sección Actualizar (tiene su propia vista: Windows Update).</summary>
public sealed record UpdateSection(string Title, string Description, string Glyph)
    : Section(Title, Description, Glyph);

/// <summary>La sección Red e IoT (tiene su propia vista: escáner de red y placas USB).</summary>
public sealed record NetworkSection(string Title, string Description, string Glyph)
    : Section(Title, Description, Glyph);

/// <summary>La sección Ebook (tiene su propia vista: lector conectado, su biblioteca y añadir libros).</summary>
public sealed record EbookSection(string Title, string Description, string Glyph)
    : Section(Title, Description, Glyph);

/// <summary>La sección Backup (tiene su propia vista: imagen del sistema y clonar un disco en otro).</summary>
public sealed record BackupSection(string Title, string Description, string Glyph)
    : Section(Title, Description, Glyph);

/// <summary>La sección Mantenimiento (tiene su propia vista: quitar las apps de Windows, liberar espacio, programas al iniciar, reparar Windows y reparar los discos).</summary>
public sealed record MaintenanceSection(string Title, string Description, string Glyph)
    : Section(Title, Description, Glyph);

/// <summary>La página de ajustes (tiene su propia vista).</summary>
public sealed record SettingsSection(string Title, string Description, string Glyph)
    : Section(Title, Description, Glyph);

public static class Sections
{
    // Iconos: códigos de Segoe Fluent Icons / Segoe MDL2 Assets.
    // Inicio: la ficha rápida del equipo y la lista de comprobaciones (Services\Checks).
    public static HomeSection Home { get; } = new(
        "Inicio",
        "Deja a punto este equipo desde el USB: aplicaciones, actualizaciones, copias de seguridad y mantenimiento.",
        "");

    public static IReadOnlyList<Section> Tools { get; } =
    [
        new EquipmentSection("Equipo",
            "Estado del equipo, su evolución entre chequeos, la ficha completa del hardware y la licencia de Windows.",
            ""),
        new AppsSection("Apps",
            "Elige las aplicaciones que quieres (de Ninite, ArtCraft, GitHub, winget o la web de su fabricante) y se instalan en el equipo.",
            "")
        {
            OfflineNote = "Sin internet no se pueden instalar aplicaciones: se descargan de su web oficial al instalarlas.",
        },
        new UpdateSection("Actualizar",
            "Windows Update, las aplicaciones y los drivers del equipo.",
            "")
        {
            OfflineNote = "Sin internet no se pueden buscar ni instalar actualizaciones de Windows, de las aplicaciones ni de los drivers.",
        },
        new BackupSection("Backup",
            "Haz una imagen de este Windows para ponerla en otro PC sin sistema, o clona un disco en otro para pasar a uno nuevo sin reinstalar.",
            ""),
        new MaintenanceSection("Mantenimiento",
            "Quita las apps que trae Windows y no usas, libera espacio, elige qué programas se abren al encender el ordenador, repara los archivos dañados de Windows y los errores de los discos.",
            ""),
        new NetworkSection("Red e IoT",
            "Encuentra los aparatos de tu red (ordenadores, móviles, cámaras, placas ESP32…) y habla con las placas conectadas por USB.",
            ""),
        new EbookSection("Ebook",
            "Tu lector de libros: ve sus libros con portada y añade nuevos, convertidos al formato que mejor lee (Kindle, Kobo, PocketBook, Tolino…).",
            ""),
    ];

    public static SettingsSection Settings { get; } = new(
        "Ajustes",
        "Preferencias y actualizaciones de Overhaul, y Preparar USB: Ventoy y las ISO de Windows y Linux.",
        "");

    public static IReadOnlyList<Section> All { get; } = [Home, .. Tools, Settings];

    public static EquipmentSection Equipment => Tools.OfType<EquipmentSection>().First();
}
