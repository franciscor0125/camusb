import AVFoundation
import VideoToolbox
import Network
import UIKit

// =====================================================================
// CameraStreamer.swift  (FASE 2)
// El "motor" de la app: cámara, lentes, flash, orientación automática,
// resolución / fps / bitrate en vivo, codificador H.264 y envío por TCP
// al puerto 5000.
//
// Es un ObservableObject: las variables @Published hacen que la pantalla
// (SwiftUI) se actualice sola cuando cambian.
//
// RECORRIDO DE CADA CUADRO:
//   cámara → [procesador: efectos de fondo] → codificador → red
// =====================================================================

/// Estados que muestra la píldora de arriba
enum EstadoConexion { case detenido, esperando, envivo, sinPermiso, errorRed }

/// Resoluciones que se pueden elegir
enum Resolucion: String, CaseIterable {
    case p720 = "720p", p1080 = "1080p", p4k = "4K"
    var ancho: Int32 { switch self { case .p720: return 1280; case .p1080: return 1920; case .p4k: return 3840 } }
    var alto: Int32  { switch self { case .p720: return 720;  case .p1080: return 1080; case .p4k: return 2160 } }
}

/// Un "lente" de los botones (0.5× / 1× / 2× / Frontal).
/// Ojo: el 2× no es otra cámara, es el lente principal con zoom 2 (recorte del sensor).
struct Lente: Identifiable, Equatable {
    let id: String        // identificador único del botón
    let etiqueta: String  // texto del botón
    let deviceID: String  // cámara física que usa
    let zoom: CGFloat     // zoom que se aplica a esa cámara
}

/// Cuenta cuántos paquetes de video siguen "en la fila" de la red (sin entregarse todavía).
/// Si la fila crece, es señal de que la PC no da abasto y conviene descartar cuadros.
final class ContadorEnvios {
    private var n = 0
    private let candado = NSLock()
    func sumar()  { candado.lock(); n += 1; candado.unlock() }
    func restar() { candado.lock(); n -= 1; candado.unlock() }
    var valor: Int { candado.lock(); defer { candado.unlock() }; return n }
}

final class CameraStreamer: NSObject, ObservableObject,
                            AVCaptureVideoDataOutputSampleBufferDelegate, AVCaptureAudioDataOutputSampleBufferDelegate {

    // ---------- Lo que la pantalla observa ----------
    @Published var estado: EstadoConexion = .detenido
    @Published var lentes: [Lente] = []
    @Published var lenteActual: String = ""
    @Published var flashEncendido = false
    @Published var flashDisponible = false
    @Published var orientacion: AVCaptureVideoOrientation = .landscapeRight   // se actualiza sola con el sensor
    // Ajustes de video (se guardan y se aplican al instante)
    @Published var resolucion: Resolucion = .p1080
    @Published var fps = 30
    @Published var mbps = 8
    /// Qué resoluciones y fps soporta la cámara activa. Vacío = aún no se sabe (se muestra todo habilitado)
    @Published var disponibilidad: [Resolucion: [Int]] = [:]

    /// true mientras el servidor está abierto (esperando o con la PC conectada)
    var transmitiendo: Bool { estado == .esperando || estado == .envivo }

    // ---------- Cámara (todo esto se toca solo desde "queue") ----------
    let session = AVCaptureSession()                    // la usa también la vista de preview
    private let queue = DispatchQueue(label: "camusb")  // todo el trabajo pesado va en este hilo
    private let salida = AVCaptureVideoDataOutput()
    private var entrada: AVCaptureDeviceInput?
    private var dispositivo: AVCaptureDevice?
    private var dispositivos: [String: AVCaptureDevice] = [:]
    private var catalogo: [String: Lente] = [:]         // botón (id) → lente
    private var orientacionSalida: AVCaptureVideoOrientation = .landscapeRight
    private var zoomActual: CGFloat = 1
    private var observandoOrientacion = false

    // Copias de los ajustes para usarlas dentro de "queue" sin riesgo
    private var cfgRes: Resolucion = .p1080
    private var cfgFps = 30
    private var cfgBps = 8_000_000

    // ---------- Red y codificador ----------
    private var enc: VTCompressionSession?
    private var encW = 0, encH = 0
    private var listener: NWListener?
    private var conn: NWConnection?
    private var forceKey = true
    private let startCode = Data([0, 0, 0, 1])
    private let pendientes = ContadorEnvios()   // paquetes aún sin entregar a la red
    private var descartando = false             // true mientras tiramos cuadros por falta de red

    /// Punto de enganche de los efectos: recibe cada cuadro y devuelve el cuadro a enviar.
    /// Con el efecto en "ninguno" no hace nada y el camino sigue siendo el más rápido.
    var procesador: ((CVPixelBuffer) -> CVPixelBuffer)? = nil

    /// Ajustes de imagen (enfoque, exposición, balance de blancos...) y efectos de fondo
    let imagen = ImagenCamara()
    let efectos = EfectosFondo()

    // =================================================================
    // INICIO: recuperar los ajustes guardados
    // =================================================================
    override init() {
        super.init()
        let d = UserDefaults.standard
        if let r = d.string(forKey: "res"), let rr = Resolucion(rawValue: r) { resolucion = rr }
        let f = d.integer(forKey: "fps");  if [24, 30, 60].contains(f) { fps = f }
        let m = d.integer(forKey: "mbps"); if m >= 2 { mbps = min(m, 50) }
        cfgRes = resolucion; cfgFps = fps; cfgBps = mbps * 1_000_000

        // Cuando cambia un ajuste de imagen o de fondo, se avisa a la app de Windows
        imagen.onCambio = { [weak self] in DispatchQueue.main.async { self?.objectWillChange.send() } }
        efectos.onCambio = { [weak self] in DispatchQueue.main.async { self?.objectWillChange.send() } }
        // Los efectos de fondo entran en el recorrido del video (con efecto en "ninguno" no hacen nada)
        let fondo = efectos
        procesador = { fondo.procesar($0) }
    }

    private func guardar() {
        let d = UserDefaults.standard
        d.set(resolucion.rawValue, forKey: "res")
        d.set(fps, forKey: "fps")
        d.set(mbps, forKey: "mbps")
    }

    // =================================================================
    // CONTROL REMOTO (app de Windows, puerto 5001)
    // =================================================================
    private lazy var control = ControlServer(motor: self)
    private var controlIniciado = false

    private func iniciarControl() {
        guard !controlIniciado else { return }
        controlIniciado = true
        control.iniciar()
        // Audio: el micrófono se enciende solo cuando la PC se conecta al puerto 5002
        audioServer.alCambiarCliente = { [weak self] hayCliente in
            self?.queue.async {
                if hayCliente { self?.encenderAudio() } else { self?.apagarAudio() }
            }
        }
        audioServer.iniciar()
    }

    // =================================================================
    // AUDIO (micrófono del iPhone → puerto 5002)
    // =================================================================
    private let audioServer = AudioServer()
    private let salidaAudio = AVCaptureAudioDataOutput()
    private var entradaAudio: AVCaptureDeviceInput?
    private var convertidorAudio: AVAudioConverter?
    // Formato que se envía a la PC: 16 bits, mono, 48 000 Hz
    private let formatoAudio = AVAudioFormat(commonFormat: .pcmFormatInt16, sampleRate: 48000, channels: 1, interleaved: true)!

    /// Agrega el micrófono a la sesión de la cámara (pide permiso la primera vez)
    private func encenderAudio() {
        guard entradaAudio == nil else { return }
        AVCaptureDevice.requestAccess(for: .audio) { ok in
            guard ok else { return }
            self.queue.async {
                guard self.entradaAudio == nil,
                      let mic = AVCaptureDevice.default(for: .audio),
                      let entrada = try? AVCaptureDeviceInput(device: mic) else { return }
                self.session.beginConfiguration()
                if self.session.canAddInput(entrada) { self.session.addInput(entrada); self.entradaAudio = entrada }
                self.salidaAudio.setSampleBufferDelegate(self, queue: self.queue)
                if self.session.canAddOutput(self.salidaAudio) { self.session.addOutput(self.salidaAudio) }
                self.session.commitConfiguration()
            }
        }
    }

    /// Quita el micrófono de la sesión (se apaga el puntito naranja de iOS)
    private func apagarAudio() {
        guard let entrada = entradaAudio else { return }
        session.beginConfiguration()
        session.removeInput(entrada)
        if session.outputs.contains(salidaAudio) { session.removeOutput(salidaAudio) }
        session.commitConfiguration()
        entradaAudio = nil
        convertidorAudio = nil
    }

    /// Convierte el audio del micrófono (el formato que dé el iPhone) a 16 bits mono 48 kHz y lo envía
    private func procesarAudio(_ sb: CMSampleBuffer) {
        guard let descripcion = CMSampleBufferGetFormatDescription(sb),
              let asbd = CMAudioFormatDescriptionGetStreamBasicDescription(descripcion),
              let formatoEntrada = AVAudioFormat(streamDescription: asbd) else { return }
        let frames = AVAudioFrameCount(CMSampleBufferGetNumSamples(sb))
        guard frames > 0,
              let bufferEntrada = AVAudioPCMBuffer(pcmFormat: formatoEntrada, frameCapacity: frames) else { return }
        bufferEntrada.frameLength = frames
        let estado = CMSampleBufferCopyPCMDataIntoAudioBufferList(sb, at: 0, frameCount: Int32(frames),
                                                                   into: bufferEntrada.mutableAudioBufferList)
        guard estado == noErr else { return }

        if convertidorAudio == nil || convertidorAudio?.inputFormat != formatoEntrada {
            convertidorAudio = AVAudioConverter(from: formatoEntrada, to: formatoAudio)
        }
        guard let convertidor = convertidorAudio else { return }

        // Si el micrófono no va a 48 kHz, la conversión cambia la cantidad de muestras
        let capacidad = AVAudioFrameCount(Double(frames) * 48000 / formatoEntrada.sampleRate) + 64
        guard let bufferSalida = AVAudioPCMBuffer(pcmFormat: formatoAudio, frameCapacity: capacidad) else { return }

        var entregado = false
        var error: NSError?
        convertidor.convert(to: bufferSalida, error: &error) { _, estadoEntrada in
            if entregado { estadoEntrada.pointee = .noDataNow; return nil }
            entregado = true
            estadoEntrada.pointee = .haveData
            return bufferEntrada
        }
        guard error == nil, bufferSalida.frameLength > 0,
              let muestras = bufferSalida.int16ChannelData?[0] else { return }
        audioServer.enviar(Data(bytes: muestras, count: Int(bufferSalida.frameLength) * 2))
    }

    // =================================================================
    // CÁMARA
    // =================================================================

    /// Pide permiso y enciende la cámara (para ver el preview). No transmite todavía.
    func iniciarCamara() {
        observarOrientacion()
        iniciarControl()
        #if targetEnvironment(simulator)
        // El simulador no tiene cámara: ponemos datos de mentira para ver la interfaz
        lentes = [Lente(id: "d0", etiqueta: "0.5×", deviceID: "d0", zoom: 1),
                  Lente(id: "d1", etiqueta: "1×",   deviceID: "d1", zoom: 1),
                  Lente(id: "d2", etiqueta: "2×",   deviceID: "d1", zoom: 2),
                  Lente(id: "d3", etiqueta: "Frontal", deviceID: "d3", zoom: 1)]
        lenteActual = "d1"
        flashDisponible = true
        disponibilidad = [.p720: [24, 30, 60], .p1080: [24, 30, 60], .p4k: [24, 30]]
        #else
        AVCaptureDevice.requestAccess(for: .video) { ok in
            guard ok else { self.enMain { self.estado = .sinPermiso }; return }
            self.queue.async { self.configurarCamara() }
        }
        #endif
    }

    private func configurarCamara() {
        let encontrados = descubrirLentes()
        // Empezamos con el lente 1× (o el primero que haya)
        guard let inicial = encontrados.first(where: { $0.etiqueta == "1×" }) ?? encontrados.first,
              let dev = dispositivos[inicial.deviceID] else { return }

        session.beginConfiguration()
        session.sessionPreset = .inputPriority          // nosotros elegimos el formato exacto de la cámara
        salida.alwaysDiscardsLateVideoFrames = true
        // Pedimos cuadros de 8 bits (lo que entiende el codificador H.264)
        salida.videoSettings = [kCVPixelBufferPixelFormatTypeKey as String:
                                    Int(kCVPixelFormatType_420YpCbCr8BiPlanarVideoRange)]
        salida.setSampleBufferDelegate(self, queue: queue)
        if session.canAddOutput(salida) { session.addOutput(salida) }
        session.commitConfiguration()

        cambiarEntrada(a: dev, lente: inicial)
        session.startRunning()
        enMain { self.lentes = encontrados }
    }

    /// Busca los lentes que tiene este iPhone y arma los botones: 0.5×, 1×, 2× y Frontal.
    /// (El teleobjetivo se deja fuera a propósito: 4× o 5× es demasiado zoom para streaming.)
    private func descubrirLentes() -> [Lente] {
        dispositivos = [:]; catalogo = [:]
        var lista: [Lente] = []
        func agregar(_ l: Lente) { lista.append(l); catalogo[l.id] = l }

        let busqueda = AVCaptureDevice.DiscoverySession(
            deviceTypes: [.builtInUltraWideCamera, .builtInWideAngleCamera],
            mediaType: .video, position: .back)
        for d in busqueda.devices.sorted(by: { rango($0.deviceType) < rango($1.deviceType) }) {
            dispositivos[d.uniqueID] = d
            if d.deviceType == .builtInUltraWideCamera {
                agregar(Lente(id: d.uniqueID, etiqueta: "0.5×", deviceID: d.uniqueID, zoom: 1))
            } else {
                agregar(Lente(id: d.uniqueID, etiqueta: "1×", deviceID: d.uniqueID, zoom: 1))
                // 2×: el mismo lente principal con zoom 2 (recorte del sensor, que es de 48 MP)
                if d.activeFormat.videoMaxZoomFactor >= 2 {
                    agregar(Lente(id: d.uniqueID + "@2", etiqueta: "2×", deviceID: d.uniqueID, zoom: 2))
                }
            }
        }
        // Cámara frontal
        if let f = AVCaptureDevice.default(.builtInWideAngleCamera, for: .video, position: .front) {
            dispositivos[f.uniqueID] = f
            agregar(Lente(id: f.uniqueID, etiqueta: "Frontal", deviceID: f.uniqueID, zoom: 1))
        }
        return lista
    }

    private func rango(_ t: AVCaptureDevice.DeviceType) -> Int {
        t == .builtInUltraWideCamera ? 0 : 1
    }

    /// Cambia la cámara activa (lente) sin detener la sesión.
    private func cambiarEntrada(a dev: AVCaptureDevice, lente: Lente) {
        // Apagamos el flash del lente anterior para que no se quede encendido
        if let ant = dispositivo, ant.hasTorch, ant.torchMode == .on {
            try? ant.lockForConfiguration(); ant.torchMode = .off; ant.unlockForConfiguration()
        }
        session.beginConfiguration()
        let anterior = entrada
        if let a = anterior { session.removeInput(a) }
        if let nueva = try? AVCaptureDeviceInput(device: dev), session.canAddInput(nueva) {
            session.addInput(nueva); entrada = nueva; dispositivo = dev
        } else if let a = anterior {
            session.addInput(a)   // si falló, volvemos al lente anterior
        }
        // La orientación y el espejo se reinician al cambiar de entrada: los reaplicamos
        if let c = salida.connection(with: .video) {
            if c.isVideoOrientationSupported { c.videoOrientation = orientacionSalida }
            imagen.aplicar(a: c)   // espejo y estabilización según lo elegido (por defecto, sin espejo)
        }
        session.commitConfiguration()

        // ¿Qué soporta esta cámara? Si no soporta lo elegido (ej. 4K a 60 en la frontal), bajamos a lo más cercano
        let disp = calcularDisponibilidad(dev)
        let (r, f) = CameraStreamer.normalizar(cfgRes, cfgFps, disp)
        let cambio = (r != cfgRes || f != cfgFps)
        cfgRes = r; cfgFps = f

        aplicarZoom(dev, lente.zoom)
        aplicarFormato(dev)
        imagen.aplicar(a: dev, fps: cfgFps)
        reiniciarCodificador()

        let id = lente.id, tieneFlash = dev.hasTorch
        enMain {
            self.lenteActual = id; self.flashDisponible = tieneFlash; self.flashEncendido = false
            self.disponibilidad = disp
            if cambio { self.resolucion = r; self.fps = f }
        }
    }

    // ---------- Formato de la cámara (resolución + fps) ----------

    /// Busca el formato de la cámara que da esa resolución y esos fps.
    /// Solo formatos de 8 bits; entre los que sirven, el de mayor ángulo de visión (sin recortes extra).
    private func elegirFormato(_ dev: AVCaptureDevice, _ r: Resolucion, _ fps: Int) -> AVCaptureDevice.Format? {
        let candidatos = dev.formats.filter { f in
            let d = CMVideoFormatDescriptionGetDimensions(f.formatDescription)
            guard d.width == r.ancho, d.height == r.alto else { return false }
            let tipo = CMFormatDescriptionGetMediaSubType(f.formatDescription)
            guard tipo == kCVPixelFormatType_420YpCbCr8BiPlanarVideoRange
                    || tipo == kCVPixelFormatType_420YpCbCr8BiPlanarFullRange else { return false }
            return f.videoSupportedFrameRateRanges.contains {
                $0.minFrameRate <= Double(fps) && Double(fps) <= $0.maxFrameRate
            }
        }
        return candidatos.max { $0.videoFieldOfView < $1.videoFieldOfView }
    }

    /// Para cada resolución, la lista de fps (24, 30, 60) que esta cámara puede dar.
    private func calcularDisponibilidad(_ dev: AVCaptureDevice) -> [Resolucion: [Int]] {
        var d: [Resolucion: [Int]] = [:]
        for r in Resolucion.allCases {
            d[r] = [24, 30, 60].filter { elegirFormato(dev, r, $0) != nil }
        }
        return d
    }

    /// Si lo pedido no existe, devuelve lo más parecido (primero baja los fps, luego la resolución).
    static func normalizar(_ r: Resolucion, _ fps: Int, _ disp: [Resolucion: [Int]]) -> (Resolucion, Int) {
        if disp.isEmpty { return (r, fps) }
        let orden = Resolucion.allCases
        var i = orden.firstIndex(of: r) ?? 0
        while i >= 0 {
            let lista = disp[orden[i]] ?? []
            if lista.contains(fps) { return (orden[i], fps) }
            if let mejor = lista.filter({ $0 <= fps }).max() { return (orden[i], mejor) }
            i -= 1
        }
        for rr in orden { if let m = (disp[rr] ?? []).min() { return (rr, m) } }
        return (r, fps)
    }

    /// Pone en la cámara el formato y los fps elegidos (con la sesión encendida, sin cortar el preview).
    private func aplicarFormato(_ dev: AVCaptureDevice) {
        guard let f = elegirFormato(dev, cfgRes, cfgFps) else { return }
        session.beginConfiguration()
        do {
            try dev.lockForConfiguration()
            dev.activeFormat = f
            let duracion = CMTime(value: 1, timescale: CMTimeScale(cfgFps))
            dev.activeVideoMinFrameDuration = duracion
            dev.activeVideoMaxFrameDuration = duracion
            // Cambiar de formato puede reiniciar el zoom: lo volvemos a poner
            dev.videoZoomFactor = max(1, min(zoomActual, f.videoMaxZoomFactor))
            dev.unlockForConfiguration()
        } catch {}
        session.commitConfiguration()
    }

    /// Aplica un zoom a la cámara (1 = sin zoom, 2 = el doble)
    private func aplicarZoom(_ dev: AVCaptureDevice, _ zoom: CGFloat) {
        zoomActual = zoom
        do {
            try dev.lockForConfiguration()
            dev.videoZoomFactor = max(1, min(zoom, dev.activeFormat.videoMaxZoomFactor))
            dev.unlockForConfiguration()
        } catch {}
    }

    // ---------- Acciones que llama la pantalla ----------

    func elegirLente(_ id: String) {
        #if targetEnvironment(simulator)
        lenteActual = id
        #else
        queue.async {
            guard let l = self.catalogo[id], let d = self.dispositivos[l.deviceID] else { return }
            if d.uniqueID == self.dispositivo?.uniqueID {
                // Misma cámara física (ej. de 1× a 2×): solo cambiamos el zoom, sin reiniciar nada
                self.aplicarZoom(d, l.zoom)
                self.enMain { self.lenteActual = l.id }
            } else {
                self.cambiarEntrada(a: d, lente: l)
            }
        }
        #endif
    }

    /// Enciende o apaga el flash (linterna). La cámara frontal no tiene.
    func alternarFlash() {
        #if targetEnvironment(simulator)
        flashEncendido.toggle()
        #else
        queue.async {
            guard let dev = self.dispositivo, dev.hasTorch else { return }
            let encender = dev.torchMode != .on
            do {
                try dev.lockForConfiguration()
                if encender { try dev.setTorchModeOn(level: 1.0) } else { dev.torchMode = .off }
                dev.unlockForConfiguration()
                self.enMain { self.flashEncendido = encender }
            } catch {}
        }
        #endif
    }

    // =================================================================
    // AJUSTES DE VIDEO (los llama el panel de ajustes)
    // =================================================================

    func resolucionDisponible(_ r: Resolucion) -> Bool {
        disponibilidad.isEmpty || !(disponibilidad[r] ?? []).isEmpty
    }

    func fpsDisponible(_ f: Int) -> Bool {
        disponibilidad.isEmpty || (disponibilidad[resolucion] ?? []).contains(f)
    }

    func cambiarResolucion(_ r: Resolucion) { aplicarCambio(r, fps) }
    func cambiarFps(_ f: Int) { aplicarCambio(resolucion, f) }

    private func aplicarCambio(_ r: Resolucion, _ f: Int) {
        let (rr, ff) = CameraStreamer.normalizar(r, f, disponibilidad)
        resolucion = rr; fps = ff
        mbps = CameraStreamer.recomendado(rr, ff)   // al cambiar resolución o fps, el bitrate se ajusta a un valor recomendado
        guardar()
        enviarConfiguracion(reconfigurarCamara: true)
    }

    func cambiarBitrate(_ m: Int) {
        mbps = m
        guardar()
        enviarConfiguracion(reconfigurarCamara: false)
    }

    /// Bitrate sugerido (Mbps) para cada resolución; con 60 fps se sube 50 %
    static func recomendado(_ r: Resolucion, _ fps: Int) -> Int {
        let base: Int
        switch r { case .p720: base = 5; case .p1080: base = 8; case .p4k: base = 25 }
        return fps >= 60 ? Int(Double(base) * 1.5) : base
    }

    private func enviarConfiguracion(reconfigurarCamara: Bool) {
        let r = resolucion, f = fps, b = mbps * 1_000_000
        queue.async {
            self.cfgRes = r; self.cfgFps = f; self.cfgBps = b
            if reconfigurarCamara {
                if let dev = self.dispositivo {
                    self.aplicarFormato(dev)
                    self.imagen.aplicar(a: dev, fps: self.cfgFps)   // el formato nuevo puede reiniciar enfoque o exposición
                }
                self.reiniciarCodificador()          // se recrea con los fps y bitrate nuevos
            } else if let e = self.enc {
                self.aplicarBitrate(e)               // el bitrate se cambia en vivo, sin reiniciar nada
            }
        }
    }

    // =================================================================
    // AJUSTES DE IMAGEN (enfoque, exposición, balance de blancos, espejo...)
    // =================================================================

    /// Cambia uno o varios ajustes de imagen y los aplica a la cámara activa
    func ajustarImagen(_ cambio: (inout ValoresImagen) -> Void) {
        imagen.cambiar(cambio)
        queue.async {
            guard let dev = self.dispositivo else { return }
            self.imagen.aplicar(a: dev, fps: self.cfgFps)
            if let c = self.salida.connection(with: .video) {
                self.session.beginConfiguration()
                self.imagen.aplicar(a: c)
                self.session.commitConfiguration()
            }
        }
    }

    // =================================================================
    // ORIENTACIÓN AUTOMÁTICA
    // El video enviado a la PC gira solo según cómo sostengas el iPhone.
    // =================================================================

    private func observarOrientacion() {
        guard !observandoOrientacion else { return }
        observandoOrientacion = true
        // Si el sensor aún no sabe la posición, partimos de la orientación actual de la pantalla
        if !UIDevice.current.orientation.isValidInterfaceOrientation,
           let escena = UIApplication.shared.connectedScenes.compactMap({ $0 as? UIWindowScene }).first {
            switch escena.interfaceOrientation {
            case .landscapeRight: aplicarOrientacion(.landscapeRight)
            case .landscapeLeft:  aplicarOrientacion(.landscapeLeft)
            default:              aplicarOrientacion(.portrait)
            }
        }
        UIDevice.current.beginGeneratingDeviceOrientationNotifications()
        NotificationCenter.default.addObserver(self, selector: #selector(orientacionCambio),
                                               name: UIDevice.orientationDidChangeNotification, object: nil)
        orientacionCambio()
    }

    /// Se llama cada vez que el iPhone cambia de posición.
    @objc private func orientacionCambio() {
        // Ojo: en UIDevice "landscapeLeft" es lo contrario que en la cámara, por eso se cruzan
        switch UIDevice.current.orientation {
        case .portrait:       aplicarOrientacion(.portrait)
        case .landscapeLeft:  aplicarOrientacion(.landscapeRight)
        case .landscapeRight: aplicarOrientacion(.landscapeLeft)
        default: break   // boca arriba, boca abajo o al revés: se conserva la última orientación
        }
    }

    private func aplicarOrientacion(_ o: AVCaptureVideoOrientation) {
        orientacion = o   // (siempre llega desde el hilo principal) la preview la usa
        queue.async {
            self.orientacionSalida = o
            if let c = self.salida.connection(with: .video), c.isVideoOrientationSupported {
                c.videoOrientation = o
            }
        }
    }

    // =================================================================
    // RED (puerto 5000)
    // =================================================================

    func alternarTransmision() { transmitiendo ? detenerTransmision() : iniciarTransmision() }

    private func iniciarTransmision() {
        queue.async {
            do {
                let tcp = NWProtocolTCP.Options()
                tcp.noDelay = true   // envía cada paquete al instante (menos delay)
                let l = try NWListener(using: NWParameters(tls: nil, tcp: tcp), on: 5000)
                l.newConnectionHandler = { [weak self] c in self?.nuevaConexion(c) }
                l.start(queue: self.queue)
                self.listener = l
                self.enMain { self.estado = .esperando }
            } catch {
                self.enMain { self.estado = .errorRed }
            }
        }
    }

    private func detenerTransmision() {
        queue.async {
            self.conn?.cancel(); self.conn = nil
            self.listener?.cancel(); self.listener = nil
            self.enMain { self.estado = .detenido }
        }
    }

    private func nuevaConexion(_ c: NWConnection) {
        conn?.cancel()
        conn = c
        // Si la PC se desconecta, volvemos a "Esperando a la PC"
        c.stateUpdateHandler = { [weak self, weak c] st in
            guard let self = self, let c = c else { return }
            switch st {
            case .failed, .cancelled:
                if self.conn === c {
                    self.conn = nil
                    self.enMain { if self.estado == .envivo { self.estado = .esperando } }
                }
            default: break
            }
        }
        c.start(queue: queue)
        forceKey = true   // el primer cuadro enviado a la PC nueva será un keyframe
        enMain { self.estado = .envivo }
    }

    // =================================================================
    // CODIFICADOR H.264
    // =================================================================

    private func makeEncoder(w: Int, h: Int) {
        var s: VTCompressionSession?
        VTCompressionSessionCreate(allocator: nil, width: Int32(w), height: Int32(h),
            codecType: kCMVideoCodecType_H264, encoderSpecification: nil,
            imageBufferAttributes: nil, compressedDataAllocator: nil,
            outputCallback: nil, refcon: nil, compressionSessionOut: &s)
        guard let s = s else { return }
        func set(_ k: CFString, _ v: CFTypeRef) { VTSessionSetProperty(s, key: k, value: v) }
        set(kVTCompressionPropertyKey_RealTime, kCFBooleanTrue)
        set(kVTCompressionPropertyKey_ProfileLevel, kVTProfileLevel_H264_High_AutoLevel)
        set(kVTCompressionPropertyKey_AllowFrameReordering, kCFBooleanFalse)
        // Baja latencia: que el codificador entregue cada cuadro al instante, sin guardar ninguno
        set(kVTCompressionPropertyKey_MaxFrameDelayCount, 0 as CFNumber)
        set(kVTCompressionPropertyKey_PrioritizeEncodingSpeedOverQuality, kCFBooleanTrue)
        set(kVTCompressionPropertyKey_ExpectedFrameRate, cfgFps as CFNumber)
        set(kVTCompressionPropertyKey_MaxKeyFrameInterval, cfgFps as CFNumber)   // un keyframe por segundo
        aplicarBitrate(s)
        VTCompressionSessionPrepareToEncodeFrames(s)
        enc = s
        encW = w; encH = h
    }

    /// Pone (o cambia en vivo) el bitrate del codificador, con un tope para que no se dispare
    private func aplicarBitrate(_ s: VTCompressionSession) {
        VTSessionSetProperty(s, key: kVTCompressionPropertyKey_AverageBitRate, value: cfgBps as CFNumber)
        let limite = [NSNumber(value: Int(Double(cfgBps) * 1.5 / 8)), NSNumber(value: 1)] as CFArray
        VTSessionSetProperty(s, key: kVTCompressionPropertyKey_DataRateLimits, value: limite)
    }

    /// Destruye el codificador; se vuelve a crear solo con el siguiente cuadro (ya con los ajustes nuevos)
    private func reiniciarCodificador() {
        if let e = enc { VTCompressionSessionInvalidate(e) }
        enc = nil
        forceKey = true
    }

    /// Se llama por cada cuadro que captura la cámara.
    func captureOutput(_ output: AVCaptureOutput, didOutput sb: CMSampleBuffer, from c: AVCaptureConnection) {
        // Esta misma función recibe audio y video: el audio se envía por su propio puerto
        if output === salidaAudio { procesarAudio(sb); return }
        guard conn != nil else { return }   // sin PC conectada no gastamos batería codificando
        // Si la red se atrasó (hay paquetes sin entregar), tiramos cuadros en vez de acumular delay.
        // Al volver a la normalidad se envía un keyframe para que la imagen se recupere limpia.
        if pendientes.valor > 2 { descartando = true; return }
        if descartando { descartando = false; forceKey = true }
        guard let original = CMSampleBufferGetImageBuffer(sb) else { return }
        let px = procesador?(original) ?? original   // efectos de fondo (si están activados)
        let w = CVPixelBufferGetWidth(px), h = CVPixelBufferGetHeight(px)
        // Si cambió el tamaño (al girar el teléfono o cambiar de resolución), recreamos el codificador
        if enc == nil || w != encW || h != encH {
            if let e = enc { VTCompressionSessionInvalidate(e) }
            enc = nil
            makeEncoder(w: w, h: h)
            forceKey = true
        }
        guard let enc = enc else { return }
        var props: CFDictionary?
        if forceKey { props = [kVTEncodeFrameOptionKey_ForceKeyFrame: true] as CFDictionary; forceKey = false }
        VTCompressionSessionEncodeFrame(enc, imageBuffer: px,
            presentationTimeStamp: CMSampleBufferGetPresentationTimeStamp(sb),
            duration: .invalid, frameProperties: props, infoFlagsOut: nil) { [weak self] status, _, out in
            if status == noErr, let out = out { self?.send(out) }
        }
    }

    /// Convierte AVCC (longitud + NAL) a Annex B (00 00 00 01 + NAL), con SPS/PPS en cada keyframe.
    private func send(_ sb: CMSampleBuffer) {
        guard let conn = conn else { return }
        var data = Data()
        let atts = CMSampleBufferGetSampleAttachmentsArray(sb, createIfNecessary: false) as? [[CFString: Any]]
        let notSync = (atts?.first?[kCMSampleAttachmentKey_NotSync] as? Bool) ?? false
        if !notSync, let fmt = CMSampleBufferGetFormatDescription(sb) {
            for i in 0..<2 {
                var p: UnsafePointer<UInt8>?; var sz = 0
                CMVideoFormatDescriptionGetH264ParameterSetAtIndex(fmt, parameterSetIndex: i,
                    parameterSetPointerOut: &p, parameterSetSizeOut: &sz,
                    parameterSetCountOut: nil, nalUnitHeaderLengthOut: nil)
                if let p = p { data += startCode; data.append(p, count: sz) }
            }
        }
        guard let bb = CMSampleBufferGetDataBuffer(sb) else { return }
        var len = 0; var ptr: UnsafeMutablePointer<Int8>?
        CMBlockBufferGetDataPointer(bb, atOffset: 0, lengthAtOffsetOut: nil, totalLengthOut: &len, dataPointerOut: &ptr)
        guard let base = ptr else { return }
        var off = 0
        while off + 4 <= len {
            var n: UInt32 = 0
            memcpy(&n, base + off, 4)
            n = CFSwapInt32BigToHost(n)
            data += startCode
            data.append(Data(bytes: base + off + 4, count: Int(n)))
            off += 4 + Int(n)
        }
        pendientes.sumar()
        conn.send(content: data, completion: .contentProcessed { [weak self] _ in self?.pendientes.restar() })
    }

    // Atajo: ejecutar algo en el hilo principal (donde SwiftUI exige actualizar las variables @Published)
    private func enMain(_ bloque: @escaping () -> Void) { DispatchQueue.main.async(execute: bloque) }
}
