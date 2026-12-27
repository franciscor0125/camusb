using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace CamUSB;

// ----------------------------------------------------------------------
// Datos que el iPhone envía por el canal de control (puerto 5001).
// Los nombres coinciden con los del JSON (sin importar mayúsculas).
// ----------------------------------------------------------------------
public class LenteInfo
{
    public string Id { get; set; } = "";
    public string Etiqueta { get; set; } = "";
}

/// <summary>Ajustes de imagen de la cámara (enfoque, exposición, balance de blancos...).</summary>
public class ImagenInfo
{
    public bool EnfoqueAuto { get; set; } = true;
    public double Enfoque { get; set; } = 0.5;            // 0 = cerca, 1 = lejos
    public bool EnfoqueManualOk { get; set; }
    public string Exposicion { get; set; } = "auto";      // auto | bloqueada | manual
    public double Ev { get; set; }
    public double EvMin { get; set; } = -3;
    public double EvMax { get; set; } = 3;
    public double Iso { get; set; } = 100;
    public double IsoMin { get; set; } = 25;
    public double IsoMax { get; set; } = 1600;
    public int Obturador { get; set; } = 60;               // 60 = 1/60 s
    public bool WbAuto { get; set; } = true;
    public double Kelvin { get; set; } = 5000;
    public bool WbManualOk { get; set; }
    public bool Espejo { get; set; }
    public bool Estabilizacion { get; set; }
}

/// <summary>Efecto de fondo activo en el iPhone.</summary>
public class FondoInfo
{
    public string Modo { get; set; } = "ninguno";          // ninguno | desenfoque | color | imagen
    public double Intensidad { get; set; } = 0.6;           // 0 a 1
    public string Color { get; set; } = "#00FF00";
    public string Calidad { get; set; } = "rapida";         // rapida | equilibrada
    public bool HayImagen { get; set; }
}

/// <summary>Forma del cuadro que se envía a OBS (original, 1:1, 9:16...).</summary>
public class RecorteInfo
{
    public string Relacion { get; set; } = "original";
    public double X { get; set; }     // -1 a 1
    public double Y { get; set; }     // -1 a 1
}

public class EstadoIphone
{
    public string Tipo { get; set; } = "";
    public string Conexion { get; set; } = "detenido";      // detenido | esperando | envivo | sinPermiso | errorRed
    public List<LenteInfo> Lentes { get; set; } = new();
    public string Lente { get; set; } = "";                 // id del lente activo
    public bool Flash { get; set; }
    public bool FlashDisponible { get; set; }
    public string Resolucion { get; set; } = "1080p";
    public int Fps { get; set; } = 30;
    public int Mbps { get; set; } = 8;
    public Dictionary<string, int[]> Disponibilidad { get; set; } = new();   // fps soportados por resolución
    public string Orientacion { get; set; } = "";           // horizontal | vertical
    public double Bateria { get; set; } = -1;               // 0 a 1 (-1 = no se sabe)
    public string Termico { get; set; } = "nominal";        // nominal | fair | serious | critical
    public ImagenInfo Imagen { get; set; } = new();
    public FondoInfo Fondo { get; set; } = new();
    public RecorteInfo Recorte { get; set; } = new();
}

/// <summary>
/// Canal de control con la app del iPhone: mensajes JSON de una línea cada uno, por el puerto 5001.
/// La PC manda órdenes ("lente", "flash", "fps"...) y el iPhone responde con su estado completo.
/// </summary>
public class ControlIphone : IDisposable
{
    TcpClient? _tcp;
    StreamWriter? _escritor;
    readonly SemaphoreSlim _turno = new(1, 1);   // evita que dos mensajes se mezclen
    static readonly JsonSerializerOptions Opciones = new() { PropertyNameCaseInsensitive = true };

    public event Action<EstadoIphone>? EstadoRecibido;
    public event Action? Desconectado;

    public async Task ConectarAsync(int idDispositivo, int puerto, CancellationToken ct)
    {
        _tcp = await UsbMux.ConectarAsync(idDispositivo, puerto, ct);
        var flujo = _tcp.GetStream();
        _escritor = new StreamWriter(flujo, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
        _ = Task.Run(() => LeerAsync(flujo, ct));
        await EnviarAsync(new { cmd = "hola" });   // el iPhone responde con su estado
    }

    async Task LeerAsync(NetworkStream flujo, CancellationToken ct)
    {
        try
        {
            using var lector = new StreamReader(flujo, Encoding.UTF8);
            string? linea;
            while ((linea = await lector.ReadLineAsync(ct)) != null)
            {
                try
                {
                    var estado = JsonSerializer.Deserialize<EstadoIphone>(linea, Opciones);
                    if (estado is { Tipo: "estado" }) EstadoRecibido?.Invoke(estado);
                }
                catch (JsonException) { /* línea mal formada: se ignora */ }
            }
        }
        catch { /* conexión cerrada */ }
        finally { Desconectado?.Invoke(); }
    }

    public async Task EnviarAsync(object comando)
    {
        if (_escritor == null) return;
        await _turno.WaitAsync();
        try { await _escritor.WriteLineAsync(JsonSerializer.Serialize(comando)); }
        finally { _turno.Release(); }
    }

    public void Dispose()
    {
        try { _tcp?.Dispose(); } catch { }
    }
}
