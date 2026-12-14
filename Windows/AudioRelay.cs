using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;

namespace CamUSB;

/// <summary>
/// Recibe el audio crudo del iPhone (16 bits, mono, 48 kHz) y se lo entrega a OBS como un flujo WAV.
/// Antes de entregarlo lo retrasa unos milisegundos (RetrasoMs), para que coincida con el video,
/// que llega a OBS un poco más tarde que el sonido.
/// En OBS: otra Fuente multimedia con  tcp://127.0.0.1:5002  y formato de entrada  wav.
/// </summary>
public class AudioRelay : IDisposable
{
    const int Hz = 48000;

    TcpListener? _servidor;
    readonly List<TcpClient> _clientes = new();
    readonly object _cerrojo = new();
    // Cola de trozos de audio, cada uno con la hora a la que toca entregarlo
    readonly Channel<(long Cuando, byte[] Datos)> _cola = Channel.CreateUnbounded<(long, byte[])>();
    int _pico;

    /// <summary>Cuánto se retrasa el audio antes de entregarlo a OBS (milisegundos).</summary>
    public volatile int RetrasoMs = 300;
    public event Action<string>? Mensaje;

    /// <summary>Abre el puerto local donde OBS se conecta para recibir el audio.</summary>
    public void IniciarServidor(int puerto)
    {
        _servidor = new TcpListener(IPAddress.Loopback, puerto);
        _servidor.Start();
        _ = Task.Run(AceptarAsync);
        _ = Task.Run(EntregarAsync);
    }

    async Task AceptarAsync()
    {
        while (true)
        {
            TcpClient c;
            try { c = await _servidor!.AcceptTcpClientAsync(); }
            catch { return; }
            c.NoDelay = true;
            try
            {
                // Lo primero que recibe OBS es la cabecera WAV, que le dice cómo es el audio
                await c.GetStream().WriteAsync(CabeceraWav());
                lock (_cerrojo) _clientes.Add(c);
                Mensaje?.Invoke("OBS se conectó al audio");
            }
            catch { c.Dispose(); }
        }
    }

    /// <summary>Cabecera WAV de "tamaño desconocido" (el audio es un flujo sin fin).</summary>
    static byte[] CabeceraWav()
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        w.Write("RIFF"u8);
        w.Write(0xFFFFFFFFu);                 // tamaño total desconocido
        w.Write("WAVE"u8);
        w.Write("fmt "u8);
        w.Write(16u);
        w.Write((ushort)1);                   // PCM
        w.Write((ushort)1);                   // mono
        w.Write((uint)Hz);                    // 48 000 muestras por segundo
        w.Write((uint)(Hz * 2));              // bytes por segundo
        w.Write((ushort)2);                   // bytes por muestra
        w.Write((ushort)16);                  // bits por muestra
        w.Write("data"u8);
        w.Write(0xFFFFFFFFu);                 // datos sin fin
        w.Flush();
        return ms.ToArray();
    }

    /// <summary>Lee audio del iPhone y lo pone en la cola. Termina cuando el iPhone corta la conexión.</summary>
    public async Task LeerAsync(TcpClient origen, CancellationToken ct)
    {
        var buffer = new byte[4096];
        var flujo = origen.GetStream();
        while (!ct.IsCancellationRequested)
        {
            int n = await flujo.ReadAsync(buffer, ct);
            if (n == 0) break;

            // Nivel del sonido (para el medidor de la ventana)
            int pico = 0;
            for (int i = 0; i + 1 < n; i += 2)
            {
                int muestra = Math.Abs((int)BitConverter.ToInt16(buffer, i));
                if (muestra > pico) pico = muestra;
            }
            if (pico > Volatile.Read(ref _pico)) Volatile.Write(ref _pico, pico);

            long cuando = Stopwatch.GetTimestamp() + (long)(RetrasoMs / 1000.0 * Stopwatch.Frequency);
            _cola.Writer.TryWrite((cuando, buffer.AsSpan(0, n).ToArray()));
        }
    }

    /// <summary>Entrega cada trozo a OBS cuando le toca (según el retraso elegido).</summary>
    async Task EntregarAsync()
    {
        await foreach (var (cuando, datos) in _cola.Reader.ReadAllAsync())
        {
            long falta = cuando - Stopwatch.GetTimestamp();
            if (falta > 0) await Task.Delay(TimeSpan.FromSeconds((double)falta / Stopwatch.Frequency));

            TcpClient[] copia;
            lock (_cerrojo) copia = _clientes.ToArray();
            foreach (var c in copia)
            {
                try
                {
                    using var limite = new CancellationTokenSource(500);
                    await c.GetStream().WriteAsync(datos, limite.Token);
                }
                catch
                {
                    lock (_cerrojo) _clientes.Remove(c);
                    try { c.Dispose(); } catch { }
                    Mensaje?.Invoke("OBS se desconectó del audio");
                }
            }
        }
    }

    /// <summary>Devuelve el nivel más alto desde la última vez (0 a 32768) y lo reinicia.</summary>
    public int TomarPico() => Interlocked.Exchange(ref _pico, 0);

    public void Dispose()
    {
        try { _servidor?.Stop(); } catch { }
        _cola.Writer.TryComplete();
        lock (_cerrojo) { foreach (var c in _clientes) c.Dispose(); _clientes.Clear(); }
    }
}
