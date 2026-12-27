using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;

namespace CamUSB;

public partial class MainWindow : Window
{
    readonly MainViewModel _vm;

    public MainWindow()
    {
        InitializeComponent();
        _vm = new MainViewModel();
        DataContext = _vm;

        // Cada línea nueva del registro se muestra al final de la lista
        ((INotifyCollectionChanged)ListaRegistro.Items).CollectionChanged += (_, _) =>
        {
            try { if (ListaRegistro.Items.Count > 0) ListaRegistro.ScrollIntoView(ListaRegistro.Items[^1]); }
            catch { /* la pestaña Registro aún no se ha mostrado: se ignora */ }
        };

        // La disposición cambia según el ancho de la ventana
        SizeChanged += (_, _) => AjustarDisposicion();
        Loaded += (_, _) => { AjustarDisposicion(); _vm.Iniciar(); };
        Closed += (_, _) => _vm.Dispose();
    }

    /// <summary>
    /// Ventana ancha: vista previa a la izquierda y pestañas a la derecha.
    /// Ventana angosta: vista previa arriba y pestañas debajo.
    /// </summary>
    void AjustarDisposicion()
    {
        bool ancha = ActualWidth >= 1000;

        if (ancha)
        {
            ColB.Width = new GridLength(Math.Clamp(ActualWidth * 0.38, 430, 540));
            FilaA.Height = new GridLength(1, GridUnitType.Star);
            FilaB.Height = new GridLength(0);
            FilaB.MinHeight = 0;
            Grid.SetRow(ZonaPestanas, 0);
            Grid.SetColumn(ZonaPestanas, 1);
            Grid.SetColumnSpan(ZonaPestanas, 1);
            Grid.SetColumnSpan(ZonaPrevia, 1);
            ZonaPestanas.Margin = new Thickness(14, 0, 0, 0);
        }
        else
        {
            ColB.Width = new GridLength(0);
            FilaA.Height = new GridLength(1, GridUnitType.Star);
            FilaB.Height = new GridLength(1.5, GridUnitType.Star);
            FilaB.MinHeight = 240;
            Grid.SetRow(ZonaPestanas, 1);
            Grid.SetColumn(ZonaPestanas, 0);
            Grid.SetColumnSpan(ZonaPestanas, 2);
            Grid.SetColumnSpan(ZonaPrevia, 2);
            ZonaPestanas.Margin = new Thickness(0, 12, 0, 0);
        }
    }
}
