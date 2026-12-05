using System.Windows;
using System.Windows.Controls;

namespace Overhaul.Views;

/// <summary>
/// Pone los elementos en fila, cada uno tan ancho como su parte (Weight) del total, con un pequeño hueco entre ellos:
/// la barra de espacio del lector (libros, sistema, libre…). Lo que ocupa algo se ve aunque sea muy poco.
/// </summary>
public sealed class ProportionalPanel : Panel
{
    public static readonly DependencyProperty WeightProperty = DependencyProperty.RegisterAttached(
        "Weight", typeof(double), typeof(ProportionalPanel),
        new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsParentArrange | FrameworkPropertyMetadataOptions.AffectsParentMeasure));

    public static double GetWeight(DependencyObject element) => (double)element.GetValue(WeightProperty);
    public static void SetWeight(DependencyObject element, double value) => element.SetValue(WeightProperty, value);

    public static readonly DependencyProperty SpacingProperty = DependencyProperty.Register(
        nameof(Spacing), typeof(double), typeof(ProportionalPanel),
        new FrameworkPropertyMetadata(2.0, FrameworkPropertyMetadataOptions.AffectsArrange));

    public double Spacing
    {
        get => (double)GetValue(SpacingProperty);
        set => SetValue(SpacingProperty, value);
    }

    private const double MinimumWidth = 3;

    protected override Size MeasureOverride(Size available)
    {
        var height = 0.0;
        foreach (UIElement child in InternalChildren)
        {
            child.Measure(new Size(double.PositiveInfinity, available.Height));
            height = Math.Max(height, child.DesiredSize.Height);
        }
        return new Size(double.IsInfinity(available.Width) ? 0 : available.Width, height);
    }

    protected override Size ArrangeOverride(Size final)
    {
        var visible = InternalChildren.Cast<UIElement>().Where(c => GetWeight(c) > 0).ToList();
        var total = visible.Sum(GetWeight);
        var room = Math.Max(0, final.Width - Spacing * Math.Max(0, visible.Count - 1));
        // Primero lo mínimo para los que casi no ocupan; el resto se reparte entre los demás.
        var widths = visible.Select(c => room * GetWeight(c) / total).ToList();
        var small = widths.Where(w => w < MinimumWidth).Sum(w => MinimumWidth - w);
        var large = widths.Where(w => w >= MinimumWidth).Sum();
        if (small > 0 && large > small) widths = widths.Select(w => w < MinimumWidth ? MinimumWidth : w - small * w / large).ToList();

        var x = 0.0;
        foreach (UIElement child in InternalChildren)
        {
            var index = visible.IndexOf(child);
            if (index < 0)
            {
                child.Arrange(new Rect(x, 0, 0, final.Height));
                continue;
            }
            child.Arrange(new Rect(x, 0, widths[index], final.Height));
            x += widths[index] + Spacing;
        }
        return final;
    }
}
