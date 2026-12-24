using System.Windows;
using System.Windows.Controls;

namespace Overhaul.Views;

/// <summary>
/// Pone los elementos en dos columnas iguales, de dos en dos: cada fila es tan alta como el más alto de sus dos
/// elementos (no como el más alto de todos, como UniformGrid). Para la lista de comprobaciones de Inicio, en la que una
/// fila con botones o un aviso no debe estirar las demás del grupo.
/// </summary>
public sealed class TwoColumnPanel : Panel
{
    protected override Size MeasureOverride(Size availableSize)
    {
        var children = InternalChildren;
        var column = double.IsInfinity(availableSize.Width) ? double.PositiveInfinity : availableSize.Width / 2;
        double height = 0, widest = 0;
        for (var i = 0; i < children.Count; i += 2)
        {
            double row = 0;
            for (var j = i; j < Math.Min(i + 2, children.Count); j++)
            {
                children[j].Measure(new Size(column, double.PositiveInfinity));
                row = Math.Max(row, children[j].DesiredSize.Height);
                widest = Math.Max(widest, children[j].DesiredSize.Width);
            }
            height += row;
        }
        return new Size(double.IsInfinity(availableSize.Width) ? widest * 2 : availableSize.Width, height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var children = InternalChildren;
        var column = finalSize.Width / 2;
        double y = 0;
        for (var i = 0; i < children.Count; i += 2)
        {
            var last = Math.Min(i + 2, children.Count);
            double row = 0;
            for (var j = i; j < last; j++) row = Math.Max(row, children[j].DesiredSize.Height);
            for (var j = i; j < last; j++) children[j].Arrange(new Rect((j - i) * column, y, column, row));
            y += row;
        }
        return finalSize;
    }
}
