import AVFoundation

// =====================================================================
// ImagenCamara.swift  (NUEVO)
// Ajustes de imagen de la cámara: enfoque, exposición, balance de blancos,
// espejo y estabilización. Se manejan desde la app de Windows.
//
// Por defecto todo está en automático (como la app Cámara del iPhone).
// Si pasas algo a manual, se mantiene aunque cambies de lente o de resolución.
// =====================================================================

enum ModoExposicion: String { case auto, bloqueada, manual }

/// Todos los valores de imagen en un solo paquete
struct ValoresImagen {
    // ---- Lo que elige el usuario ----
    var enfoqueAuto = true
    var enfoque = 0.5                          // 0 = cerca, 1 = lejos (solo en manual)
    var exposicion: ModoExposicion = .auto
    var ev = 0.0                               // compensación de exposición, en pasos (EV), solo en auto
    var iso = 100.0                            // solo en exposición manual
    var obturador = 60                         // 60 significa 1/60 s, solo en exposición manual
    var wbAuto = true
    var kelvin = 5000.0                        // temperatura de color, solo en manual
    var espejo = false                         // voltea la imagen horizontalmente
    var estabilizacion = false                 // estabilización de video (recorta un poco y puede sumar delay)
    // ---- Lo que permite la cámara activa (se rellena solo) ----
    var enfoqueManualOk = false
    var wbManualOk = false
    var isoMin = 25.0
    var isoMax = 1600.0
    var evMin = -3.0
    var evMax = 3.0
}

final class ImagenCamara {
    private var v = ValoresImagen()
    private let candado = NSLock()
    /// Se llama cada vez que algo cambia (para avisar a la app de Windows)
    var onCambio: (() -> Void)?

    func leer() -> ValoresImagen {
        candado.lock(); defer { candado.unlock() }
        return v
    }

    func cambiar(_ modificar: (inout ValoresImagen) -> Void) {
        candado.lock()
        modificar(&v)
        candado.unlock()
        onCambio?()
    }

    // =================================================================
    // Aplicar a la cámara (se llama desde el hilo de la cámara)
    // =================================================================

    func aplicar(a dev: AVCaptureDevice, fps: Int) {
        let v = leer()
        let formato = dev.activeFormat
        let enfoqueOk = dev.isLockingFocusWithCustomLensPositionSupported
        let wbOk = dev.isLockingWhiteBalanceWithCustomDeviceGainsSupported

        do { try dev.lockForConfiguration() } catch { return }
        defer { dev.unlockForConfiguration() }

        // ---- Enfoque ----
        if v.enfoqueAuto || !enfoqueOk {
            if dev.isFocusModeSupported(.continuousAutoFocus) { dev.focusMode = .continuousAutoFocus }
        } else {
            dev.setFocusModeLocked(lensPosition: Float(min(1, max(0, v.enfoque))), completionHandler: nil)
        }

        // ---- Exposición ----
        switch v.exposicion {
        case .auto:
            if dev.isExposureModeSupported(.continuousAutoExposure) { dev.exposureMode = .continuousAutoExposure }
            let ev = min(max(v.ev, Double(dev.minExposureTargetBias)), Double(dev.maxExposureTargetBias))
            dev.setExposureTargetBias(Float(ev), completionHandler: nil)
        case .bloqueada:
            if dev.isExposureModeSupported(.locked) { dev.exposureMode = .locked }
        case .manual:
            if dev.isExposureModeSupported(.custom) {
                let iso = Float(min(max(v.iso, Double(formato.minISO)), Double(formato.maxISO)))
                // El obturador no puede ser más lento que un cuadro (ej. a 30 fps, como máximo 1/30)
                var duracion = CMTime(value: 1, timescale: CMTimeScale(max(v.obturador, fps)))
                duracion = CMTimeMaximum(duracion, formato.minExposureDuration)
                duracion = CMTimeMinimum(duracion, formato.maxExposureDuration)
                dev.setExposureModeCustom(duration: duracion, iso: iso, completionHandler: nil)
            }
        }

        // ---- Balance de blancos ----
        if v.wbAuto || !wbOk {
            if dev.isWhiteBalanceModeSupported(.continuousAutoWhiteBalance) { dev.whiteBalanceMode = .continuousAutoWhiteBalance }
        } else {
            let temperatura = AVCaptureDevice.WhiteBalanceTemperatureAndTintValues(temperature: Float(v.kelvin), tint: 0)
            var ganancias = dev.deviceWhiteBalanceGains(for: temperatura)
            let tope = dev.maxWhiteBalanceGain
            ganancias.redGain = min(max(ganancias.redGain, 1), tope)
            ganancias.greenGain = min(max(ganancias.greenGain, 1), tope)
            ganancias.blueGain = min(max(ganancias.blueGain, 1), tope)
            dev.setWhiteBalanceModeLocked(with: ganancias, completionHandler: nil)
        }

        // ---- Qué permite esta cámara (para que la PC apague lo que no existe) ----
        let isoMin = Double(formato.minISO), isoMax = Double(formato.maxISO)
        let evMin = max(-3, Double(dev.minExposureTargetBias)), evMax = min(3, Double(dev.maxExposureTargetBias))
        if v.enfoqueManualOk != enfoqueOk || v.wbManualOk != wbOk
            || v.isoMin != isoMin || v.isoMax != isoMax || v.evMin != evMin || v.evMax != evMax {
            cambiar {
                $0.enfoqueManualOk = enfoqueOk; $0.wbManualOk = wbOk
                $0.isoMin = isoMin; $0.isoMax = isoMax; $0.evMin = evMin; $0.evMax = evMax
            }
        }
    }

    /// Espejo y estabilización: se aplican a la conexión de salida de video
    func aplicar(a c: AVCaptureConnection) {
        let v = leer()
        if c.isVideoMirroringSupported {
            c.automaticallyAdjustsVideoMirroring = false
            c.isVideoMirrored = v.espejo
        }
        if c.isVideoStabilizationSupported {
            c.preferredVideoStabilizationMode = v.estabilizacion ? .standard : .off
        }
    }
}
