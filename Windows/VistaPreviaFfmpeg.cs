using System.ComponentModel;
using System.Diagnostics;
using System.IO;

namespace CamUSB;

/// <summary>
/// Vista previa dentro de la app: lanza FFmpeg, que se conecta al relay como si fuera OBS,
/// decodifica el video H.264 y nos devuelve cuadros sueltos ya listos para dibujar.
/// Necesita FFmpeg instalado (winget install Gyan.FFmpeg).
/// </summary>
public class VistaPreviaFfmpeg : IDisposable
{
    // Tamaño fijo de la vista previa (la imagen se ajusta con barras negras si el video es vertical).
    // 768×432 pesa menos de la mitad que 960×540 y para encuadrar se ve igual de bien.
    public const int Ancho = 768;
    public const int Alto = 432;
    const int FpsVistaPrevia = 20;   // la vista previa no necesita los 30 o 60 cuadros por segundo

    Process? _proceso;
    CancellationTokenSource? _cts;

    public event Action<byte[]>? CuadroListo;    // llega un cuadro BGR de Ancho × Alto
    public event Action<string>? Mensaje;
    public event Action? Terminado;              // FFmpeg se cerró solo

    /// <summary>Busca ffmpeg.exe: junto a la app, en el acceso directo de winget o en el PATH.</summary>
    public static string BuscarFfmpeg()
    {
        var junto = Path.Combine(AppContext.BaseDirectory, "ffmpeg.exe");
        if (File.Exists(junto)) return junto;
        var winget = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                                  "Microsoft", "WinGet", "Links", "ffmpeg.exe");
        if (File.Exists(winget)) return winget;
        return "ffmpeg";
    }

    /// <summary>Arranca la vista previa. Devuelve false si no se encuentra FFmpeg.</summary>
    public bool Iniciar(int puertoRelay)
    {
        Detener();
        var psi = new ProcessStartInfo
        {
            FileName = BuscarFfmpeg(),
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var a in new[]
        {
            "-loglevel", "error",
            // Lectura con la menor espera posible
            "-fflags", "nobuffer", "-flags", "low_delay", "-probesize", "32", "-analyzeduration", "0",
            // (sin opciones de hilos: FFmpeg elige solo y aprovecha varios núcleos; para la vista previa el retraso no importa)
            "-f", "h264", "-i", $"tcp://127.0.0.1:{puertoRelay}",
            // Primero se descartan cuadros (20 por segundo) y después se reduce y se ajusta con barras negras si hace falta:
            // así se convierten muchos menos cuadros
            "-vf", $"fps={FpsVistaPrevia},scale={Ancho}:{Alto}:force_original_aspect_ratio=decrease:flags=fast_bilinear,pad={Ancho}:{Alto}:(ow-iw)/2:(oh-ih)/2",
            "-pix_fmt", "bgr24",
            "-fps_mode", "passthrough",          // un cuadro entra, un cuadro sale (sin repetir ni saltar)
            "-f", "rawvideo", "pipe:1"
        }) psi.ArgumentList.Add(a);

        try { _proceso = Process.Start(psi); }
        catch (Win32Exception) { return false; }   // FFmpeg no está instalado
        if (_proceso == null) return false;

        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        var p = _proceso;
        p.ErrorDataReceived += (_, e) =>
        {
            if (!string.IsNullOrWhiteSpace(e.Data)) Mensaje?.Invoke("ffmpeg: " + e.Data);
        };
        p.BeginErrorReadLine();

        _ = Task.Run(async () =>
        {
            try
            {
                var flujo = p.StandardOutput.BaseStream;
                var buffer = new byte[Ancho * Alto * 3];
                while (!ct.IsCancellationRequested)
                {
                    await flujo.ReadExactlyAsync(buffer, ct);   // un cuadro completo
                    CuadroListo?.Invoke(buffer);
                }
            }
            catch { /* se cerró */ }
            finally { if (!ct.IsCancellationRequested) Terminado?.Invoke(); }
        });
        return true;
    }

    public void Detener()
    {
        try { _cts?.Cancel(); } catch { }
        try { if (_proceso is { HasExited: false }) _proceso.Kill(true); } catch { }
        try { _proceso?.Dispose(); } catch { }
        _proceso = null;
    }

    public void Dispose() => Detener();
}
