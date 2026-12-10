using System.Collections.Specialized;
using System.Windows;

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
            if (ListaRegistro.Items.Count > 0) ListaRegistro.ScrollIntoView(ListaRegistro.Items[^1]);
        };

        Loaded += (_, _) => _vm.Iniciar();
        Closed += (_, _) => _vm.Dispose();
    }
}
