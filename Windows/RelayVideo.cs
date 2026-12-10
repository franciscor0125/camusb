using System.Net;
using System.Net.Sockets;

namespace CamUSB;

/// <summary>
/// Hace de "iproxy" integrado: recibe el video H.264 del iPhone y lo reparte a OBS.
/// OBS se conecta a tcp://127.0.0.1:5000 (como antes) y esta clase le reenvía lo que llega del iPhone.
/// </summary>
public class RelayVideo : IDisposable
{
    TcpListener? _servidor;
    readonly List<TcpClient> _clientes = new();
    readonly object _cerrojo = new();

    public long BytesTotales;   // total recibido del iPhone (para calcular los Mbps)
    public event Action<string>? Mensaje;
    public event Action<int>? ClientesCambiaron;

    /// <summary>Abre el puerto local donde OBS se va a conectar.</summary>
    public void IniciarServidor(int puerto)
    {
        _servidor = new TcpListener(IPAddress.Loopback, puerto);
        _servidor.Start();
        _ = Task.Run(AceptarAsync);
    }

    async Task AceptarAsync()
    {
        while (true)
        {
            TcpClient c;
            try { c = await _servidor!.AcceptTcpClientAsync(); }
            catch { return; }   // servidor cerrado
            c.NoDelay = true;
            int total;
            lock (_cerrojo) { _clientes.Add(c); total = _clientes.Count; }
            Mensaje?.Invoke("OBS se conectó al relay");
            ClientesCambiaron?.Invoke(total);
        }
    }

    /// <summary>Lee del iPhone y reparte a todos los clientes (OBS). Termina cuando el iPhone corta la conexión.</summary>
    public async Task ReenviarAsync(TcpClient origen, CancellationToken ct)
    {
        var buffer = new byte[64 * 1024];
        var flujo = origen.GetStream();
        while (!ct.IsCancellationRequested)
        {
            int n = await flujo.ReadAsync(buffer, ct);
            if (n == 0) break;   // el iPhone cerró
            Interlocked.Add(ref BytesTotales, n);

            TcpClient[] copia;
            lock (_cerrojo) copia = _clientes.ToArray();
            foreach (var c in copia)
            {
                try
                {
                    // Si un cliente tarda más de medio segundo en recibir, lo soltamos para no acumular delay
                    using var limite = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    limite.CancelAfter(500);
                    await c.GetStream().WriteAsync(buffer.AsMemory(0, n), limite.Token);
                }
                catch { Quitar(c); }
            }
        }
    }

    void Quitar(TcpClient c)
    {
        int total;
        lock (_cerrojo) { _clientes.Remove(c); total = _clientes.Count; }
        try { c.Dispose(); } catch { }
        Mensaje?.Invoke("OBS se desconectó del relay");
        ClientesCambiaron?.Invoke(total);
    }

    public void Dispose()
    {
        try { _servidor?.Stop(); } catch { }
        lock (_cerrojo) { foreach (var c in _clientes) c.Dispose(); _clientes.Clear(); }
    }
}
