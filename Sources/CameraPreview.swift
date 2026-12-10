import SwiftUI
import AVFoundation

// =====================================================================
// CameraPreview.swift
// Puente entre UIKit y SwiftUI: muestra en pantalla lo que ve la cámara.
// SwiftUI no trae una vista de cámara propia, así que usamos la capa
// AVCaptureVideoPreviewLayer de AVFoundation.
// =====================================================================

struct CameraPreview: UIViewRepresentable {
    let session: AVCaptureSession               // la sesión de cámara que vive en CameraStreamer
    let orientacion: AVCaptureVideoOrientation  // misma orientación que el video que se envía a la PC
    let refresco: String                        // cambia al cambiar de lente: obliga a reaplicar la orientación

    func makeUIView(context: Context) -> VistaPreview {
        let vista = VistaPreview()
        vista.capa.session = session
        vista.capa.videoGravity = .resizeAspect // muestra el cuadro completo (con barras si hace falta)
        vista.orientacion = orientacion
        return vista
    }

    func updateUIView(_ vista: VistaPreview, context: Context) {
        vista.orientacion = orientacion
        vista.aplicarOrientacion()
    }
}

/// Vista cuya capa es directamente la capa de preview de la cámara.
final class VistaPreview: UIView {
    override class var layerClass: AnyClass { AVCaptureVideoPreviewLayer.self }
    var capa: AVCaptureVideoPreviewLayer { layer as! AVCaptureVideoPreviewLayer }
    var orientacion: AVCaptureVideoOrientation = .landscapeRight

    func aplicarOrientacion() {
        if let c = capa.connection, c.isVideoOrientationSupported {
            c.videoOrientation = orientacion
        }
    }

    // Se llama cuando la vista cambia de tamaño o se acomoda: reaplicamos la orientación
    override func layoutSubviews() {
        super.layoutSubviews()
        aplicarOrientacion()
    }
}
