import Foundation
import CoreImage
import CoreVideo
import Vision
import UIKit

// =====================================================================
// EfectosFondo.swift  (NUEVO)
// Efectos de fondo en tiempo real: desenfoque, color sólido o imagen.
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

struct ConfigFondo {
    var modo: ModoFondo = .ninguno
    var intensidad = 0.6               // 0 a 1: fuerza del desenfoque
    var r = 0.0, g = 1.0, b = 0.0      // color sólido (verde de croma por defecto)
    var calidadAlta = false            // false = rápida, true = equilibrada (recorta mejor, gasta más)
    var hayImagen = false              // ya se recibió una imagen de fondo
}

final class EfectosFondo {
    private let candado = NSLock()
    private var config = ConfigFondo()
    private var imagenFondo: CIImage?
    var onCambio: (() -> Void)?

    // Cosas de uso interno (solo se tocan desde el hilo de la cámara)
    private let contexto = CIContext()
    private let manejador = VNSequenceRequestHandler()
    private var peticion = VNGeneratePersonSegmentationRequest()
    private var calidadAplicada: Bool?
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
        guard c.modo != .ninguno else { return px }   // sin efecto: el cuadro pasa intacto

        // 1) Máscara de la persona
        if calidadAplicada != c.calidadAlta {
            peticion = VNGeneratePersonSegmentationRequest()
            peticion.qualityLevel = c.calidadAlta ? .balanced : .fast
            peticion.outputPixelFormat = kCVPixelFormatType_OneComponent8
            calidadAplicada = c.calidadAlta
        }
        do { try manejador.perform([peticion], on: px) } catch { return px }
        guard let bufferMascara = peticion.results?.first?.pixelBuffer else { return px }

        let frente = CIImage(cvPixelBuffer: px)
        let ancho = frente.extent.width, alto = frente.extent.height

        var mascara = CIImage(cvPixelBuffer: bufferMascara)
        mascara = mascara.transformed(by: CGAffineTransform(scaleX: ancho / mascara.extent.width,
                                                             y: alto / mascara.extent.height))
        // Un poco de suavizado en los bordes para que no se vea "recortado con tijera"
        mascara = mascara.clampedToExtent().applyingGaussianBlur(sigma: 1.5).cropped(to: frente.extent)

        // 2) Fondo nuevo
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
            return px
        }

        // 3) Persona (cuadro original) sobre el fondo nuevo, usando la máscara
        let resultado = frente.applyingFilter("CIBlendWithMask", parameters: [
            kCIInputBackgroundImageKey: fondo,
            kCIInputMaskImageKey: mascara
        ])

        guard let salida = nuevoBuffer(Int(ancho), Int(alto)) else { return px }
        contexto.render(resultado, to: salida)
        return salida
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
