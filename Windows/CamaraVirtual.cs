using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;

namespace CamUSB;

// =====================================================================
// CamaraVirtual.cs
// Hace que el iPhone aparezca como una cámara de Windows ("CamUSB iPhone"),
// que se elige en OBS (Dispositivo de captura de vídeo), TikTok LIVE Studio, Zoom, Chrome...
//
// Cómo funciona:
//   relay (video H.264 del iPhone) → FFmpeg lo decodifica → esta clase manda cada cuadro
//   a «softcam», una librería de código abierto (MIT) que implementa una cámara virtual DirectShow.
//
// La cámara virtual hay que INSTALARLA una vez en Windows (pide permiso de administrador).
// =====================================================================

/// <summary>Funciones de softcam.dll (la librería de cámara virtual).</summary>
static class SoftcamNativo
{
    static SoftcamNativo()
    {
        // softcam.dll va metida dentro de CamUSB.exe: la sacamos a una carpeta y la cargamos de ahí
        NativeLibrary.SetDllImportResolver(typeof(SoftcamNativo).Assembly, (nombre, _, _) =>
            nombre == "softcam" ? NativeLibrary.Load(CamaraVirtual.ExtraerDll()) : IntPtr.Zero);
    }

    [DllImport("softcam", CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr scCreateCamera(int ancho, int alto, float fps);

    [DllImport("softcam", CallingConvention = CallingConvention.Cdecl)]
    public static extern void scDeleteCamera(IntPtr camara);

    [DllImport("softcam", CallingConvention = CallingConvention.Cdecl)]
    public static extern void scSendFrame(IntPtr camara, byte[] imagenBgr);
}

public class CamaraVirtual : IDisposable
{
    IntPtr _camara;
    Process? _ffmpeg;
    CancellationTokenSource? _cts;
    Task? _tarea;

    public event Action<string>? Mensaje;
    public bool Activa => _camara != IntPtr.Zero;

    // ---------------------------------------------------------------
    // La DLL de la cámara virtual
    // ---------------------------------------------------------------

    /// <summary>¿Trae esta versión de la app la cámara virtual? (depende de que se haya podido compilar en GitHub)</summary>
    public static bool DllDisponible =>
        Assembly.GetExecutingAssembly().GetManifestResourceNames().Contains("softcam.dll");

    /// <summary>Carpeta donde queda la DLL (Windows guarda esa ruta al instalar la cámara, así que no se debe mover).</summary>
    static string CarpetaDll
    {
        get
        {
            var comun = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "CamUSB");
            try { Directory.CreateDirectory(comun); return comun; }
            catch { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CamUSB"); }
        }
    }

    /// <summary>Saca softcam.dll del interior de la app a una carpeta y devuelve su ruta.</summary>
    public static string ExtraerDll()
    {
        var carpeta = CarpetaDll;
        Directory.CreateDirectory(carpeta);
        var ruta = Path.Combine(carpeta, "softcam.dll");

        using var recurso = Assembly.GetExecutingAssembly().GetManifestResourceStream("softcam.dll")
            ?? throw new FileNotFoundException("Esta versión de la app no incluye la cámara virtual.");
        if (File.Exists(ruta) && new FileInfo(ruta).Length == recurso.Length) return ruta;   // ya está

        try
        {
            using var destino = File.Create(ruta);
            recurso.CopyTo(destino);
        }
        catch (IOException) when (File.Exists(ruta)) { /* otra app la está usando: nos sirve la que hay */ }
        return ruta;
    }

    // ---------------------------------------------------------------
    // Encender y apagar
    // ---------------------------------------------------------------

    /// <summary>Crea la cámara virtual con ese tamaño y empieza a alimentarla con el video del iPhone.</summary>
    public bool Iniciar(int ancho, int alto, int fps, int puertoRelay, out string error)
    {
        error = "";
        Detener();
        if (!DllDisponible) { error = "Esta versión de la app no incluye la cámara virtual."; return false; }
        if (!File.Exists(VistaPreviaFfmpeg.BuscarFfmpeg()) && VistaPreviaFfmpeg.BuscarFfmpeg() == "ffmpeg" && !FfmpegEnPath())
        {
            error = "Falta FFmpeg: instálalo con «winget install Gyan.FFmpeg» y vuelve a abrir la app.";
            return false;
        }

        try { _camara = SoftcamNativo.scCreateCamera(ancho, alto, fps); }
        catch (Exception ex) when (ex is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException or FileNotFoundException)
        {
            error = "No pude cargar la librería de cámara virtual: " + ex.Message;
            return false;
        }
        if (_camara == IntPtr.Zero)
        {
            error = "No pude crear la cámara virtual (solo puede haber una a la vez: cierra otras apps que usen «softcam»).";
            return false;
        }

        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        _tarea = Task.Run(() => BucleAsync(ancho, alto, puertoRelay, ct));
        return true;
    }

    static bool FfmpegEnPath()
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo("ffmpeg", "-version")
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true });
            p?.WaitForExit(3000);
            return p != null;
        }
        catch { return false; }
    }

    async Task BucleAsync(int ancho, int alto, int puerto, CancellationToken ct)
    {
        var cuadro = new byte[ancho * alto * 3];   // un cuadro BGR de 24 bits
        bool avisado = false;
        while (!ct.IsCancellationRequested)
        {
            Process? p = null;
            try
            {
                p = LanzarFfmpeg(ancho, alto, puerto);
                _ffmpeg = p;
                var flujo = p.StandardOutput.BaseStream;
                while (!ct.IsCancellationRequested)
                {
                    await flujo.ReadExactlyAsync(cuadro, ct);                 // un cuadro completo ya decodificado
                    if (!avisado) { avisado = true; Mensaje?.Invoke("Cámara virtual: llegando imagen"); }
                    SoftcamNativo.scSendFrame(_camara, cuadro);
                }
            }
            catch (OperationCanceledException) { break; }
            catch (Win32Exception) { Mensaje?.Invoke("Cámara virtual: no encuentro FFmpeg"); break; }
            catch { /* FFmpeg se cerró: se reintenta */ }
            finally { Matar(p); }
            try { await Task.Delay(1000, ct); } catch { break; }
        }
    }

    Process LanzarFfmpeg(int ancho, int alto, int puerto)
    {
        var psi = new ProcessStartInfo
        {
            FileName = VistaPreviaFfmpeg.BuscarFfmpeg(),
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var a in new[]
        {
            "-loglevel", "error",
            "-fflags", "nobuffer", "-flags", "low_delay", "-probesize", "32", "-analyzeduration", "0",
            "-f", "h264", "-i", $"tcp://127.0.0.1:{puerto}",
            // Cualquier forma de video se ajusta al tamaño de la cámara, con barras negras si hace falta
            "-vf", $"scale={ancho}:{alto}:force_original_aspect_ratio=decrease:flags=fast_bilinear,pad={ancho}:{alto}:(ow-iw)/2:(oh-ih)/2",
            "-pix_fmt", "bgr24",
            "-fps_mode", "passthrough",
            "-f", "rawvideo", "pipe:1"
        }) psi.ArgumentList.Add(a);

        var p = Process.Start(psi) ?? throw new Win32Exception("No se pudo iniciar FFmpeg");
        p.ErrorDataReceived += (_, e) =>
        {
            if (!string.IsNullOrWhiteSpace(e.Data)) Mensaje?.Invoke("ffmpeg (cámara virtual): " + e.Data);
        };
        p.BeginErrorReadLine();
        return p;
    }

    static void Matar(Process? p)
    {
        try { if (p is { HasExited: false }) p.Kill(true); } catch { }
        try { p?.Dispose(); } catch { }
    }

    public void Detener()
    {
        try { _cts?.Cancel(); } catch { }
        Matar(_ffmpeg);
        _ffmpeg = null;
        try { _tarea?.Wait(2000); } catch { }   // esperamos a que el bucle termine antes de borrar la cámara
        _tarea = null;
        if (_camara != IntPtr.Zero)
        {
            try { SoftcamNativo.scDeleteCamera(_camara); } catch { }
            _camara = IntPtr.Zero;
        }
    }

    public void Dispose() => Detener();
}

/// <summary>Instala y desinstala la cámara virtual en Windows (necesita permiso de administrador).</summary>
public static class InstaladorCamaraVirtual
{
    public static async Task<(bool Ok, string Mensaje)> InstalarAsync()
    {
        try
        {
            var ruta = CamaraVirtual.ExtraerDll();
            int codigo = await EjecutarComoAdminAsync("regsvr32.exe", $"/s \"{ruta}\"");
            return codigo == 0
                ? (true, "Cámara virtual instalada. Si OBS o TikTok estaban abiertos, ciérralos y ábrelos otra vez.")
                : (false, $"No se pudo instalar (regsvr32 devolvió el código {codigo}).");
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223) { return (false, "Cancelaste el permiso de administrador."); }
        catch (Exception ex) { return (false, "No se pudo instalar: " + ex.Message); }
    }

    public static async Task<(bool Ok, string Mensaje)> DesinstalarAsync()
    {
        try
        {
            var ruta = CamaraVirtual.ExtraerDll();
            int codigo = await EjecutarComoAdminAsync("regsvr32.exe", $"/u /s \"{ruta}\"");
            return codigo == 0
                ? (true, "Cámara virtual desinstalada.")
                : (false, $"No se pudo desinstalar (regsvr32 devolvió el código {codigo}).");
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223) { return (false, "Cancelaste el permiso de administrador."); }
        catch (Exception ex) { return (false, "No se pudo desinstalar: " + ex.Message); }
    }

    /// <summary>Ejecuta un programa pidiendo permiso de administrador (sale el aviso de Windows) y espera a que termine.</summary>
    static Task<int> EjecutarComoAdminAsync(string programa, string argumentos) => Task.Run(() =>
    {
        var psi = new ProcessStartInfo(programa, argumentos)
        {
            UseShellExecute = true,
            Verb = "runas",
            WindowStyle = ProcessWindowStyle.Hidden
        };
        using var p = Process.Start(psi) ?? throw new InvalidOperationException("No se pudo iniciar el proceso");
        p.WaitForExit();
        return p.ExitCode;
    });
}
