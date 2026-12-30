import Foundation
import CoreImage
import CoreVideo
import Vision
import UIKit

// =====================================================================
// EfectosFondo.swift
// Efectos de video en tiempo real: fondo (desenfoque, color sólido o imagen)
// y recorte del cuadro (cuadrado 1:1, 4:5, 9:16, etc.).
//
// Cómo funciona, para cada cuadro de la cámara:
//   1) Vision detecta a la persona y genera una "máscara" (blanco = persona, negro = fondo).
//   2) Se prepara el fondo (desenfocado, de color o una imagen).
//   3) Se mezcla: persona del cuadro original + fondo nuevo, usando la máscara.
// Con el efecto en "ninguno" no se hace nada y el video sigue por el camino rápido.
//
// Cuesta: calor, batería y un poco de delay. Por eso es opcional.
// =====================================================================

enum ModoFondo: String { case ninguno, desenfoque, color, imagen }

/// Qué tan bien se recorta a la persona (más calidad = mejor recorte, pero más calor y más carga)
enum CalidadRecorte: String { case rapida, equilibrada, alta }

/// Forma del cuadro que se envía a OBS (el valor es el texto que se usa en el protocolo)
enum Recorte: String {
    case original = "original"
    case cuadrado = "1:1"
    case cuatroCinco = "4:5"
    case cuatroTres = "4:3"
    case tresCuatro = "3:4"
    case nueveDieciseis = "9:16"
    case dieciseisNueve = "16:9"

    /// Ancho dividido entre alto (nil = no se recorta)
    var relacion: Double? {
        switch self {
        case .original:       return nil
        case .cuadrado:       return 1
        case .cuatroCinco:    return 4.0 / 5
        case .cuatroTres:     return 4.0 / 3
        case .tresCuatro:     return 3.0 / 4
        case .nueveDieciseis: return 9.0 / 16
        case .dieciseisNueve: return 16.0 / 9
        }
    }
}

struct ConfigFondo {
    var modo: ModoFondo = .ninguno
    var intensidad = 0.6               // 0 a 1: fuerza del desenfoque
    var r = 0.0, g = 1.0, b = 0.0      // color sólido (verde de croma por defecto)
    var calidad: CalidadRecorte = .rapida
    var hayImagen = false              // ya se recibió una imagen de fondo
    // ---- Recorte del cuadro ----
    var recorte: Recorte = .original
    var desplX = 0.0                   // -1 = pegado a la izquierda, 0 = centrado, 1 = pegado a la derecha
    var desplY = 0.0                   // -1 = pegado arriba, 0 = centrado, 1 = pegado abajo
}

final class EfectosFondo {
    private let candado = NSLock()
    private var config = ConfigFondo()
    private var imagenFondo: CIImage?
    var onCambio: (() -> Void)?

    // Cosas de uso interno (solo se tocan desde el hilo de la cámara)
    private let contexto = CIContext(options: [.cacheIntermediates: false])   // no guarda imágenes intermedias: menos memoria
    // La detección de la persona corre en su propio hilo, sin frenar el video:
    // cada cuadro usa la máscara más reciente que esté lista (puede ir uno o dos cuadros atrasada).
    private let colaVision = DispatchQueue(label: "camusb.vision", qos: .userInitiated)
    private let candadoMascara = NSLock()
    private var ultimaMascara: CVPixelBuffer?
    private var mascaraAncho = 0, mascaraAlto = 0   // tamaño del cuadro con el que se calculó
    private var calculando = false
    private let manejador = VNSequenceRequestHandler()
    private var peticion = VNGeneratePersonSegmentationRequest()
    private var calidadAplicada: CalidadRecorte?
    private var piscina: CVPixelBufferPool?
    private var piscinaAncho = 0, piscinaAlto = 0

    func leer() -> ConfigFondo {
        candado.lock(); defer { candado.unlock() }
        return config
    }

    func cambiar(_ modificar: (inout ConfigFondo) -> Void) {
        candado.lock()
        modificar(&config)
        candado.unlock()
        onCambio?()
    }

    /// Guarda la imagen de fondo que manda la PC (JPEG o PNG)
    func fijarImagen(_ datos: Data) {
        DispatchQueue.global(qos: .userInitiated).async { [weak self] in
            guard let self = self, let ui = UIImage(data: datos), let ci = CIImage(image: ui) else { return }
            self.candado.lock(); self.imagenFondo = ci; self.candado.unlock()
            self.cambiar { $0.hayImagen = true }
        }
    }

    // =================================================================
    // Procesar un cuadro
    // =================================================================

    func procesar(_ px: CVPixelBuffer) -> CVPixelBuffer {
        let c = leer()
        let hayEfecto = c.modo != .ninguno
        guard hayEfecto || c.recorte != .original else { return px }   // nada que hacer: el cuadro pasa intacto

        let frente = CIImage(cvPixelBuffer: px)
        let ancho = frente.extent.width, alto = frente.extent.height

        // 1) Fondo (si hay efecto). Si algo falla, se sigue con el cuadro sin efecto.
        var resultado = frente
        if hayEfecto, let compuesta = componerFondo(frente, px, c) { resultado = compuesta }

        // 2) Recorte (si hay)
        var anchoSalida = Int(ancho), altoSalida = Int(alto)
        if let r = rectanguloRecorte(c, ancho, alto) {
            resultado = resultado.cropped(to: r).transformed(by: CGAffineTransform(translationX: -r.minX, y: -r.minY))
            anchoSalida = Int(r.width); altoSalida = Int(r.height)
        } else if !hayEfecto {
            return px   // el recorte pedido es del mismo tamaño que el cuadro: no hay nada que hacer
        }

        guard let salida = nuevoBuffer(anchoSalida, altoSalida) else { return px }
        contexto.render(resultado, to: salida)
        return salida
    }

    /// Detecta a la persona y la pone sobre el fondo elegido. Devuelve nil si no pudo.
    private func componerFondo(_ frente: CIImage, _ px: CVPixelBuffer, _ c: ConfigFondo) -> CIImage? {
        let ancho = frente.extent.width, alto = frente.extent.height

        // Máscara de la persona: se pide en segundo plano y se usa la más reciente que haya.
        // Así, aunque el modelo sea lento (calidad Alta), el video no se atrasa.
        pedirMascara(px, c.calidad)
        candadoMascara.lock()
        let bufferGuardado = ultimaMascara
        let anchoMascara = mascaraAncho, altoMascara = mascaraAlto
        candadoMascara.unlock()
        guard let bufferMascara = bufferGuardado, anchoMascara == Int(ancho), altoMascara == Int(alto) else {
            return nil   // todavía no hay máscara para este tamaño: este cuadro sale sin efecto
        }

        var mascara = CIImage(cvPixelBuffer: bufferMascara)
        mascara = mascara.transformed(by: CGAffineTransform(scaleX: ancho / mascara.extent.width,
                                                             y: alto / mascara.extent.height))
        // Suavizado de bordes para que no se vea "recortado con tijera": menos suavizado cuanto más calidad
        let suavizado: Double = c.calidad == .alta ? 0.8 : (c.calidad == .equilibrada ? 1.5 : 2.0)
        mascara = mascara.clampedToExtent().applyingGaussianBlur(sigma: suavizado).cropped(to: frente.extent)

        // Fondo nuevo
        let fondo: CIImage
        switch c.modo {
        case .desenfoque:
            // Se desenfoca la imagen reducida a la cuarta parte (mucho más barato) y se vuelve a agrandar
            let escala: CGFloat = 0.25
            let sigma = c.intensidad * Double(ancho) / 40 * Double(escala)
            let chica = frente.transformed(by: CGAffineTransform(scaleX: escala, y: escala))
            let borrosa = chica.clampedToExtent().applyingGaussianBlur(sigma: max(0.1, sigma)).cropped(to: chica.extent)
            fondo = borrosa.transformed(by: CGAffineTransform(scaleX: 1 / escala, y: 1 / escala)).cropped(to: frente.extent)
        case .color:
            fondo = CIImage(color: CIColor(red: c.r, green: c.g, blue: c.b)).cropped(to: frente.extent)
        case .imagen:
            fondo = imagenAjustada(ancho, alto) ?? CIImage(color: CIColor.black).cropped(to: frente.extent)
        case .ninguno:
            return nil
        }

        // Persona (cuadro original) sobre el fondo nuevo, usando la máscara
        return frente.applyingFilter("CIBlendWithMask", parameters: [
            kCIInputBackgroundImageKey: fondo,
            kCIInputMaskImageKey: mascara
        ])
    }

    /// Pide a Vision que detecte a la persona en este cuadro (si no está ocupado con otro).
    private func pedirMascara(_ px: CVPixelBuffer, _ calidad: CalidadRecorte) {
        candadoMascara.lock()
        if calculando { candadoMascara.unlock(); return }
        calculando = true
        candadoMascara.unlock()

        let ancho = CVPixelBufferGetWidth(px), alto = CVPixelBufferGetHeight(px)
        colaVision.async { [weak self] in
            guard let self = self else { return }
            defer { self.candadoMascara.lock(); self.calculando = false; self.candadoMascara.unlock() }

            if self.calidadAplicada != calidad {
                self.peticion = VNGeneratePersonSegmentationRequest()
                switch calidad {
                case .rapida:      self.peticion.qualityLevel = .fast
                case .equilibrada: self.peticion.qualityLevel = .balanced
                case .alta:        self.peticion.qualityLevel = .accurate   // el modelo más preciso de Vision
                }
                self.peticion.outputPixelFormat = kCVPixelFormatType_OneComponent8
                self.calidadAplicada = calidad
            }
            do { try self.manejador.perform([self.peticion], on: px) } catch { return }
            guard let resultado = self.peticion.results?.first?.pixelBuffer else { return }
            self.candadoMascara.lock()
            self.ultimaMascara = resultado
            self.mascaraAncho = ancho; self.mascaraAlto = alto
            self.candadoMascara.unlock()
        }
    }

    /// Calcula qué parte del cuadro se conserva para lograr la forma pedida (cuadrado, 9:16...).
    /// Devuelve nil si no hay recorte o si la forma pedida ya es la del cuadro.
    private func rectanguloRecorte(_ c: ConfigFondo, _ ancho: CGFloat, _ alto: CGFloat) -> CGRect? {
        guard let a = c.recorte.relacion else { return nil }
        var cw = ancho, ch = alto
        if CGFloat(a) < ancho / alto { cw = alto * CGFloat(a) } else { ch = ancho / CGFloat(a) }
        // Medidas múltiplos de 8: al codificador de video le gustan más
        cw = (cw / 8).rounded(.down) * 8
        ch = (ch / 8).rounded(.down) * 8
        guard cw >= 64, ch >= 64 else { return nil }
        if cw >= ancho - 8 && ch >= alto - 8 { return nil }

        let sobraX = ancho - cw, sobraY = alto - ch
        let x = (sobraX / 2 * CGFloat(1 + c.desplX)).rounded()
        let yDesdeArriba = (sobraY / 2 * CGFloat(1 + c.desplY)).rounded()
        // CoreImage cuenta el eje vertical desde abajo
        return CGRect(x: x, y: alto - yDesdeArriba - ch, width: cw, height: ch)
    }

    /// La imagen de fondo, agrandada para cubrir todo el cuadro (recortando lo que sobre)
    private func imagenAjustada(_ ancho: CGFloat, _ alto: CGFloat) -> CIImage? {
        candado.lock(); let original = imagenFondo; candado.unlock()
        guard let img = original else { return nil }
        let e = img.extent
        let escala = max(ancho / e.width, alto / e.height)
        let grande = img.transformed(by: CGAffineTransform(scaleX: escala, y: escala))
        let dx = -grande.extent.minX - (grande.extent.width - ancho) / 2
        let dy = -grande.extent.minY - (grande.extent.height - alto) / 2
        return grande.transformed(by: CGAffineTransform(translationX: dx, y: dy))
            .cropped(to: CGRect(x: 0, y: 0, width: ancho, height: alto))
    }

    /// Cuadros de salida reutilizables (BGRA: el codificador los acepta tal cual)
    private func nuevoBuffer(_ ancho: Int, _ alto: Int) -> CVPixelBuffer? {
        if piscina == nil || ancho != piscinaAncho || alto != piscinaAlto {
            let atributos: [String: Any] = [
                kCVPixelBufferPixelFormatTypeKey as String: kCVPixelFormatType_32BGRA,
                kCVPixelBufferWidthKey as String: ancho,
                kCVPixelBufferHeightKey as String: alto,
                kCVPixelBufferIOSurfacePropertiesKey as String: [String: Any]()
            ]
            var p: CVPixelBufferPool?
            CVPixelBufferPoolCreate(nil, nil, atributos as CFDictionary, &p)
            piscina = p; piscinaAncho = ancho; piscinaAlto = alto
        }
        guard let piscina = piscina else { return nil }
        var buffer: CVPixelBuffer?
        CVPixelBufferPoolCreatePixelBuffer(nil, piscina, &buffer)
        return buffer
    }
}
