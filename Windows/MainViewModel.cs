using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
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
public partial class MainViewModel : INotifyPropertyChanged, IDisposable
{
    // ====================== CONFIGURACIÓN (puertos) ======================
    const int PuertoVideoIphone = 5000;     // puerto de video de la app del iPhone
    const int PuertoControlIphone = 5001;   // puerto de control de la app del iPhone
    const int PuertoLocalObs = 5000;        // puerto local al que se conecta OBS: tcp://127.0.0.1:5000
    const int PuertoAudioIphone = 5002;     // puerto de audio de la app del iPhone
    const int PuertoLocalAudio = 5002;      // puerto local del audio para OBS: tcp://127.0.0.1:5002

    // ====================== Estado interno ======================
    readonly Dispatcher _ui = Application.Current.Dispatcher;
    readonly CancellationTokenSource _cts = new();
    readonly RelayVideo _relay = new();
    readonly AudioRelay _audio = new();
    readonly VistaPreviaFfmpeg _previa = new();
    TcpClient? _audioUp;                             // conexión de audio con el iPhone
    bool _audioConectado;
    readonly byte[] _bufferUi = new byte[VistaPreviaFfmpeg.Ancho * VistaPreviaFfmpeg.Alto * 3];
    int _pintando;                                   // 1 mientras la ventana dibuja un cuadro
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
    readonly DispatcherTimer _relojNivel = new() { Interval = TimeSpan.FromMilliseconds(80) };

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

    // ---- Vista previa ----
    /// <summary>Imagen que se dibuja en la ventana (se reutiliza: solo cambian sus píxeles).</summary>
    public WriteableBitmap VistaPrevia { get; } =
        new(VistaPreviaFfmpeg.Ancho, VistaPreviaFfmpeg.Alto, 96, 96, PixelFormats.Bgr24, null);

    bool _hayImagen;
    public bool HayImagen { get => _hayImagen; set { if (Set(ref _hayImagen, value)) OnPropertyChanged(nameof(SinImagen)); } }
    public bool SinImagen => !_hayImagen;

    string _mensajePrevia = "Pulsa «Iniciar transmisión» para ver la imagen aquí";
    public string MensajePrevia { get => _mensajePrevia; set => Set(ref _mensajePrevia, value); }

    bool _mostrarPrevia = true;
    public bool MostrarPrevia
    {
        get => _mostrarPrevia;
        set
        {
            if (!Set(ref _mostrarPrevia, value)) return;
            if (!_quiereTransmitir) return;
            if (value) IniciarPrevia(); else DetenerPrevia();
        }
    }

    // ---- Audio ----
    bool _audioActivo = true;
    public bool AudioActivo
    {
        get => _audioActivo;
        set
        {
            if (!Set(ref _audioActivo, value)) return;
            if (!value) { try { _audioUp?.Dispose(); } catch { } }   // cortamos el audio al instante
            OnPropertyChanged(nameof(AudioTexto));
        }
    }

    double _retrasoAudio = 300;
    public double RetrasoAudio
    {
        get => _retrasoAudio;
        set
        {
            if (!Set(ref _retrasoAudio, Math.Round(value))) return;
            _audio.RetrasoMs = (int)_retrasoAudio;
            OnPropertyChanged(nameof(RetrasoAudioTexto));
        }
    }
    public string RetrasoAudioTexto => $"{(int)_retrasoAudio} ms";

    double _nivelAudio;
    public double NivelAudio { get => _nivelAudio; set => Set(ref _nivelAudio, value); }

    public string AudioTexto => !_audioActivo ? "Audio desactivado"
        : _audioConectado ? "Recibiendo audio del iPhone"
        : "Se activa al iniciar la transmisión";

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

        IniciarImagenYFondo();   // comandos de imagen y efectos de fondo (MainViewModel.Imagen.cs)
        IniciarCamaraVirtual();  // cámara virtual de Windows (MainViewModel.CamaraVirtual.cs)

        _relay.Mensaje += Anotar;
        _audio.Mensaje += Anotar;
        _audio.RetrasoMs = (int)_retrasoAudio;
        _previa.Mensaje += Anotar;
        _previa.CuadroListo += AlLlegarCuadro;
        _previa.Terminado += () => _ui.BeginInvoke(() =>
        {
            HayImagen = false;
            if (_quiereTransmitir && _mostrarPrevia) MensajePrevia = "La vista previa se detuvo (mira el registro)";
        });
        _relay.ClientesCambiaron += n => _ui.BeginInvoke(() => ObsTexto = n == 0 ? "ninguno conectado" : $"{n} conexión(es) de video");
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

        try
        {
            _audio.IniciarServidor(PuertoLocalAudio);
            Anotar($"Audio listo para OBS en tcp://127.0.0.1:{PuertoLocalAudio} (formato wav)");
        }
        catch (Exception ex)
        {
            Anotar($"No pude abrir el puerto {PuertoLocalAudio} para el audio: {ex.Message}");
        }

        // Medidor de nivel del audio: sube con el sonido y baja poco a poco
        _relojNivel.Tick += (_, _) =>
        {
            double nuevo = Math.Sqrt(_audio.TomarPico() / 32768.0) * 100;
            NivelAudio = Math.Max(nuevo, NivelAudio * 0.85);
        };
        _relojNivel.Start();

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
        _ = SupervisarAudioAsync(d, _sesion.Token);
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

    // ====================== Audio ======================

    /// <summary>
    /// Mientras se transmite y el audio está activado, mantiene abierta la conexión de audio con el iPhone
    /// (eso enciende su micrófono). Si no, la cierra.
    /// </summary>
    async Task SupervisarAudioAsync(DispositivoUsb d, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            if (_audioActivo && _quiereTransmitir && ControlConectado)
            {
                TcpClient? up = null;
                try
                {
                    up = await UsbMux.ConectarAsync(d.Id, PuertoAudioIphone, ct);
                    _audioUp = up;
                    _ui.BeginInvoke(() => { _audioConectado = true; OnPropertyChanged(nameof(AudioTexto)); });
                    await _audio.LeerAsync(up, ct);
                }
                catch (OperationCanceledException) { break; }
                catch { /* el iPhone aún no abrió el puerto: se reintenta */ }
                finally
                {
                    up?.Dispose();
                    _audioUp = null;
                    _ui.BeginInvoke(() => { _audioConectado = false; OnPropertyChanged(nameof(AudioTexto)); });
                }
            }
            try { await Task.Delay(1000, ct); } catch { break; }
        }
    }

    // ====================== Vista previa ======================

    void IniciarPrevia()
    {
        HayImagen = false;
        MensajePrevia = "Conectando con la imagen…";
        if (!_previa.Iniciar(PuertoLocalObs))
        {
            MensajePrevia = "Para ver la vista previa instala FFmpeg:\nwinget install Gyan.FFmpeg\ny vuelve a abrir esta app.";
            Anotar("No encuentro FFmpeg: la vista previa no está disponible");
        }
    }

    void DetenerPrevia()
    {
        _previa.Detener();
        HayImagen = false;
        MensajePrevia = "Pulsa «Iniciar transmisión» para ver la imagen aquí";
    }

    /// <summary>Llega un cuadro decodificado: se dibuja en la ventana (si la ventana va atrasada, se salta).</summary>
    void AlLlegarCuadro(byte[] cuadro)
    {
        if (Interlocked.Exchange(ref _pintando, 1) == 1) return;   // aún dibujando el anterior
        Buffer.BlockCopy(cuadro, 0, _bufferUi, 0, _bufferUi.Length);
        _ui.BeginInvoke(() =>
        {
            VistaPrevia.WritePixels(new Int32Rect(0, 0, VistaPreviaFfmpeg.Ancho, VistaPreviaFfmpeg.Alto),
                                    _bufferUi, VistaPreviaFfmpeg.Ancho * 3, 0);
            if (!_hayImagen) HayImagen = true;
            Interlocked.Exchange(ref _pintando, 0);
        });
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
        AplicarEstadoImagen(e);   // enfoque, exposición, balance de blancos y fondo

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
            DetenerPrevia();
            _ = EnviarAsync(new { cmd = "transmitir", on = false });
        }
        else
        {
            _quiereTransmitir = true;
            _ultimoOn = DateTime.Now;
            if (_mostrarPrevia) IniciarPrevia();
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
        _relojNivel.Stop();
        CerrarUpstream();
        try { _audioUp?.Dispose(); } catch { }
        _previa.Dispose();
        _camV.Dispose();
        _control?.Dispose();
        _relay.Dispose();
        _audio.Dispose();
    }
}
