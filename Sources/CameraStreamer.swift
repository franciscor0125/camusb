import AVFoundation
import VideoToolbox
import Network

// =====================================================================
// CameraStreamer.swift  (FASE 1)
// Es el "motor" de la app: maneja la cámara, el flash, los lentes, el
// codificador H.264 y el envío por TCP al puerto 5000.
//
// Ahora es un ObservableObject: las variables marcadas con @Published
// hacen que la pantalla (SwiftUI) se actualice sola cuando cambian.
// =====================================================================

/// Estados que muestra la píldora de arriba
enum EstadoConexion { case detenido, esperando, envivo, sinPermiso, errorRed }

/// Formato del video que se envía a la PC
enum FormatoVideo {
    case horizontal, vertical
    var orientacion: AVCaptureVideoOrientation { self == .horizontal ? .landscapeRight : .portrait }
}

/// Un lente disponible en el teléfono (lo que se ve como botón 0.5× / 1× / ...)
struct Lente: Identifiable, Equatable {
    let id: String        // identificador único de la cámara
    let etiqueta: String  // texto del botón
}

final class CameraStreamer: NSObject, ObservableObject, AVCaptureVideoDataOutputSampleBufferDelegate {

    // ---------- Lo que la pantalla observa ----------
    @Published var estado: EstadoConexion = .detenido
    @Published var lentes: [Lente] = []
    @Published var lenteActual: String = ""
    @Published var flashEncendido = false
    @Published var flashDisponible = false
    @Published var formato: FormatoVideo = .horizontal

    /// true mientras el servidor está abierto (esperando o con la PC conectada)
    var transmitiendo: Bool { estado == .esperando || estado == .envivo }

    // ---------- Cámara ----------
    let session = AVCaptureSession()                    // la usa también la vista de preview
    private let queue = DispatchQueue(label: "camusb")  // todo el trabajo pesado va en este hilo
    private let salida = AVCaptureVideoDataOutput()
    private var entrada: AVCaptureDeviceInput?
    private var dispositivo: AVCaptureDevice?
    private var dispositivos: [String: AVCaptureDevice] = [:]
    private var orientacionSalida: AVCaptureVideoOrientation = .landscapeRight

    // ---------- Red y codificador (igual que antes) ----------
    private var enc: VTCompressionSession?
    private var encW = 0, encH = 0
    private var listener: NWListener?
    private var conn: NWConnection?
    private var forceKey = true
    private let startCode = Data([0, 0, 0, 1])

    // Ajustes: en la fase 2 se podrán cambiar desde la app
    private let bitrate = 8_000_000
    private let fps: Int32 = 30

    // =================================================================
    // CÁMARA
    // =================================================================

    /// Pide permiso y enciende la cámara (para ver el preview). No transmite todavía.
    func iniciarCamara() {
        #if targetEnvironment(simulator)
        // El simulador no tiene cámara: ponemos lentes de mentira para ver la interfaz
        lentes = [Lente(id: "d0", etiqueta: "0.5×"), Lente(id: "d1", etiqueta: "1×"),
                  Lente(id: "d2", etiqueta: "4×"),   Lente(id: "d3", etiqueta: "Frontal")]
        lenteActual = "d1"
        flashDisponible = true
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
              let dev = dispositivos[inicial.id] else { return }

        session.beginConfiguration()
        session.sessionPreset = .hd1920x1080
        salida.alwaysDiscardsLateVideoFrames = true
        salida.setSampleBufferDelegate(self, queue: queue)
        if session.canAddOutput(salida) { session.addOutput(salida) }
        session.commitConfiguration()

        cambiarEntrada(a: dev)
        session.startRunning()
        enMain { self.lentes = encontrados }
    }

    /// Busca los lentes que tiene este iPhone y les pone nombre.
    private func descubrirLentes() -> [Lente] {
        dispositivos = [:]
        let busqueda = AVCaptureDevice.DiscoverySession(
            deviceTypes: [.builtInUltraWideCamera, .builtInWideAngleCamera, .builtInTelephotoCamera],
            mediaType: .video, position: .back)
        // Orden: ultra gran angular, gran angular, teleobjetivo
        let traseras = busqueda.devices.sorted { rango($0.deviceType) < rango($1.deviceType) }
        let ancha = traseras.first { $0.deviceType == .builtInWideAngleCamera }

        var lista: [Lente] = []
        for d in traseras {
            let etiqueta: String
            switch d.deviceType {
            case .builtInUltraWideCamera: etiqueta = "0.5×"
            case .builtInTelephotoCamera: etiqueta = etiquetaTele(d, ancha)
            default:                      etiqueta = "1×"
            }
            dispositivos[d.uniqueID] = d
            lista.append(Lente(id: d.uniqueID, etiqueta: etiqueta))
        }
        // Cámara frontal
        if let f = AVCaptureDevice.default(.builtInWideAngleCamera, for: .video, position: .front) {
            dispositivos[f.uniqueID] = f
            lista.append(Lente(id: f.uniqueID, etiqueta: "Frontal"))
        }
        return lista
    }

    private func rango(_ t: AVCaptureDevice.DeviceType) -> Int {
        switch t {
        case .builtInUltraWideCamera: return 0
        case .builtInWideAngleCamera: return 1
        default:                      return 2
        }
    }

    /// Calcula cuántas "x" es el teleobjetivo comparando su ángulo de visión con el del lente principal.
    /// (Así no dependemos del modelo: en un iPhone 17 Pro saldrá ~4×, en otros 3× o 5×.)
    private func etiquetaTele(_ tele: AVCaptureDevice, _ ancha: AVCaptureDevice?) -> String {
        guard let ancha = ancha else { return "Tele" }
        let grados = Double.pi / 180
        let fa = Double(ancha.activeFormat.videoFieldOfView) * grados
        let ft = Double(tele.activeFormat.videoFieldOfView) * grados
        guard ft > 0 else { return "Tele" }
        let factor = tan(fa / 2) / tan(ft / 2)
        return "\(Int(factor.rounded()))×"
    }

    /// Cambia la cámara activa (lente) sin detener la sesión.
    private func cambiarEntrada(a dev: AVCaptureDevice) {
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
            if c.isVideoMirroringSupported {
                c.automaticallyAdjustsVideoMirroring = false
                c.isVideoMirrored = false   // el video enviado a OBS nunca va en espejo
            }
        }
        session.commitConfiguration()
        fijarFps(dev)
        let id = dev.uniqueID, tieneFlash = dev.hasTorch
        enMain { self.lenteActual = id; self.flashDisponible = tieneFlash; self.flashEncendido = false }
    }

    private func fijarFps(_ dev: AVCaptureDevice) {
        do {
            try dev.lockForConfiguration()
            dev.activeVideoMinFrameDuration = CMTime(value: 1, timescale: fps)
            dev.activeVideoMaxFrameDuration = CMTime(value: 1, timescale: fps)
            dev.unlockForConfiguration()
        } catch {}
    }

    // ---------- Acciones que llama la pantalla ----------

    func elegirLente(_ id: String) {
        #if targetEnvironment(simulator)
        lenteActual = id
        #else
        queue.async {
            guard let d = self.dispositivos[id], d.uniqueID != self.dispositivo?.uniqueID else { return }
            self.cambiarEntrada(a: d)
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

    /// Cambia entre video horizontal y vertical
    func alternarFormato() {
        let nuevo: FormatoVideo = (formato == .horizontal) ? .vertical : .horizontal
        formato = nuevo
        queue.async {
            self.orientacionSalida = nuevo.orientacion
            if let c = self.salida.connection(with: .video), c.isVideoOrientationSupported {
                c.videoOrientation = nuevo.orientacion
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
        set(kVTCompressionPropertyKey_AverageBitRate, bitrate as CFNumber)
        set(kVTCompressionPropertyKey_ExpectedFrameRate, Int(fps) as CFNumber)
        set(kVTCompressionPropertyKey_MaxKeyFrameInterval, Int(fps) as CFNumber)
        VTCompressionSessionPrepareToEncodeFrames(s)
        enc = s
        encW = w; encH = h
    }

    /// Se llama por cada cuadro que captura la cámara.
    func captureOutput(_ output: AVCaptureOutput, didOutput sb: CMSampleBuffer, from c: AVCaptureConnection) {
        guard conn != nil else { return }   // sin PC conectada no gastamos batería codificando
        guard let px = CMSampleBufferGetImageBuffer(sb) else { return }
        let w = CVPixelBufferGetWidth(px), h = CVPixelBufferGetHeight(px)
        // Si cambió el tamaño (por girar horizontal/vertical), recreamos el codificador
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
        conn.send(content: data, completion: .contentProcessed { _ in })
    }

    // Atajo: ejecutar algo en el hilo principal (donde SwiftUI exige actualizar las variables @Published)
    private func enMain(_ bloque: @escaping () -> Void) { DispatchQueue.main.async(execute: bloque) }
}
