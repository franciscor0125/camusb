using System.Collections.ObjectModel;
using System.Windows.Input;

namespace CamUSB;

/// <summary>Parte del ViewModel dedicada a la cámara virtual de Windows.</summary>
public partial class MainViewModel
{
    readonly CamaraVirtual _camV = new();
    bool _camVActiva;
    string _camVTamano = "1280x720";

    public bool CamVDisponible => CamaraVirtual.DllDisponible;
    public string CamVAviso => CamVDisponible
        ? ""
        : "Esta versión de la app no incluye la cámara virtual (no se pudo compilar en GitHub). " +
          "Revisa en Actions que el paso «Compilar la cámara virtual» haya salido en verde.";

    public string TextoBotonCamV => _camVActiva ? "Desactivar cámara virtual" : "Activar cámara virtual";

    string _camVTexto = "Desactivada";
    public string CamVTexto { get => _camVTexto; set => Set(ref _camVTexto, value); }

    public ObservableCollection<OpcionVm> TamanosCamV { get; } = new();
    public ICommand AlternarCamVCommand { get; private set; } = null!;
    public ICommand ElegirTamanoCamVCommand { get; private set; } = null!;
    public ICommand InstalarCamVCommand { get; private set; } = null!;
    public ICommand DesinstalarCamVCommand { get; private set; } = null!;

    void IniciarCamaraVirtual()
    {
        _camV.Mensaje += Anotar;
        AlternarCamVCommand = new RelayCommand(_ => AlternarCamV(), _ => CamVDisponible);
        ElegirTamanoCamVCommand = new RelayCommand(p =>
        {
            _camVTamano = p as string ?? "1280x720";
            ReconstruirTamanosCamV();
            if (_camVActiva) { ApagarCamV(); EncenderCamV(); }   // con otro tamaño hay que volver a crearla
        });
        InstalarCamVCommand = new RelayCommand(p => { _ = InstalarCamVAsync(); }, _ => CamVDisponible);
        DesinstalarCamVCommand = new RelayCommand(p => { _ = DesinstalarCamVAsync(); }, _ => CamVDisponible);
        ReconstruirTamanosCamV();
    }

    void ReconstruirTamanosCamV() => Reconstruir(TamanosCamV, new[]
    {
        ("1280x720", "1280×720  (horizontal)"),
        ("1920x1080", "1920×1080  (horizontal)"),
        ("1080x1080", "1080×1080  (cuadrado)"),
        ("720x1280", "720×1280  (vertical)"),
        ("1080x1920", "1080×1920  (vertical)")
    }, _camVTamano);

    void AlternarCamV()
    {
        if (_camVActiva) ApagarCamV(); else EncenderCamV();
    }

    void EncenderCamV()
    {
        var partes = _camVTamano.Split('x');
        int ancho = int.Parse(partes[0]), alto = int.Parse(partes[1]);
        if (_camV.Iniciar(ancho, alto, 30, PuertoLocalObs, out var error))
        {
            _camVActiva = true;
            CamVTexto = $"Activa: «CamUSB iPhone» a {ancho}×{alto}. Pulsa «Iniciar transmisión» para que le llegue imagen.";
            Anotar($"Cámara virtual activada ({ancho}×{alto})");
        }
        else
        {
            _camVActiva = false;
            CamVTexto = error;
            Anotar("Cámara virtual: " + error);
        }
        OnPropertyChanged(nameof(TextoBotonCamV));
    }

    void ApagarCamV()
    {
        _camV.Detener();
        _camVActiva = false;
        CamVTexto = "Desactivada";
        OnPropertyChanged(nameof(TextoBotonCamV));
        Anotar("Cámara virtual desactivada");
    }

    async Task InstalarCamVAsync()
    {
        CamVTexto = "Instalando… acepta el aviso de permisos de Windows";
        var (ok, mensaje) = await InstaladorCamaraVirtual.InstalarAsync();
        CamVTexto = mensaje;
        Anotar("Cámara virtual: " + mensaje);
    }

    async Task DesinstalarCamVAsync()
    {
        if (_camVActiva) ApagarCamV();
        CamVTexto = "Desinstalando… acepta el aviso de permisos de Windows";
        var (ok, mensaje) = await InstaladorCamaraVirtual.DesinstalarAsync();
        CamVTexto = mensaje;
        Anotar("Cámara virtual: " + mensaje);
    }
}
