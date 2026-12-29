using System.Collections.ObjectModel;
using System.IO;
using System.Windows.Input;
using System.Windows.Media.Imaging;

namespace CamUSB;

/// <summary>
/// Parte del ViewModel dedicada a los ajustes de imagen (enfoque, exposición, balance de blancos,
/// espejo, estabilización) y a los efectos de fondo (desenfoque, color, imagen).
/// </summary>
public partial class MainViewModel
{
    // ====================== Utilidades para los deslizadores ======================

    // Cuando el iPhone responde con su estado, no pisamos un control que el usuario acaba de mover
    readonly Dictionary<string, long> _toques = new();
    void Tocar(string clave) => _toques[clave] = Environment.TickCount64;
    bool Reciente(string clave) => _toques.TryGetValue(clave, out var t) && Environment.TickCount64 - t < 700;

    // Los deslizadores generan muchos valores por segundo: se envía el primero al instante
    // y durante 60 ms solo se guarda el último, que se envía al final.
    readonly Dictionary<string, object> _pendiente = new();
    readonly HashSet<string> _enCurso = new();

    void EnviarLimitado(string clave, object mensaje)
    {
        Tocar(clave);
        _pendiente[clave] = mensaje;
        if (!_enCurso.Add(clave)) return;
        _ = EnviarYEsperarAsync(clave);
    }

    async Task EnviarYEsperarAsync(string clave)
    {
        while (_pendiente.TryGetValue(clave, out var m))
        {
            _pendiente.Remove(clave);
            await EnviarAsync(m);
            await Task.Delay(60);
        }
        _enCurso.Remove(clave);
    }

    /// <summary>Cambia una lista de botones solo si hace falta (para que no parpadeen).</summary>
    static void Reconstruir(ObservableCollection<OpcionVm> col, (string Id, string Texto)[] items, string activo)
    {
        bool igual = col.Count == items.Length &&
                     col.Zip(items).All(p => p.First.Id == p.Second.Id && p.First.Activa == (p.Second.Id == activo));
        if (igual) return;
        col.Clear();
        foreach (var (id, texto) in items) col.Add(new OpcionVm { Id = id, Texto = texto, Activa = id == activo });
    }

    /// <summary>Igual que Reconstruir, pero compara también el texto y si el botón está habilitado.</summary>
    static void ReconstruirOpciones(ObservableCollection<OpcionVm> col, List<OpcionVm> nuevas)
    {
        bool igual = col.Count == nuevas.Count &&
                     col.Zip(nuevas).All(p => p.First.Id == p.Second.Id && p.First.Texto == p.Second.Texto &&
                                              p.First.Activa == p.Second.Activa && p.First.Habilitada == p.Second.Habilitada);
        if (igual) return;
        col.Clear();
        foreach (var o in nuevas) col.Add(o);
    }

    // ====================== Enfoque ======================

    bool _enfoqueManualOk;
    bool _enfoqueAuto = true;
    public bool EnfoqueAuto
    {
        get => _enfoqueAuto;
        set
        {
            if (!Set(ref _enfoqueAuto, value)) return;
            OnPropertyChanged(nameof(EnfoqueManualHabilitado));
            if (_actualizando) return;
            Tocar("enfoqueAuto");
            _ = EnviarAsync(new { cmd = "enfoque", auto = value });
        }
    }
    public bool EnfoqueManualHabilitado => !_enfoqueAuto && _enfoqueManualOk;

    double _enfoquePos = 50;   // 0 a 100
    public double EnfoquePos
    {
        get => _enfoquePos;
        set
        {
            if (!Set(ref _enfoquePos, Math.Round(value))) return;
            if (!_actualizando) EnviarLimitado("enfoquePos", new { cmd = "enfoque", pos = _enfoquePos / 100 });
        }
    }

    // ====================== Exposición ======================

    public ObservableCollection<OpcionVm> ModosExposicion { get; } = new();
    string _exposicionModo = "auto";
    public bool EvHabilitado => _exposicionModo == "auto";
    public bool ExposicionManualHabilitada => _exposicionModo == "manual";

    double _ev;
    public double Ev
    {
        get => _ev;
        set
        {
            if (!Set(ref _ev, Math.Round(value, 1))) return;
            OnPropertyChanged(nameof(EvTexto));
            if (!_actualizando) EnviarLimitado("ev", new { cmd = "exposicion", ev = _ev });
        }
    }
    public string EvTexto => $"{(_ev >= 0 ? "+" : "")}{_ev:0.0} EV";

    double _evMin = -3, _evMax = 3;
    public double EvMin { get => _evMin; set => Set(ref _evMin, value); }
    public double EvMax { get => _evMax; set => Set(ref _evMax, value); }

    double _iso = 100, _isoMin = 25, _isoMax = 1600;
    public double IsoMin { get => _isoMin; set => Set(ref _isoMin, value); }
    public double IsoMax { get => _isoMax; set => Set(ref _isoMax, value); }
    public double Iso
    {
        get => _iso;
        set
        {
            if (!Set(ref _iso, Math.Round(value))) return;
            OnPropertyChanged(nameof(IsoTexto));
            if (!_actualizando) EnviarLimitado("iso", new { cmd = "exposicion", iso = _iso });
        }
    }
    public string IsoTexto => $"ISO {(int)_iso}";

    // El obturador se elige en una escala de valores fijos: 1/30, 1/60, 1/120...
    static readonly int[] Obturadores = { 30, 60, 120, 250, 500, 1000, 2000 };
    double _obturadorIdx = 1;
    public double ObturadorIdx
    {
        get => _obturadorIdx;
        set
        {
            if (!Set(ref _obturadorIdx, Math.Round(value))) return;
            OnPropertyChanged(nameof(ObturadorTexto));
            if (!_actualizando) EnviarLimitado("obturador", new { cmd = "exposicion", obturador = Obturadores[(int)_obturadorIdx] });
        }
    }
    public string ObturadorTexto => $"1/{Obturadores[Math.Clamp((int)_obturadorIdx, 0, Obturadores.Length - 1)]} s";

    // ====================== Balance de blancos ======================

    bool _wbManualOk;
    bool _wbAuto = true;
    public bool WbAuto
    {
        get => _wbAuto;
        set
        {
            if (!Set(ref _wbAuto, value)) return;
            OnPropertyChanged(nameof(KelvinHabilitado));
            if (_actualizando) return;
            Tocar("wbAuto");
            _ = EnviarAsync(new { cmd = "balance", auto = value });
        }
    }
    public bool KelvinHabilitado => !_wbAuto && _wbManualOk;

    double _kelvin = 5000;
    public double Kelvin
    {
        get => _kelvin;
        set
        {
            if (!Set(ref _kelvin, Math.Round(value / 50) * 50)) return;
            OnPropertyChanged(nameof(KelvinTexto));
            if (!_actualizando) EnviarLimitado("kelvin", new { cmd = "balance", kelvin = _kelvin });
        }
    }
    public string KelvinTexto => $"{(int)_kelvin} K";

    // ====================== Espejo y estabilización ======================

    bool _espejo;
    public bool Espejo
    {
        get => _espejo;
        set
        {
            if (!Set(ref _espejo, value) || _actualizando) return;
            Tocar("espejo");
            _ = EnviarAsync(new { cmd = "espejo", on = value });
        }
    }

    bool _estabilizacion;
    public bool Estabilizacion
    {
        get => _estabilizacion;
        set
        {
            if (!Set(ref _estabilizacion, value) || _actualizando) return;
            Tocar("estabilizacion");
            _ = EnviarAsync(new { cmd = "estabilizacion", on = value });
        }
    }

    // ====================== Fondo ======================

    public ObservableCollection<OpcionVm> ModosFondo { get; } = new();
    public ObservableCollection<OpcionVm> ColoresFondo { get; } = new();
    public ObservableCollection<OpcionVm> CalidadesFondo { get; } = new();
    string _fondoModo = "ninguno";
    public bool IntensidadHabilitada => _fondoModo == "desenfoque";
    public bool ColorFondoHabilitado => _fondoModo == "color";
    public bool EfectoActivo => _fondoModo != "ninguno";

    double _intensidad = 60;   // 0 a 100
    public double Intensidad
    {
        get => _intensidad;
        set
        {
            if (!Set(ref _intensidad, Math.Round(value))) return;
            OnPropertyChanged(nameof(IntensidadTexto));
            if (!_actualizando) EnviarLimitado("intensidad", new { cmd = "fondo", intensidad = _intensidad / 100 });
        }
    }
    public string IntensidadTexto => $"{(int)_intensidad} %";

    bool _hayImagenFondo;
    public string ImagenFondoTexto => _hayImagenFondo ? "Imagen cargada" : "Sin imagen";

    // ====================== Encuadre (recorte del cuadro) ======================

    public ObservableCollection<OpcionVm> ModosRecorte { get; } = new();
    string _recorteRelacion = "original";
    public bool RecorteHabilitado => _recorteRelacion != "original";

    double _recorteX;   // -100 a 100
    public double RecorteX
    {
        get => _recorteX;
        set
        {
            if (!Set(ref _recorteX, Math.Round(value))) return;
            OnPropertyChanged(nameof(RecorteXTexto));
            if (!_actualizando) EnviarLimitado("recorteX", new { cmd = "recorte", x = _recorteX / 100 });
        }
    }
    public string RecorteXTexto => _recorteX == 0 ? "centro" : _recorteX < 0 ? $"izq. {-(int)_recorteX}" : $"der. {(int)_recorteX}";

    double _recorteY;   // -100 a 100
    public double RecorteY
    {
        get => _recorteY;
        set
        {
            if (!Set(ref _recorteY, Math.Round(value))) return;
            OnPropertyChanged(nameof(RecorteYTexto));
            if (!_actualizando) EnviarLimitado("recorteY", new { cmd = "recorte", y = _recorteY / 100 });
        }
    }
    public string RecorteYTexto => _recorteY == 0 ? "centro" : _recorteY < 0 ? $"arriba {-(int)_recorteY}" : $"abajo {(int)_recorteY}";

    public ICommand ElegirRecorteCommand { get; private set; } = null!;
    public ICommand CentrarRecorteCommand { get; private set; } = null!;

    public ICommand ElegirExposicionCommand { get; private set; } = null!;
    public ICommand ElegirFondoCommand { get; private set; } = null!;
    public ICommand ElegirColorFondoCommand { get; private set; } = null!;
    public ICommand ElegirCalidadFondoCommand { get; private set; } = null!;
    public ICommand ElegirImagenFondoCommand { get; private set; } = null!;

    void IniciarImagenYFondo()
    {
        ElegirExposicionCommand = new RelayCommand(p => { Tocar("exposicion"); _ = EnviarAsync(new { cmd = "exposicion", modo = p as string }); },
                                                   _ => ControlConectado);
        ElegirFondoCommand = new RelayCommand(p => { Tocar("fondoModo"); _ = EnviarAsync(new { cmd = "fondo", modo = p as string }); },
                                              _ => ControlConectado);
        ElegirColorFondoCommand = new RelayCommand(p => { Tocar("fondoColor"); _ = EnviarAsync(new { cmd = "fondo", modo = "color", color = p as string }); },
                                                   _ => ControlConectado);
        ElegirCalidadFondoCommand = new RelayCommand(p => { Tocar("fondoCalidad"); _ = EnviarAsync(new { cmd = "fondo", calidad = p as string }); },
                                                     _ => ControlConectado);
        ElegirImagenFondoCommand = new RelayCommand(_ => ElegirImagenFondo(), _ => ControlConectado);
        ElegirRecorteCommand = new RelayCommand(p => { Tocar("recorteModo"); _ = EnviarAsync(new { cmd = "recorte", relacion = p as string }); },
                                                _ => ControlConectado);
        CentrarRecorteCommand = new RelayCommand(_ =>
        {
            RecorteX = 0; RecorteY = 0;   // los deslizadores ya envían el cambio
        }, _ => ControlConectado && RecorteHabilitado);
    }

    /// <summary>Elige una imagen, la reduce y se la manda al iPhone para usarla de fondo.</summary>
    void ElegirImagenFondo()
    {
        var dialogo = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Elige la imagen de fondo",
            Filter = "Imágenes|*.jpg;*.jpeg;*.png;*.bmp"
        };
        if (dialogo.ShowDialog() != true) return;
        try
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.UriSource = new Uri(dialogo.FileName);
            bmp.DecodePixelWidth = 1280;                 // no hace falta más: se ajusta al cuadro del video
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.EndInit();
            bmp.Freeze();

            var codificador = new JpegBitmapEncoder { QualityLevel = 85 };
            codificador.Frames.Add(BitmapFrame.Create(bmp));
            using var ms = new MemoryStream();
            codificador.Save(ms);

            _ = EnviarAsync(new { cmd = "fondoImagen", datos = Convert.ToBase64String(ms.ToArray()) });
            _ = EnviarAsync(new { cmd = "fondo", modo = "imagen" });
            Anotar($"Imagen de fondo enviada al iPhone ({ms.Length / 1024} KB)");
        }
        catch (Exception ex)
        {
            Anotar($"No pude usar esa imagen: {ex.Message}");
        }
    }

    // ====================== Copiar el estado del iPhone a la pantalla ======================

    /// <summary>Se llama desde AlRecibirEstado (con _actualizando en true, así no se reenvía nada).</summary>
    void AplicarEstadoImagen(EstadoIphone e)
    {
        var i = e.Imagen;
        var f = e.Fondo;

        // ---- Imagen ----
        _enfoqueManualOk = i.EnfoqueManualOk;
        _wbManualOk = i.WbManualOk;
        EvMin = i.EvMin; EvMax = i.EvMax;
        IsoMin = i.IsoMin; IsoMax = i.IsoMax;

        if (!Reciente("enfoqueAuto")) EnfoqueAuto = i.EnfoqueAuto;
        if (!Reciente("enfoquePos")) EnfoquePos = Math.Round(i.Enfoque * 100);
        if (!Reciente("ev")) Ev = i.Ev;
        if (!Reciente("iso")) Iso = i.Iso;
        if (!Reciente("obturador")) ObturadorIdx = Math.Max(0, Array.IndexOf(Obturadores, i.Obturador));
        if (!Reciente("wbAuto")) WbAuto = i.WbAuto;
        if (!Reciente("kelvin")) Kelvin = i.Kelvin;
        if (!Reciente("espejo")) Espejo = i.Espejo;
        if (!Reciente("estabilizacion")) Estabilizacion = i.Estabilizacion;

        _exposicionModo = i.Exposicion;   // opciones de un clic: siempre se copian tal cual
        Reconstruir(ModosExposicion, new[] { ("auto", "Automática"), ("bloqueada", "Bloqueada"), ("manual", "Manual") }, _exposicionModo);
        OnPropertyChanged(nameof(EnfoqueManualHabilitado));
        OnPropertyChanged(nameof(KelvinHabilitado));
        OnPropertyChanged(nameof(EvHabilitado));
        OnPropertyChanged(nameof(ExposicionManualHabilitada));

        // ---- Encuadre ----
        var r = e.Recorte;
        _recorteRelacion = r.Relacion;
        if (!Reciente("recorteX")) RecorteX = Math.Round(r.X * 100);
        if (!Reciente("recorteY")) RecorteY = Math.Round(r.Y * 100);
        Reconstruir(ModosRecorte, new[]
        {
            ("original", "Original"), ("1:1", "1:1  Cuadrado"), ("4:5", "4:5"), ("4:3", "4:3"),
            ("3:4", "3:4"), ("9:16", "9:16  Vertical"), ("16:9", "16:9")
        }, _recorteRelacion);
        OnPropertyChanged(nameof(RecorteHabilitado));

        // ---- Fondo ----
        _fondoModo = f.Modo;
        if (!Reciente("intensidad")) Intensidad = Math.Round(f.Intensidad * 100);
        _hayImagenFondo = f.HayImagen;
        Reconstruir(ModosFondo, new[] { ("ninguno", "Ninguno"), ("desenfoque", "Desenfoque"), ("color", "Color"), ("imagen", "Imagen") }, _fondoModo);
        Reconstruir(ColoresFondo, new[] { ("#00FF00", "Verde"), ("#0000FF", "Azul"), ("#000000", "Negro"), ("#FFFFFF", "Blanco") },
                    f.Color.ToUpperInvariant());
        Reconstruir(CalidadesFondo, new[] { ("rapida", "Rápida"), ("equilibrada", "Equilibrada"), ("alta", "Alta") }, f.Calidad);
        OnPropertyChanged(nameof(IntensidadHabilitada));
        OnPropertyChanged(nameof(ColorFondoHabilitado));
        OnPropertyChanged(nameof(EfectoActivo));
        OnPropertyChanged(nameof(ImagenFondoTexto));
    }
}
