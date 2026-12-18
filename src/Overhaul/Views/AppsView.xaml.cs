using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Overhaul.Services.Apps;

namespace Overhaul.Views;

public partial class AppsView : UserControl
{
    /// <summary>Lo que se deja libre abajo para la barra flotante y entre ella y el borde de la ventana.</summary>
    private const double BarSpaceHeight = 72;
    private const double BarMargin = 12;

    private ScrollViewer? _scroller;

    public AppsView()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private static AppsState State => AppsState.Current;

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        // La página va dentro del ScrollViewer de la ventana: la barra flotante se coloca según lo que se ve de ella.
        _scroller = FindAncestor<ScrollViewer>(this);
        if (_scroller is not null) _scroller.ScrollChanged += Scroller_ScrollChanged;
        State.PropertyChanged += State_PropertyChanged;
        UpdateFloatingBar();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (_scroller is not null) _scroller.ScrollChanged -= Scroller_ScrollChanged;
        _scroller = null;
        State.PropertyChanged -= State_PropertyChanged;
    }

    private void Scroller_ScrollChanged(object sender, ScrollChangedEventArgs e) => UpdateFloatingBar();

    private void State_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(AppsState.SelectedCount)) UpdateFloatingBar();
    }

    /// <summary>
    /// Con apps marcadas y el botón Instalar de la cabecera fuera de la vista, una barra con «Instalar» se queda pegada
    /// abajo, para no tener que subir hasta arriba después de marcar algo del final.
    /// </summary>
    private void UpdateFloatingBar()
    {
        var hasSelection = State.SelectedCount > 0;
        BarSpace.Height = hasSelection ? BarSpaceHeight : 0;
        if (_scroller is null || !IsLoaded)
        {
            FloatingBar.Visibility = Visibility.Collapsed;
            return;
        }

        var top = TranslatePoint(new Point(0, 0), _scroller).Y; // Negativo cuando se ha bajado.
        var show = hasSelection && top + Header.ActualHeight < 0;
        FloatingBar.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (!show) return;

        FloatingBar.UpdateLayout();
        var y = _scroller.ViewportHeight - top - FloatingBar.ActualHeight - BarMargin;
        BarOffset.Y = Math.Max(0, Math.Min(y, ActualHeight - FloatingBar.ActualHeight));
    }

    private static T? FindAncestor<T>(DependencyObject child) where T : DependencyObject
    {
        for (var parent = VisualTreeHelper.GetParent(child); parent is not null; parent = VisualTreeHelper.GetParent(parent))
        {
            if (parent is T match) return match;
        }
        return null;
    }

    private async void Install_Click(object sender, RoutedEventArgs e) => await State.InstallAsync();

    private void ClearSelection_Click(object sender, RoutedEventArgs e) => State.ClearSelection();

    private async void Retry_Click(object sender, RoutedEventArgs e) => await State.LoadAsync(force: true);

    private async void Load_Click(object sender, RoutedEventArgs e) => await State.LoadAsync();
}
