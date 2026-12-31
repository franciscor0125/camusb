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
/// la vista previa), no frena al resto ni al iPhone, y su retraso nunca pasa de medio segundo aprox.
/// Si a un cliente se le acumula demasiado video, se tira lo atrasado y se le vuelve a mandar desde el siguiente
/// keyframe (así no ve manchas). Lo mismo pasa con un cliente que se conecta a mitad de la transmisión.
/// </summary>
public class RelayVideo : IDisposable
{
    /// <summary>Un cliente conectado (OBS o la vista previa) con su cola de datos pendientes.</summary>
    sealed class Cliente
    {
        public readonly TcpClient Tcp;
        public readonly Channel<(byte[] Datos, int Largo)> Cola =
            Channel.CreateUnbounded<(byte[] Datos, int Largo)>(new UnboundedChannelOptions { SingleReader = false, SingleWriter = true });
        public long Pendiente;   // bytes que aún no se le han mandado a este cliente
        // false = todavía no se le manda nada: espera el inicio de un keyframe para empezar con imagen limpia
        public volatile bool Sincronizado;
        public Cliente(TcpClient tcp) { Tcp = tcp; }
    }

    // Máximo de video pendiente por cliente (unos 800 KB: del orden de medio segundo de video).
    // Se mide en bytes y no en trozos porque un keyframe puede pesar cientos de KB y llegar en muchos trozos.
    const long LimiteBytesPendientes = 800_000;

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
                finally
                {
                    Interlocked.Add(ref c.Pendiente, -largo);
                    ArrayPool<byte>.Shared.Return(datos);
                }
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
                // Si a este cliente se le acumuló demasiado video sin entregar, va atrasado: se tira lo pendiente
                // y se retoma en el próximo keyframe (como máximo en un segundo).
                if (Interlocked.Read(ref c.Pendiente) > LimiteBytesPendientes)
                {
                    while (c.Cola.Reader.TryRead(out var viejo))
                    {
                        Interlocked.Add(ref c.Pendiente, -viejo.Largo);
                        ArrayPool<byte>.Shared.Return(viejo.Datos);
                    }
                    c.Sincronizado = false;
                }

                int desde = 0;
                if (!c.Sincronizado)
                {
                    // Se espera a que llegue el inicio de un keyframe (SPS) para empezar desde ahí
                    desde = IndiceSps(buffer, n);
                    if (desde < 0) continue;
                    c.Sincronizado = true;
                }

                int largo = n - desde;
                // Cada cliente recibe su propia copia, tomada de un "almacén" de memoria reutilizable
                var copia = ArrayPool<byte>.Shared.Rent(largo);
                Buffer.BlockCopy(buffer, desde, copia, 0, largo);
                Interlocked.Add(ref c.Pendiente, largo);
                c.Cola.Writer.TryWrite((copia, largo));
            }
        }
    }

    /// <summary>Busca el inicio de un SPS (00 00 00 01 67), que marca el comienzo de un keyframe. Devuelve su posición o -1.</summary>
    static int IndiceSps(byte[] b, int n)
    {
        for (int i = 0; i + 4 < n; i++)
            if (b[i] == 0 && b[i + 1] == 0 && b[i + 2] == 0 && b[i + 3] == 1 && (b[i + 4] & 0x1F) == 7) return i;
        return -1;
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
