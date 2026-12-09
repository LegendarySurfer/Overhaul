using System.Windows;
using System.Windows.Controls;

namespace Overhaul.Views;

/// <summary>
/// Abrir una sección directamente en una de sus pestañas (desde la lista de comprobaciones de Inicio).
/// Las vistas se crean de nuevo al navegar, así que la pestaña pedida se guarda aquí y la vista la elige al crearse.
/// </summary>
internal static class TabRequest
{
    private static string? _next;

    /// <summary>Va a la sección y, si se indica, a la pestaña con ese nombre (x:Name del RadioButton).</summary>
    public static void Open(FrameworkElement from, Section section, string? tab)
    {
        _next = tab;
        if (Window.GetWindow(from) is MainWindow window) window.Navigate(section);
        else _next = null;
    }

    /// <summary>Lo llama cada vista con pestañas al crearse: elige la pestaña pedida, si la tiene.</summary>
    public static void Apply(FrameworkElement view)
    {
        if (_next is not { } name) return;
        _next = null;
        if (view.FindName(name) is RadioButton tab) tab.IsChecked = true;
    }
}
