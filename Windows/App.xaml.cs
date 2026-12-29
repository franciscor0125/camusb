using System.IO;
using System.Windows;

namespace CamUSB;

// Punto de entrada de la app. Toda la lógica está en MainViewModel.cs.
// Si algo falla al arrancar o durante el uso, aquí se muestra el error (y se guarda en un archivo)
// en vez de cerrarse en silencio.
public partial class App : Application
{
    public App()
    {
        DispatcherUnhandledException += (_, e) =>
        {
            MostrarError(e.Exception);
            e.Handled = true;
            Shutdown(1);
        };
        AppDomain.CurrentDomain.UnhandledException += (_, e) => MostrarError(e.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, e) => e.SetObserved();   // errores de tareas sueltas: no cierran la app
    }

    static void MostrarError(Exception? ex)
    {
        string texto = ex?.ToString() ?? "Error desconocido";
        string ruta = "";
        try
        {
            var carpeta = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CamUSB");
            Directory.CreateDirectory(carpeta);
            ruta = Path.Combine(carpeta, "error.log");
            File.AppendAllText(ruta, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}]\n{texto}\n\n");
        }
        catch { /* si no se puede guardar, igual se muestra */ }

        MessageBox.Show(
            "CamUSB tuvo un error y se va a cerrar.\n\n" + (ex?.Message ?? texto) +
            (ruta != "" ? $"\n\nDetalle guardado en:\n{ruta}" : ""),
            "CamUSB", MessageBoxButton.OK, MessageBoxImage.Error);
    }
}
