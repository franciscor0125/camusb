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

    /// <summary>
    /// Forma de leer el video (0, 1 o 2). Si con una no llega imagen, la app prueba la siguiente sola
    /// y se queda con la que funcione mientras siga abierta.
    ///   0 = lectura rápida (la de siempre)
    ///   1 = lectura "normal" de FFmpeg, sin opciones de baja espera (más tolerante)
    ///   2 = lectura rápida limitando a 20 cuadros por segundo
    /// </summary>
    public int Variante { get; set; }
    public const int NumeroDeVariantes = 3;

    /// <summary>Archivo donde se guarda lo que dice FFmpeg (para saber qué pasó si la vista previa falla).</summary>
    public static string RutaLog => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CamUSB", "vista-previa.log");
    static readonly object _cerrojoLog = new();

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
        string filtro = $"scale={Ancho}:{Alto}:force_original_aspect_ratio=decrease:flags=fast_bilinear,pad={Ancho}:{Alto}:(ow-iw)/2:(oh-ih)/2";
        var args = new List<string> { "-loglevel", "warning" };
        switch (Variante % NumeroDeVariantes)
        {
            case 1:   // lectura "normal": FFmpeg analiza un poco el video antes de empezar
                args.AddRange(new[] { "-probesize", "1000000", "-analyzeduration", "1000000" });
                break;
            default:  // lectura rápida
                args.AddRange(new[] { "-fflags", "nobuffer", "-flags", "low_delay", "-probesize", "32", "-analyzeduration", "0" });
                break;
        }
        args.AddRange(new[] { "-f", "h264", "-i", $"tcp://127.0.0.1:{puertoRelay}" });
        if (Variante % NumeroDeVariantes == 2) filtro = $"fps=20,{filtro}";   // solo 20 cuadros por segundo
        args.AddRange(new[] { "-vf", filtro, "-pix_fmt", "bgr24", "-fps_mode", "passthrough", "-f", "rawvideo", "pipe:1" });
        GuardarLog($"=== Inicio (variante {Variante % NumeroDeVariantes}): ffmpeg {string.Join(' ', args)}");
        foreach (var a in args)
        psi.ArgumentList.Add(a);

        try { _proceso = Process.Start(psi); }
        catch (Win32Exception) { return false; }   // FFmpeg no está instalado
        if (_proceso == null) return false;

        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        var p = _proceso;
        p.ErrorDataReceived += (_, e) =>
        {
            if (string.IsNullOrWhiteSpace(e.Data)) return;
            GuardarLog(e.Data);
            // En el aviso del pie solo salen los errores de verdad (los demás quedan en el archivo de registro)
            if (e.Data.Contains("rror", StringComparison.OrdinalIgnoreCase) || e.Data.Contains("Invalid", StringComparison.OrdinalIgnoreCase))
                Mensaje?.Invoke("ffmpeg: " + e.Data);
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

    static void GuardarLog(string linea)
    {
        try
        {
            lock (_cerrojoLog)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(RutaLog)!);
                // El archivo no crece sin límite: si pasa de 200 KB, se empieza de nuevo
                if (File.Exists(RutaLog) && new FileInfo(RutaLog).Length > 200_000) File.Delete(RutaLog);
                File.AppendAllText(RutaLog, $"[{DateTime.Now:HH:mm:ss}] {linea}\n");
            }
        }
        catch { /* el registro es opcional */ }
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
