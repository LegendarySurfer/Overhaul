namespace Overhaul.Services.Sheet;

/// <summary>Cómo se destaca un dato: normal, bien (verde), atención (ámbar) o mal (rojo).</summary>
public enum SheetTone { Normal, Good, Warning, Bad }

/// <summary>
/// Un dato de la ficha: nombre y valor. Los secretos (claves de Windows) se muestran ocultos en pantalla
/// hasta pulsar «Mostrar»; en el informe guardado aparecen completos.
/// </summary>
public sealed record SheetField(string Name, string Value, SheetTone Tone = SheetTone.Normal, bool IsSecret = false)
{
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

/// <summary>La ficha completa del equipo: la licencia de Windows y una tarjeta por componente.</summary>
public sealed record MachineSheet(
    DateTime Date,
    string MachineId,
    string ComputerName,
    string ManufacturerModel,
    string SerialNumber,
    bool IsLaptop,
    SheetSection License,
    IReadOnlyList<SheetSection> Sections);

/// <summary>Lista de datos que omite los vacíos, para no llenar la ficha de «No disponible».</summary>
internal sealed class FieldList : List<SheetField>
{
    public void Add(string name, string? value, SheetTone tone = SheetTone.Normal, bool secret = false)
    {
        if (!string.IsNullOrWhiteSpace(value)) Add(new SheetField(name, value.Trim(), tone, secret));
    }
}
