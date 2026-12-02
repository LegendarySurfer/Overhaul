using System.Windows;
using System.Windows.Controls;

namespace Overhaul.Views;

/// <summary>
/// Reparte las tarjetas en columnas, cada una en la columna más corta en ese momento, como un muro de tarjetas.
/// Hay tantas columnas como quepan con al menos MinColumnWidth de ancho (como mucho MaxColumns).
/// </summary>
public sealed class MasonryPanel : Panel
{
    public static readonly DependencyProperty MinColumnWidthProperty = DependencyProperty.Register(
        nameof(MinColumnWidth), typeof(double), typeof(MasonryPanel),
        new FrameworkPropertyMetadata(360.0, FrameworkPropertyMetadataOptions.AffectsMeasure));

    public static readonly DependencyProperty MaxColumnsProperty = DependencyProperty.Register(
        nameof(MaxColumns), typeof(int), typeof(MasonryPanel),
        new FrameworkPropertyMetadata(3, FrameworkPropertyMetadataOptions.AffectsMeasure));

    public static readonly DependencyProperty SpacingProperty = DependencyProperty.Register(
        nameof(Spacing), typeof(double), typeof(MasonryPanel),
        new FrameworkPropertyMetadata(12.0, FrameworkPropertyMetadataOptions.AffectsMeasure));

    public double MinColumnWidth
    {
        get => (double)GetValue(MinColumnWidthProperty);
        set => SetValue(MinColumnWidthProperty, value);
    }

    public int MaxColumns
    {
        get => (int)GetValue(MaxColumnsProperty);
        set => SetValue(MaxColumnsProperty, value);
    }

    public double Spacing
    {
        get => (double)GetValue(SpacingProperty);
        set => SetValue(SpacingProperty, value);
    }

    protected override Size MeasureOverride(Size availableSize) => Layout(availableSize.Width, arrange: false);

    protected override Size ArrangeOverride(Size finalSize)
    {
        Layout(finalSize.Width, arrange: true);
        return finalSize;
    }

    private Size Layout(double width, bool arrange)
    {
        if (double.IsInfinity(width) || double.IsNaN(width)) width = MinColumnWidth;
        var visible = InternalChildren.Cast<UIElement>().Where(c => c.Visibility != Visibility.Collapsed).ToList();

        var columns = (int)Math.Floor((width + Spacing) / (MinColumnWidth + Spacing));
        columns = Math.Clamp(columns, 1, Math.Max(1, Math.Min(MaxColumns, visible.Count)));
        var columnWidth = Math.Max(0, (width - Spacing * (columns - 1)) / columns);
        var heights = new double[columns];

        foreach (var child in visible)
        {
            if (!arrange) child.Measure(new Size(columnWidth, double.PositiveInfinity));
            var column = Array.IndexOf(heights, heights.Min());
            if (arrange) child.Arrange(new Rect(column * (columnWidth + Spacing), heights[column], columnWidth, child.DesiredSize.Height));
            heights[column] += child.DesiredSize.Height + Spacing;
        }

        return new Size(width, Math.Max(0, heights.Max() - Spacing));
    }
}
