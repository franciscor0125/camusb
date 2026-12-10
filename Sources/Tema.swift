import SwiftUI

// =====================================================================
// Tema.swift
// Aquí viven TODOS los colores de la app (igual que el bloque :root de
// la maqueta HTML). Si quieres cambiar un color, hazlo solo aquí.
// =====================================================================

enum Tema {
    static let acento       = Color(hex: 0x4CC8FF)                  // azul: lo "activo"
    static let acentoOscuro = Color(hex: 0x06302B)                  // texto que va SOBRE el azul
    static let envivo       = Color(hex: 0xFF3B30)                  // rojo del botón de transmitir
    static let ok           = Color(hex: 0x25D366)                  // verde de "conectado"
    static let vidrio       = Color(hex: 0x05261C, opacity: 0.66)   // fondo translúcido de controles
    static let texto        = Color(hex: 0xEAF8FF)                  // texto principal
    static let texto2       = Color(hex: 0x96D7FA, opacity: 0.82)   // texto secundario
    static let panel        = Color(hex: 0x082219)                  // fondo del panel de ajustes
}

extension Color {
    /// Crea un color a partir de un número hexadecimal, por ejemplo Color(hex: 0x4CC8FF)
    init(hex: UInt32, opacity: Double = 1) {
        self.init(.sRGB,
                  red:   Double((hex >> 16) & 0xFF) / 255,
                  green: Double((hex >> 8)  & 0xFF) / 255,
                  blue:  Double(hex         & 0xFF) / 255,
                  opacity: opacity)
    }
}

extension View {
    /// Efecto "cristal": desenfoque del sistema + tinte verde translúcido, con la forma indicada.
    func vidrio<S: Shape>(_ forma: S) -> some View {
        self
            .background(Tema.vidrio, in: forma)              // tinte (queda por encima)
            .background(.ultraThinMaterial, in: forma)       // desenfoque (queda por debajo)
    }
}
