namespace Overhaul.Services.Sheet;

/// <summary>Cómo se destaca un dato: normal, bien (verde), atención (ámbar) o mal (rojo).</summary>
public enum SheetTone { Normal, Good, Warning, Bad }

/// <summary>
/// Un dato de la ficha: nombre y valor.
/// El informe guardado está pensado para enseñarlo o enviarlo (por ejemplo, al vender el equipo), así que no lleva
/// datos personales: ni los secretos (claves de Windows, que en pantalla salen ocultos hasta pulsar «Mostrar»)
/// ni los privados (números de serie, MAC, IP, nombre del equipo…). PublicValue, si lo hay, es la versión del
/// valor sin datos personales que se usa en el informe (por ejemplo, una unidad sin su nombre).
/// </summary>
public sealed record SheetField(
    string Name,
    string Value,
    SheetTone Tone = SheetTone.Normal,
    bool IsSecret = false,
    bool IsPrivate = false,
    string? PublicValue = null)
{
    /// <summary>Si se queda fuera del informe; en pantalla lleva un candado.</summary>
    public bool IsHiddenInReport => IsSecret || IsPrivate;

    /// <summary>Lo que se pone en el informe, o null si no se incluye.</summary>
    public string? ReportValue => IsHiddenInReport ? null : PublicValue ?? Value;

    /// <summary>El valor con todo oculto salvo el último bloque, por ejemplo •••••-•••••-•••••-•••••-3V66T.</summary>
    public string MaskedValue
    {
        get
        {
            if (!IsSecret) return Value;
            var visible = Math.Min(5, Value.Length);
            var hidden = Value[..^visible].Select(c => c == '-' ? '-' : '•');
            return new string(hidden.ToArray()) + Value[^visible..];
        }
    }
}

/// <summary>Un bloque de datos dentro de una tarjeta: por ejemplo, un módulo de memoria o un disco.</summary>
public sealed record SheetGroup(string Title, string Subtitle, IReadOnlyList<SheetField> Fields)
{
    public bool HasTitle => Title.Length > 0;
    public bool HasSubtitle => Subtitle.Length > 0;
}

/// <summary>Una tarjeta de la ficha (Procesador, Memoria…), con un titular y una nota opcionales.</summary>
public sealed record SheetSection(
    string Id,
    string Title,
    string Glyph,
    IReadOnlyList<SheetGroup> Groups,
    string Headline = "",
    SheetTone HeadlineTone = SheetTone.Normal,
    string Note = "")
{
    public bool HasHeadline => Headline.Length > 0;
    public bool HasNote => Note.Length > 0;

    /// <summary>Los bloques tal y como se pintan en pantalla: todos con una raya encima salvo el primero.</summary>
    public IReadOnlyList<SheetGroupView> GroupViews => Groups.Select((group, index) => new SheetGroupView(group, index > 0)).ToList();
}

/// <summary>Un bloque en pantalla y si lleva raya separadora encima.</summary>
public sealed record SheetGroupView(SheetGroup Group, bool HasDivider);

/// <summary>
/// La ficha completa del equipo: la licencia de Windows y una tarjeta por componente. MachineId solo sirve para
/// saber en qué carpeta se guarda el informe; no se escribe en él.
/// </summary>
public sealed record MachineSheet(
    string MachineId,
    string ManufacturerModel,
    SheetSection License,
    IReadOnlyList<SheetSection> Sections)
{
    /// <summary>Cuándo se leyó (al terminar de leerla), para la cabecera de la pestaña: «Leída hoy a las 10:32».</summary>
    public DateTime ReadAt { get; init; } = DateTime.Now;

    /// <summary>
    /// Los datos privados y secretos de la ficha (números de serie, MAC, IP, claves, nombre del equipo): el informe
    /// comprueba con ellos que no se le escapa ninguno, ni siquiera dentro de un título o una nota.
    /// </summary>
    public IEnumerable<string> PrivateValues() =>
        Sections.Prepend(License)
            .SelectMany(s => s.Groups)
            .SelectMany(g => g.Fields)
            .Where(f => f.IsHiddenInReport)
            .SelectMany(f => f.Value.Split([',', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
}

/// <summary>Lista de datos que omite los vacíos, para no llenar la ficha de «No disponible».</summary>
internal sealed class FieldList : List<SheetField>
{
    public void Add(string name, string? value, SheetTone tone = SheetTone.Normal, bool secret = false,
        bool isPrivate = false, string? publicValue = null)
    {
        if (!string.IsNullOrWhiteSpace(value)) Add(new SheetField(name, value.Trim(), tone, secret, isPrivate, publicValue?.Trim()));
    }

    /// <summary>Para los inicializadores: { "Nº de serie", FieldList.Private(serial) }.</summary>
    public void Add(string name, PrivateValue value) => Add(name, value.Value, isPrivate: true);

    /// <summary>Marca un valor como privado: se ve en Overhaul, pero no sale en el informe.</summary>
    public static PrivateValue Private(string? value) => new(value);
}

/// <summary>Un valor privado para FieldList (ver FieldList.Private).</summary>
internal readonly record struct PrivateValue(string? Value);
