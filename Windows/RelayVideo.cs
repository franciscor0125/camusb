using System.Buffers;
using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;

namespace CamUSB;

/// <summary>
/// Hace de "iproxy" integrado: recibe el video H.264 del iPhone y lo reparte a OBS (y a la vista previa).
/// OBS se conecta a tcp://127.0.0.1:5000 y esta clase le reenvía lo que llega del iPhone.
///
/// Cada cliente tiene su propia cola y su propio hilo de escritura: si uno va lento (por ejemplo,
/// la vista previa), no frena al resto ni al iPhone. Si la cola de un cliente se llena, se le suelta.
/// </summary>
public class RelayVideo : IDisposable
{
    /// <summary>Un cliente conectado (OBS o la vista previa) con su cola de datos pendientes.</summary>
    sealed class Cliente
    {
        public readonly TcpClient Tcp;
        // Hasta 24 trozos pendientes (aprox. 1 segundo de video): más que eso sería acumular retraso
        public readonly Channel<(byte[] Datos, int Largo)> Cola =
            Channel.CreateBounded<(byte[] Datos, int Largo)>(new BoundedChannelOptions(24) { SingleReader = true, SingleWriter = true });
        public Cliente(TcpClient tcp) { Tcp = tcp; }
    }

    TcpListener? _servidor;
    readonly object _cerrojo = new();
    volatile Cliente[] _clientes = Array.Empty<Cliente>();   // copia que se reemplaza entera: leerla no cuesta nada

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
            TcpClient tcp;
            try { tcp = await _servidor!.AcceptTcpClientAsync(); }
            catch { return; }   // servidor cerrado
            tcp.NoDelay = true;
            tcp.SendBufferSize = 64 * 1024;   // buffer pequeño del sistema: menos video "guardado" en el camino
            var c = new Cliente(tcp);
            int total;
            lock (_cerrojo) { _clientes = _clientes.Append(c).ToArray(); total = _clientes.Length; }
            Mensaje?.Invoke("Se conectó un cliente de video (OBS o la vista previa)");
            ClientesCambiaron?.Invoke(total);
            _ = Task.Run(() => EscribirAsync(c));
        }
    }

    /// <summary>Hilo de escritura de un cliente: va sacando trozos de su cola y mandándolos.</summary>
    async Task EscribirAsync(Cliente c)
    {
        try
        {
            var flujo = c.Tcp.GetStream();
            await foreach (var (datos, largo) in c.Cola.Reader.ReadAllAsync())
            {
                try { await flujo.WriteAsync(datos.AsMemory(0, largo)); }
                finally { ArrayPool<byte>.Shared.Return(datos); }
            }
        }
        catch { /* el cliente se fue */ }
        Quitar(c);
    }

    /// <summary>Lee del iPhone y reparte a todos los clientes. Termina cuando el iPhone corta la conexión.</summary>
    public async Task ReenviarAsync(TcpClient origen, CancellationToken ct)
    {
        var buffer = new byte[128 * 1024];
        var flujo = origen.GetStream();
        while (!ct.IsCancellationRequested)
        {
            int n = await flujo.ReadAsync(buffer, ct);
            if (n == 0) break;   // el iPhone cerró
            Interlocked.Add(ref BytesTotales, n);

            foreach (var c in _clientes)
            {
                // Cada cliente recibe su propia copia, tomada de un "almacén" de memoria reutilizable
                var copia = ArrayPool<byte>.Shared.Rent(n);
                Buffer.BlockCopy(buffer, 0, copia, 0, n);
                if (!c.Cola.Writer.TryWrite((copia, n)))   // cola llena: el cliente no da abasto
                {
                    ArrayPool<byte>.Shared.Return(copia);
                    Quitar(c);
                }
            }
        }
    }

    void Quitar(Cliente c)
    {
        int total;
        lock (_cerrojo)
        {
            if (!_clientes.Contains(c)) return;   // ya estaba quitado
            _clientes = _clientes.Where(x => x != c).ToArray();
            total = _clientes.Length;
        }
        c.Cola.Writer.TryComplete();
        try { c.Tcp.Dispose(); } catch { }
        Mensaje?.Invoke("Se desconectó un cliente de video");
        ClientesCambiaron?.Invoke(total);
    }

    public void Dispose()
    {
        try { _servidor?.Stop(); } catch { }
        Cliente[] todos;
        lock (_cerrojo) { todos = _clientes; _clientes = Array.Empty<Cliente>(); }
        foreach (var c in todos) { c.Cola.Writer.TryComplete(); try { c.Tcp.Dispose(); } catch { } }
    }
}
