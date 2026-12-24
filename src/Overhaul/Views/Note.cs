using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;

namespace Overhaul.Views;

/// <summary>De qué es un aviso. Lo dice el icono y su color; el texto va siempre en el color normal.</summary>
public enum NoteTone { Info, Warning, Error, Success }

/// <summary>
/// Un aviso, el mismo en toda la app: icono de color (ⓘ información, ⚠ aviso, ✕ error, ✓ bien) y el texto en el color
/// normal, que se lee igual en claro y en oscuro. Sin texto no ocupa sitio. Su aspecto está en Themes/Styles.xaml.
/// <code>&lt;views:Note Tone="Warning" Text="{Binding Aviso}" /&gt;</code>
/// </summary>
public sealed class Note : Control
{
    public static readonly DependencyProperty TextProperty =
        DependencyProperty.Register(nameof(Text), typeof(string), typeof(Note), new PropertyMetadata(""));

    public static readonly DependencyProperty ToneProperty =
        DependencyProperty.Register(nameof(Tone), typeof(NoteTone), typeof(Note), new PropertyMetadata(NoteTone.Warning));

    static Note()
    {
        FocusableProperty.OverrideMetadata(typeof(Note), new FrameworkPropertyMetadata(false));
        IsTabStopProperty.OverrideMetadata(typeof(Note), new FrameworkPropertyMetadata(false));
    }

    public string Text
    {
        get => (string)GetValue(TextProperty);
        set => SetValue(TextProperty, value);
    }

    public NoteTone Tone
    {
        get => (NoteTone)GetValue(ToneProperty);
        set => SetValue(ToneProperty, value);
    }
}

/// <summary>Si el contenido de un botón es solo texto (para el estilo de los botones desactivados, en Styles.xaml).</summary>
public sealed class IsTextContentConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value is string;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
