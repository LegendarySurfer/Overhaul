using Overhaul.Services;

namespace Overhaul.Views;

/// <summary>Una ficha de hardware de la página de inicio: icono, nombre y uno o varios datos.</summary>
public sealed record HardwareTile(string Label, string Glyph, IReadOnlyList<SpecItem> Items);
