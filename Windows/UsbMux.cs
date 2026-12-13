using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace CamUSB;

/// <summary>Un iPhone detectado por USB.</summary>
public record DispositivoUsb(int Id, string Serial);

/// <summary>
/// Habla con "usbmuxd", el servicio que instalan iTunes / Apple Devices ("Apple Mobile Device Service").
/// Ese servicio escucha en 127.0.0.1:27015 y sabe abrir "túneles" TCP hacia puertos del iPhone por el cable USB.
/// Esto reemplaza al programa iproxy que usabas antes.
/// </summary>
public static class UsbMux
{
    const string Servidor = "127.0.0.1";
    const int PuertoServicio = 27015;
    static int _tag;

    // ------------------------------------------------------------------
    // Mensajes: un encabezado de 16 bytes + un texto XML (plist)
    // ------------------------------------------------------------------

    static string Plist(string tipo, string extra = "") =>
        "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n" +
        "<!DOCTYPE plist PUBLIC \"-//Apple//DTD PLIST 1.0//EN\" \"http://www.apple.com/DTDs/PropertyList-1.0.dtd\">\n" +
        "<plist version=\"1.0\"><dict>" +
        "<key>BundleID</key><string>com.camusb.windows</string>" +
        "<key>ClientVersionString</key><string>CamUSB</string>" +
        $"<key>MessageType</key><string>{tipo}</string>" +
        "<key>ProgName</key><string>CamUSB</string>" +
        "<key>kLibUSBMuxVersion</key><integer>3</integer>" +
        extra + "</dict></plist>";

    static async Task EnviarAsync(NetworkStream s, string plist, CancellationToken ct)
    {
        var cuerpo = Encoding.UTF8.GetBytes(plist);
        var paquete = new byte[16 + cuerpo.Length];
        BitConverter.GetBytes(paquete.Length).CopyTo(paquete, 0);                  // largo total
        BitConverter.GetBytes(1).CopyTo(paquete, 4);                               // versión del protocolo (1 = plist)
        BitConverter.GetBytes(8).CopyTo(paquete, 8);                               // tipo de mensaje (8 = plist)
        BitConverter.GetBytes(Interlocked.Increment(ref _tag)).CopyTo(paquete, 12);// número de seguimiento
        cuerpo.CopyTo(paquete, 16);
        await s.WriteAsync(paquete, ct);
        await s.FlushAsync(ct);
    }

    static async Task<Dictionary<string, object?>> LeerPaqueteAsync(NetworkStream s, CancellationToken ct)
    {
        var cab = new byte[16];
        await s.ReadExactlyAsync(cab, ct);
        int largo = BitConverter.ToInt32(cab, 0);
        var cuerpo = new byte[Math.Max(0, largo - 16)];
        await s.ReadExactlyAsync(cuerpo, ct);

        var cfg = new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null };
        using var lector = XmlReader.Create(new StringReader(Encoding.UTF8.GetString(cuerpo)), cfg);
        var raiz = XDocument.Load(lector).Root?.Element("dict");
        return raiz == null ? new() : LeerDict(raiz);
    }

    // Lectura mínima de un plist: diccionarios, números, textos, booleanos y listas
    static Dictionary<string, object?> LeerDict(XElement d)
    {
        var r = new Dictionary<string, object?>();
        var hijos = d.Elements().ToList();
        for (int i = 0; i + 1 < hijos.Count; i += 2) r[hijos[i].Value] = LeerValor(hijos[i + 1]);
        return r;
    }

    static object? LeerValor(XElement e) => e.Name.LocalName switch
    {
        "dict" => LeerDict(e),
        "integer" => long.TryParse(e.Value, out var n) ? n : 0L,
        "string" => e.Value,
        "true" => true,
        "false" => false,
        "array" => e.Elements().Select(LeerValor).ToList(),
        _ => e.Value
    };

    // ------------------------------------------------------------------
    // Abrir un túnel hacia un puerto del iPhone
    // ------------------------------------------------------------------

    /// <summary>
    /// Conecta con un puerto de la app en el iPhone. Si sale bien, el TcpClient devuelto ya es
    /// una conexión directa a ese puerto (se usa como cualquier socket).
    /// </summary>
    public static async Task<TcpClient> ConectarAsync(int idDispositivo, int puerto, CancellationToken ct)
    {
        var cliente = new TcpClient { NoDelay = true };
        try
        {
            await cliente.ConnectAsync(Servidor, PuertoServicio, ct);
            var s = cliente.GetStream();
            int puertoRed = ((puerto & 0xFF) << 8) | (puerto >> 8);   // usbmuxd pide el puerto con los bytes invertidos
            await EnviarAsync(s, Plist("Connect",
                $"<key>DeviceID</key><integer>{idDispositivo}</integer><key>PortNumber</key><integer>{puertoRed}</integer>"), ct);
            var resp = await LeerPaqueteAsync(s, ct);
            int codigo = resp.TryGetValue("Number", out var n) ? Convert.ToInt32(n) : -1;
            if (codigo != 0)
            {
                string motivo = codigo switch
                {
                    3 => "el puerto está cerrado en el iPhone (¿la app CamUSB está abierta?)",
                    2 => "el iPhone ya no está conectado",
                    _ => $"código {codigo}"
                };
                throw new IOException($"usbmuxd rechazó la conexión: {motivo}");
            }
            return cliente;
        }
        catch
        {
            cliente.Dispose();
            throw;
        }
    }

    // ------------------------------------------------------------------
    // Detectar iPhones que se conectan y desconectan
    // ------------------------------------------------------------------

    /// <summary>Avisa cada vez que un iPhone se conecta o se desconecta por USB. Se reintenta solo si el servicio no está.</summary>
    public static async Task EscucharAsync(Action<DispositivoUsb> alConectar, Action<int> alDesconectar,
                                           Action<string> alError, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var cliente = new TcpClient();
                await cliente.ConnectAsync(Servidor, PuertoServicio, ct);
                var s = cliente.GetStream();
                await EnviarAsync(s, Plist("Listen"), ct);

                while (!ct.IsCancellationRequested)
                {
                    var p = await LeerPaqueteAsync(s, ct);
                    var tipo = p.TryGetValue("MessageType", out var t) ? t as string : null;
                    if (tipo == "Attached")
                    {
                        var props = p.TryGetValue("Properties", out var pr) ? pr as Dictionary<string, object?> : null;
                        var conexion = props != null && props.TryGetValue("ConnectionType", out var ct2) ? ct2 as string : "USB";
                        if (conexion == "USB")   // ignoramos iPhones vistos por Wi-Fi
                        {
                            var serial = props != null && props.TryGetValue("SerialNumber", out var sn) ? sn as string ?? "" : "";
                            alConectar(new DispositivoUsb(Convert.ToInt32(p["DeviceID"]), serial));
                        }
                    }
                    else if (tipo == "Detached")
                    {
                        alDesconectar(Convert.ToInt32(p["DeviceID"]));
                    }
                }
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                alError(ex is SocketException
                    ? "No encuentro el servicio de Apple (usbmuxd). Instala «Apple Devices» desde la Microsoft Store o iTunes."
                    : ex.Message);
                try { await Task.Delay(3000, ct); } catch { break; }
            }
        }
    }
}
