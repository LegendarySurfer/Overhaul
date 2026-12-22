using System.Windows;
using System.Windows.Controls;
using Overhaul.Services.Backup;

namespace Overhaul.Views;

/// <summary>
/// La sección Backup: Imagen del sistema y Clonar disco. No lee nada al abrirla: los discos se leen al pulsar
/// «Preparar» o «Ver los discos». De momento solo está la pantalla: crear la imagen y clonar todavía no están hechos.
/// </summary>
public partial class BackupView : UserControl
{
    public BackupView()
    {
        InitializeComponent();
        TabRequest.Apply(this);
    }

    private async void ImageLoad_Click(object sender, RoutedEventArgs e) => await SystemImageState.Current.LoadAsync();

    private async void CloneLoad_Click(object sender, RoutedEventArgs e) => await DiskCloneState.Current.LoadAsync();
}
