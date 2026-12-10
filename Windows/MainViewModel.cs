using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace CamUSB;

/// <summary>Un botón de opción (un lente, una resolución, un valor de fps).</summary>
public class OpcionVm
{
    public string Id { get; init; } = "";
    public string Texto { get; init; } = "";
    public bool Activa { get; init; }          // se pinta de azul
    public bool Habilitada { get; init; } = true;   // false = apagado (el iPhone no lo soporta)
}

/// <summary>Comando sencillo para enlazar botones de la ventana con código.</summary>
public class RelayCommand : ICommand
{
    readonly Action<object?> _accion;
    readonly Func<object?, bool>? _puede;
    public RelayCommand(Action<object?> accion, Func<object?, bool>? puede = null) { _accion = accion; _puede = puede; }
    public bool CanExecute(object? p) => _puede?.Invoke(p) ?? true;
    public void Execute(object? p) => _accion(p);
    public event EventHandler? CanExecuteChanged
    {
        add => CommandManager.RequerySuggested += value;
        remove => CommandManager.RequerySuggested -= value;
    }
}

/// <summary>
/// Cerebro de la ventana: detecta el iPhone por USB, mantiene el canal de control,
/// reenvía el video a OBS y expone todo lo que la pantalla muestra.
/// </summary>
public class MainViewModel : INotifyPropertyChanged, IDisposable
{
    // ====================== CONFIGURACIÓN (puertos) ======================
    const int PuertoVideoIphone = 5000;     // puerto de video de la app del iPhone
    const int PuertoControlIphone = 5001;   // puerto de control de la app del iPhone
    const int PuertoLocalObs = 5000;        // puerto local al que se conecta OBS: tcp://127.0.0.1:5000

    // ====================== Estado interno ======================
    readonly Dispatcher _ui = Application.Current.Dispatcher;
    readonly CancellationTokenSource _cts = new();
    readonly RelayVideo _relay = new();
    readonly List<DispositivoUsb> _vistos = new();   // iPhones conectados por USB
    DispositivoUsb? _dispositivo;                    // el que estamos usando
    CancellationTokenSource? _sesion;                // vive mientras usemos ese iPhone
    ControlIphone? _control;
    TcpClient? _upstream;                            // conexión de video con el iPhone
    bool _conectandoUpstream;
    bool _quiereTransmitir;                          // el usuario pulsó "Iniciar transmisión"
    DateTime _ultimoOn = DateTime.MinValue;
    EstadoIphone? _estado;
    bool _actualizando;                              // true mientras copiamos el estado a la pantalla
    long _bytesAnteriores;
    readonly DispatcherTimer _reloj = new() { Interval = TimeSpan.FromSeconds(1) };

    static readonly Brush Verde = new SolidColorBrush(Color.FromRgb(0x25, 0xD3, 0x66));
    static readonly Brush Gris = new SolidColorBrush(Color.FromRgb(0x5B, 0x7C, 0x88));
    static readonly Brush Rojo = new SolidColorBrush(Color.FromRgb(0xFF, 0x3B, 0x30));

    // ====================== Lo que muestra la ventana ======================
    string _estadoUsb = "Buscando iPhone por USB…";
    public string EstadoUsb { get => _estadoUsb; set => Set(ref _estadoUsb, value); }

    Brush _puntoUsb = Gris;
    public Brush PuntoUsb { get => _puntoUsb; set => Set(ref _puntoUsb, value); }

    bool _controlConectado;
    public bool ControlConectado
    {
        get => _controlConectado;
        set { if (Set(ref _controlConectado, value)) { OnPropertyChanged(nameof(ControlTexto)); OnPropertyChanged(nameof(PuntoControl)); } }
    }
    public string ControlTexto => ControlConectado ? "App del iPhone conectada" : "Abre la app CamUSB en el iPhone";
    public Brush PuntoControl => ControlConectado ? Verde : Gris;

    string _conexionTexto = "—";
    public string ConexionTexto { get => _conexionTexto; set => Set(ref _conexionTexto, value); }
    string _bateriaTexto = "—";
    public string BateriaTexto { get => _bateriaTexto; set => Set(ref _bateriaTexto, value); }
    string _temperaturaTexto = "—";
    public string TemperaturaTexto { get => _temperaturaTexto; set => Set(ref _temperaturaTexto, value); }
    string _orientacionTexto = "—";
    public string OrientacionTexto { get => _orientacionTexto; set => Set(ref _orientacionTexto, value); }
    string _videoTexto = "Sin video";
    public string VideoTexto { get => _videoTexto; set => Set(ref _videoTexto, value); }
    string _obsTexto = "ninguno conectado";
    public string ObsTexto { get => _obsTexto; set => Set(ref _obsTexto, value); }

    public string TextoBotonTransmision => _quiereTransmitir ? "Detener transmisión" : "Iniciar transmisión";
    public bool Transmitiendo => _quiereTransmitir;

    public string TextoFlash => _estado?.Flash == true ? "Flash: encendido" : "Flash: apagado";
    public bool FlashDisponible => _estado?.FlashDisponible == true;

    double _mbps = 8;
    public double Mbps
    {
        get => _mbps;
        set
        {
            if (!Set(ref _mbps, Math.Round(value))) return;
            OnPropertyChanged(nameof(MbpsTexto));
            if (!_actualizando && ControlConectado) _ = EnviarAsync(new { cmd = "bitrate", valor = (int)_mbps });
        }
    }
    public string MbpsTexto => $"{(int)_mbps} Mbps";

    public ObservableCollection<OpcionVm> Lentes { get; } = new();
    public ObservableCollection<OpcionVm> Resoluciones { get; } = new();
    public ObservableCollection<OpcionVm> FpsOpciones { get; } = new();
    public ObservableCollection<string> Registro { get; } = new();

    // ====================== Comandos (botones) ======================
    public ICommand AlternarTransmisionCommand { get; }
    public ICommand ElegirLenteCommand { get; }
    public ICommand FlashCommand { get; }
    public ICommand ElegirResolucionCommand { get; }
    public ICommand ElegirFpsCommand { get; }
    public ICommand CopiarOpcionesCommand { get; }

    public MainViewModel()
    {
        AlternarTransmisionCommand = new RelayCommand(_ => AlternarTransmision(), _ => ControlConectado || _quiereTransmitir);
        ElegirLenteCommand = new RelayCommand(p => _ = EnviarAsync(new { cmd = "lente", id = p as string }), _ => ControlConectado);
        FlashCommand = new RelayCommand(_ => _ = EnviarAsync(new { cmd = "flash", on = !(_estado?.Flash ?? false) }),
                                        _ => ControlConectado && FlashDisponible);
        ElegirResolucionCommand = new RelayCommand(p => _ = EnviarAsync(new { cmd = "resolucion", valor = p as string }), _ => ControlConectado);
        ElegirFpsCommand = new RelayCommand(p => _ = EnviarAsync(new { cmd = "fps", valor = int.TryParse(p as string, out var f) ? f : 30 }),
                                            _ => ControlConectado);
        CopiarOpcionesCommand = new RelayCommand(_ =>
        {
            Clipboard.SetText("fflags=nobuffer flags=low_delay probesize=32 analyzeduration=0");
            Anotar("Opciones de FFmpeg copiadas al portapapeles");
        });

        _relay.Mensaje += Anotar;
        _relay.ClientesCambiaron += n => _ui.BeginInvoke(() => ObsTexto = n == 0 ? "ninguno conectado" : $"{n} conectado(s)");
    }

    /// <summary>Arranca todo: relay para OBS, detección de iPhones y reloj de estadísticas.</summary>
    public void Iniciar()
    {
        try
        {
            _relay.IniciarServidor(PuertoLocalObs);
            Anotar($"Listo para OBS en tcp://127.0.0.1:{PuertoLocalObs}");
        }
        catch (Exception ex)
        {
            Anotar($"No pude abrir el puerto {PuertoLocalObs} (¿sigue abierto iproxy?): {ex.Message}");
        }

        _ = UsbMux.EscucharAsync(
            d => _ui.BeginInvoke(() => AlConectarUsb(d)),
            id => _ui.BeginInvoke(() => AlDesconectarUsb(id)),
            msg => _ui.BeginInvoke(() => { EstadoUsb = msg; PuntoUsb = Rojo; }),
            _cts.Token);

        // Una vez por segundo calculamos cuántos Mbps llegan del iPhone
        _reloj.Tick += (_, _) =>
        {
            long total = Interlocked.Read(ref _relay.BytesTotales);
            double mbps = (total - _bytesAnteriores) * 8 / 1_000_000.0;
            _bytesAnteriores = total;
            VideoTexto = mbps > 0.05 ? $"Video: {mbps:0.0} Mbps" : "Sin video";
        };
        _reloj.Start();
    }

    // ====================== Detección USB ======================

    void AlConectarUsb(DispositivoUsb d)
    {
        if (_vistos.Any(x => x.Id == d.Id)) return;
        _vistos.Add(d);
        Anotar($"iPhone detectado por USB ({d.Serial})");
        if (_dispositivo == null) Usar(d);
    }

    void AlDesconectarUsb(int id)
    {
        _vistos.RemoveAll(x => x.Id == id);
        if (_dispositivo?.Id != id) return;
        Anotar("iPhone desconectado");
        Usar(_vistos.FirstOrDefault());   // si había otro iPhone, pasamos a ese
    }

    /// <summary>Cambia el iPhone en uso (o ninguno) y arranca su canal de control.</summary>
    void Usar(DispositivoUsb? d)
    {
        _sesion?.Cancel();
        CerrarUpstream();
        _dispositivo = d;
        LimpiarEstado();
        if (d == null)
        {
            EstadoUsb = "Esperando un iPhone por USB…";
            PuntoUsb = Gris;
            return;
        }
        EstadoUsb = "iPhone conectado por USB";
        PuntoUsb = Verde;
        _sesion = new CancellationTokenSource();
        _ = SupervisarControlAsync(d, _sesion.Token);
    }

    // ====================== Canal de control ======================

    /// <summary>Mantiene el canal de control abierto: si la app del iPhone no está lista, reintenta cada 2 s.</summary>
    async Task SupervisarControlAsync(DispositivoUsb d, CancellationToken ct)
    {
        bool avisado = false;
        while (!ct.IsCancellationRequested)
        {
            var control = new ControlIphone();
            var cierre = new TaskCompletionSource();
            control.EstadoRecibido += e => _ui.BeginInvoke(() => AlRecibirEstado(e));
            control.Desconectado += () => cierre.TrySetResult();
            try
            {
                await control.ConectarAsync(d.Id, PuertoControlIphone, ct);
                _control = control;
                avisado = false;
                _ui.BeginInvoke(() => { ControlConectado = true; Anotar("Control conectado con la app del iPhone"); });
                using (ct.Register(() => cierre.TrySetResult())) await cierre.Task;
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                if (!avisado) { Anotar($"Esperando a la app del iPhone… ({ex.Message})"); avisado = true; }
            }
            finally
            {
                control.Dispose();
                _control = null;
                CerrarUpstream();
                _ui.BeginInvoke(() => { if (!ct.IsCancellationRequested) { ControlConectado = false; LimpiarEstado(); } });
            }
            try { await Task.Delay(2000, ct); } catch { break; }
        }
    }

    async Task EnviarAsync(object comando)
    {
        var c = _control;
        if (c == null) return;
        try { await c.EnviarAsync(comando); }
        catch (Exception ex) { Anotar($"No pude enviar la orden: {ex.Message}"); }
    }

    /// <summary>Llega el estado completo del iPhone: lo copiamos a la pantalla.</summary>
    void AlRecibirEstado(EstadoIphone e)
    {
        _estado = e;
        _actualizando = true;

        ConexionTexto = e.Conexion switch
        {
            "detenido" => "Detenido",
            "esperando" => "Esperando a la PC",
            "envivo" => "Transmitiendo",
            "sinPermiso" => "El iPhone no dio permiso de cámara",
            "errorRed" => "Error de red en el iPhone",
            _ => e.Conexion
        };
        BateriaTexto = e.Bateria >= 0 ? $"{(int)Math.Round(e.Bateria * 100)} %" : "—";
        TemperaturaTexto = e.Termico switch
        {
            "nominal" => "Normal",
            "fair" => "Tibia",
            "serious" => "Caliente (puede bajar la calidad)",
            "critical" => "Crítica",
            _ => e.Termico
        };
        OrientacionTexto = e.Orientacion == "vertical" ? "Vertical" : e.Orientacion == "horizontal" ? "Horizontal" : "—";
        Mbps = e.Mbps;

        Lentes.Clear();
        foreach (var l in e.Lentes) Lentes.Add(new OpcionVm { Id = l.Id, Texto = l.Etiqueta, Activa = l.Id == e.Lente });

        Resoluciones.Clear();
        foreach (var r in new[] { "720p", "1080p", "4K" })
        {
            bool ok = e.Disponibilidad.Count == 0 || (e.Disponibilidad.TryGetValue(r, out var fs) && fs.Length > 0);
            Resoluciones.Add(new OpcionVm { Id = r, Texto = r, Activa = r == e.Resolucion, Habilitada = ok });
        }

        FpsOpciones.Clear();
        foreach (var f in new[] { 24, 30, 60 })
        {
            bool ok = e.Disponibilidad.Count == 0 ||
                      (e.Disponibilidad.TryGetValue(e.Resolucion, out var lista) && lista.Contains(f));
            FpsOpciones.Add(new OpcionVm { Id = f.ToString(), Texto = f.ToString(), Activa = f == e.Fps, Habilitada = ok });
        }

        _actualizando = false;
        OnPropertyChanged(nameof(TextoFlash));
        OnPropertyChanged(nameof(FlashDisponible));
        ReaccionarATransmision();
        CommandManager.InvalidateRequerySuggested();
    }

    void LimpiarEstado()
    {
        _estado = null;
        ConexionTexto = "—"; BateriaTexto = "—"; TemperaturaTexto = "—"; OrientacionTexto = "—";
        Lentes.Clear(); Resoluciones.Clear(); FpsOpciones.Clear();
        OnPropertyChanged(nameof(TextoFlash));
        OnPropertyChanged(nameof(FlashDisponible));
    }

    // ====================== Transmisión ======================

    void AlternarTransmision()
    {
        if (_quiereTransmitir)
        {
            _quiereTransmitir = false;
            CerrarUpstream();
            _ = EnviarAsync(new { cmd = "transmitir", on = false });
        }
        else
        {
            _quiereTransmitir = true;
            _ultimoOn = DateTime.Now;
            _ = EnviarAsync(new { cmd = "transmitir", on = true });
        }
        OnPropertyChanged(nameof(TextoBotonTransmision));
        OnPropertyChanged(nameof(Transmitiendo));
        CommandManager.InvalidateRequerySuggested();
    }

    /// <summary>Según lo que diga el iPhone, hace lo necesario para que el video fluya hacia OBS.</summary>
    void ReaccionarATransmision()
    {
        if (!_quiereTransmitir || _estado == null) return;
        switch (_estado.Conexion)
        {
            case "detenido":   // el iPhone no está transmitiendo: se lo pedimos (como máximo cada 2 s)
                if ((DateTime.Now - _ultimoOn).TotalSeconds > 2)
                {
                    _ultimoOn = DateTime.Now;
                    _ = EnviarAsync(new { cmd = "transmitir", on = true });
                }
                break;
            case "esperando":  // el iPhone ya espera: abrimos el video
                IniciarUpstream();
                break;
        }
    }

    /// <summary>Abre la conexión de video con el iPhone y reenvía todo a OBS hasta que se corte.</summary>
    void IniciarUpstream()
    {
        if (_upstream != null || _conectandoUpstream || _dispositivo == null || _sesion == null) return;
        _conectandoUpstream = true;
        var dispositivo = _dispositivo;
        var ct = _sesion.Token;

        _ = Task.Run(async () =>
        {
            TcpClient? up = null;
            try
            {
                // El iPhone tarda un instante en abrir su puerto: reintentamos unas veces
                for (int i = 0; i < 10 && up == null; i++)
                {
                    try { up = await UsbMux.ConectarAsync(dispositivo.Id, PuertoVideoIphone, ct); }
                    catch (OperationCanceledException) { throw; }
                    catch { await Task.Delay(300, ct); }
                }
                if (up == null) { Anotar("No pude abrir el video del iPhone"); return; }
                _upstream = up;
                Anotar("Video del iPhone conectado");
                await _relay.ReenviarAsync(up, ct);
                Anotar("El iPhone dejó de enviar video");
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { Anotar($"Video: {ex.Message}"); }
            finally
            {
                up?.Dispose();
                _upstream = null;
                _conectandoUpstream = false;
                _ui.BeginInvoke(ReaccionarATransmision);   // si seguimos queriendo transmitir, se reconecta
            }
        });
    }

    void CerrarUpstream()
    {
        try { _upstream?.Dispose(); } catch { }
    }

    // ====================== Utilidades ======================

    public void Anotar(string mensaje)
    {
        _ui.BeginInvoke(() =>
        {
            Registro.Add($"{DateTime.Now:HH:mm:ss}  {mensaje}");
            while (Registro.Count > 200) Registro.RemoveAt(0);
        });
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    void OnPropertyChanged([CallerMemberName] string? n = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(n));
    bool Set<T>(ref T campo, T valor, [CallerMemberName] string? n = null)
    {
        if (EqualityComparer<T>.Default.Equals(campo, valor)) return false;
        campo = valor;
        OnPropertyChanged(n);
        return true;
    }

    public void Dispose()
    {
        _cts.Cancel();
        _sesion?.Cancel();
        _reloj.Stop();
        CerrarUpstream();
        _control?.Dispose();
        _relay.Dispose();
    }
}
