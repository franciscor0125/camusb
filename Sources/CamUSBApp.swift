import SwiftUI

// =====================================================================
// CamUSBApp.swift  (FASE 1)
// Punto de entrada de la app y pantalla principal.
// Replica la maqueta HTML:  horizontal → botón de transmitir a la derecha;
// vertical → botón abajo y los iconos en columna a la derecha.
// =====================================================================

@main
struct CamUSBApp: App {
    var body: some Scene { WindowGroup { ContentView() } }
}

struct ContentView: View {
    @StateObject private var cam = CameraStreamer()   // el motor de cámara y red
    @State private var rejilla = false                // ¿cuadrícula visible?
    @State private var mostrarAjustes = false         // ¿panel de ajustes abierto?
    @State private var destello = 0.0                 // opacidad del destello blanco del flash

    var body: some View {
        ZStack {
            fondo.ignoresSafeArea()
            CameraPreview(session: cam.session, orientacion: cam.orientacion, refresco: cam.lenteActual)
                .ignoresSafeArea()
            if rejilla { Rejilla().ignoresSafeArea() }
            Color.white.opacity(destello).ignoresSafeArea().allowsHitTesting(false)

            // Todos los controles se dibujan dentro de un GeometryReader para conocer el tamaño disponible
            GeometryReader { geo in controles(geo.size) }

            if mostrarAjustes {
                Color.black.opacity(0.35).ignoresSafeArea()
                    .onTapGesture { mostrarAjustes = false }       // tocar fuera cierra el panel
                panelAjustes.frame(maxHeight: .infinity, alignment: .bottom)
                    .transition(.move(edge: .bottom))
            }
        }
        .animation(.easeOut(duration: 0.28), value: mostrarAjustes)
        .statusBar(hidden: true)
        .preferredColorScheme(.dark)
        .onAppear {
            cam.iniciarCamara()
            ajustesDePrueba()
            // La pantalla no se apaga mientras la app está abierta: si el iPhone se bloquea,
            // iOS suspende la app y se pierde el control desde la PC
            UIApplication.shared.isIdleTimerDisabled = true
        }
        // Destello blanco breve al encender el flash
        .onChange(of: cam.flashEncendido) { encendido in
            guard encendido else { return }
            destello = 0.55
            DispatchQueue.main.async { withAnimation(.easeOut(duration: 0.35)) { destello = 0 } }
        }
    }

    // ---------- Fondo ----------
    /// En el simulador (sin cámara) mostramos un degradado de relleno; en el iPhone, negro.
    @ViewBuilder private var fondo: some View {
        #if targetEnvironment(simulator)
        LinearGradient(colors: [Color(hex: 0x6F8FA8), Color(hex: 0x2B3646)], startPoint: .topLeading, endPoint: .bottomTrailing)
        #else
        Color.black
        #endif
    }

    // =================================================================
    // DISTRIBUCIÓN DE CONTROLES
    // "u" es 1% del lado corto de la pantalla: todo escala con él (como cqmin en la maqueta).
    // =================================================================
    @ViewBuilder
    private func controles(_ size: CGSize) -> some View {
        let horizontal = size.width > size.height
        let u = min(size.width, size.height) / 100
        let m = 4 * u   // margen al borde

        ZStack {
            if horizontal {
                colocar(pildoraEstado(u),  .topLeading,     EdgeInsets(top: m, leading: m, bottom: 0, trailing: 0))
                colocar(iconos(u, columna: false), .topTrailing, EdgeInsets(top: m, leading: 0, bottom: 0, trailing: m))
                colocar(lentesSelector(u), .bottomLeading,  EdgeInsets(top: 0, leading: m, bottom: m, trailing: 0))
                colocar(disparador(u),     .trailing,       EdgeInsets(top: 0, leading: 0, bottom: 0, trailing: m))
                colocar(pildoraDatos(u),   .bottom,         EdgeInsets(top: 0, leading: 0, bottom: m, trailing: 0))
            } else {
                colocar(pildoraEstado(u),  .top,            EdgeInsets(top: m, leading: 0, bottom: 0, trailing: 0))
                colocar(pildoraDatos(u),   .top,            EdgeInsets(top: m + 14 * u, leading: 0, bottom: 0, trailing: 0))
                colocar(iconos(u, columna: true),  .trailing, EdgeInsets(top: 0, leading: 0, bottom: 0, trailing: m))
                colocar(lentesSelector(u), .bottom,         EdgeInsets(top: 0, leading: 0, bottom: m + 25 * u, trailing: 0))
                colocar(disparador(u),     .bottom,         EdgeInsets(top: 0, leading: 0, bottom: m, trailing: 0))
            }
        }
    }

    /// Pega una vista a una esquina o borde, con el margen indicado.
    private func colocar<V: View>(_ v: V, _ alineacion: Alignment, _ margen: EdgeInsets) -> some View {
        v.padding(margen).frame(maxWidth: .infinity, maxHeight: .infinity, alignment: alineacion)
    }

    // ---------- Píldora de estado ("Esperando a la PC · puerto 5000") ----------
    private func pildoraEstado(_ u: CGFloat) -> some View {
        let texto: String, color: Color, pulsa: Bool
        switch cam.estado {
        case .detenido:   texto = "Detenido";           color = Tema.texto2; pulsa = false
        case .esperando:  texto = "Esperando a la PC";  color = Tema.texto2; pulsa = false
        case .envivo:     texto = "Transmitiendo";      color = Tema.envivo; pulsa = true
        case .sinPermiso: texto = "Sin permiso de cámara"; color = Tema.envivo; pulsa = false
        case .errorRed:   texto = "Error de red";       color = Tema.envivo; pulsa = false
        }
        return HStack(spacing: 2 * u) {
            Punto(color: color, pulsa: pulsa, tamano: 2.4 * u).id(pulsa)
            Text(texto).font(.system(size: 3.6 * u)).foregroundColor(Tema.texto)
            if cam.estado != .sinPermiso {
                Text("puerto 5000").font(.system(size: 3.2 * u)).foregroundColor(Tema.texto2)
            }
        }
        .padding(.horizontal, 4 * u).padding(.vertical, 2.2 * u)
        .vidrio(Capsule())
    }

    // ---------- Píldora de datos (1080p · 30 fps · 8 Mbps) ----------
    private func pildoraDatos(_ u: CGFloat) -> some View {
        let a = Text(cam.resolucion.rawValue).bold().foregroundColor(Tema.texto)
        let b = Text("\(cam.fps)").bold().foregroundColor(Tema.texto)
        let c = Text("\(cam.mbps)").bold().foregroundColor(Tema.texto)
        return (a + Text(" · ") + b + Text(" fps · ") + c + Text(" Mbps"))
            .font(.system(size: 3.4 * u))
            .foregroundColor(Tema.texto2)
            .padding(.horizontal, 4 * u).padding(.vertical, 2.2 * u)
            .vidrio(Capsule())
    }

    // ---------- Iconos: cuadrícula, flash, ajustes (la orientación ya es automática) ----------
    @ViewBuilder
    private func iconos(_ u: CGFloat, columna: Bool) -> some View {
        let botones = Group {
            BotonIcono(simbolo: "grid", activo: rejilla, u: u) { rejilla.toggle() }
            BotonIcono(simbolo: cam.flashEncendido ? "bolt.fill" : "bolt.slash", activo: cam.flashEncendido, u: u) { cam.alternarFlash() }
                .opacity(cam.flashDisponible ? 1 : 0.35)
                .disabled(!cam.flashDisponible)    // la cámara frontal no tiene flash
            BotonIcono(simbolo: "slider.horizontal.3", activo: mostrarAjustes, u: u) { mostrarAjustes = true }
        }
        if columna { VStack(spacing: 2.5 * u) { botones } } else { HStack(spacing: 2.5 * u) { botones } }
    }

    // ---------- Selector de lentes ----------
    private func lentesSelector(_ u: CGFloat) -> some View {
        HStack(spacing: 1.2 * u) {
            ForEach(cam.lentes) { lente in
                let activo = lente.id == cam.lenteActual
                Button { cam.elegirLente(lente.id) } label: {
                    Text(lente.etiqueta)
                        .font(.system(size: 3.6 * u, weight: activo ? .semibold : .regular))
                        .foregroundColor(activo ? Tema.acento : Tema.texto2)
                        .frame(minWidth: 10 * u, minHeight: 10 * u)
                        .padding(.horizontal, 1 * u)
                        .background(activo ? Tema.acento.opacity(0.22) : Color.clear, in: Capsule())
                }
                .buttonStyle(.plain)
            }
        }
        .padding(1.2 * u)
        .vidrio(Capsule())
    }

    // ---------- Botón grande iniciar / detener ----------
    private func disparador(_ u: CGFloat) -> some View {
        let envivo = cam.transmitiendo
        return Button { cam.alternarTransmision() } label: {
            ZStack {
                Circle().stroke(Color.white, lineWidth: 1 * u).frame(width: 19 * u, height: 19 * u)
                RoundedRectangle(cornerRadius: envivo ? 2.5 * u : 8 * u)   // círculo → cuadrado al transmitir
                    .fill(Tema.envivo)
                    .frame(width: (envivo ? 8.7 : 15.8) * u, height: (envivo ? 8.7 : 15.8) * u)
            }
        }
        .buttonStyle(.plain)
        .animation(.easeOut(duration: 0.2), value: envivo)
    }

    // =================================================================
    // PANEL DE AJUSTES (sube desde abajo)
    // =================================================================
    private var panelAjustes: some View {
        VStack(alignment: .leading, spacing: 14) {
            HStack {
                Text("Ajustes de video").font(.system(size: 17, weight: .semibold))
                Spacer()
                Button("Listo") { mostrarAjustes = false }.foregroundColor(Tema.acento)
            }
            // Resolución: las que la cámara activa no soporta aparecen apagadas
            fila("Resolución") {
                Segmentos(opciones: Resolucion.allCases.map { $0.rawValue },
                          elegida: Binding(get: { cam.resolucion.rawValue },
                                           set: { if let r = Resolucion(rawValue: $0) { cam.cambiarResolucion(r) } }),
                          deshabilitadas: Set(Resolucion.allCases.filter { !cam.resolucionDisponible($0) }.map { $0.rawValue }))
            }
            // Fps: igual, se apagan los que no existan con la resolución elegida
            fila("Cuadros por segundo") {
                Segmentos(opciones: ["24", "30", "60"],
                          elegida: Binding(get: { String(cam.fps) },
                                           set: { if let f = Int($0) { cam.cambiarFps(f) } }),
                          deshabilitadas: Set(["24", "30", "60"].filter { !cam.fpsDisponible(Int($0) ?? 30) }))
            }
            // Bitrate: se cambia en vivo mientras arrastras
            fila("Calidad (bitrate)") {
                HStack(spacing: 10) {
                    Slider(value: Binding(get: { Double(cam.mbps) }, set: { cam.cambiarBitrate(Int($0)) }),
                           in: 2...50, step: 1)
                        .tint(Tema.acento).frame(width: 130)
                    Text("\(cam.mbps) Mbps").font(.system(size: 14)).monospacedDigit()
                        .frame(width: 74, alignment: .trailing)
                }
            }
            Text("Se aplican al instante y se guardan. Las opciones apagadas no las soporta esta cámara. Al cambiar resolución o fps, el bitrate se ajusta a un valor recomendado.")
                .font(.system(size: 12)).foregroundColor(Tema.texto2)
        }
        .foregroundColor(Tema.texto)
        .padding(20)
        .frame(maxWidth: 560)
        // Fondo redondeado que además se extiende hasta el borde inferior de la pantalla
        .background(RoundedRectangle(cornerRadius: 24).fill(Tema.panel).ignoresSafeArea(edges: .bottom))
    }

    private func fila<C: View>(_ titulo: String, @ViewBuilder _ contenido: () -> C) -> some View {
        HStack {
            Text(titulo).font(.system(size: 15)).foregroundColor(Tema.texto2)
            Spacer()
            contenido()
        }
    }

    // =================================================================
    // SOLO PARA LAS CAPTURAS AUTOMÁTICAS DE GITHUB (el simulador)
    // Si la app se abre con "--horizontal" o "--ajustes", prepara esa pantalla.
    // En tu iPhone nunca se usan.
    // =================================================================
    private func ajustesDePrueba() {
        let args = ProcessInfo.processInfo.arguments
        if args.contains("--ajustes") { mostrarAjustes = true }
        if args.contains("--horizontal"), #available(iOS 16.0, *) {
            DispatchQueue.main.asyncAfter(deadline: .now() + 0.5) {
                let escena = UIApplication.shared.connectedScenes.compactMap { $0 as? UIWindowScene }.first
                escena?.requestGeometryUpdate(.iOS(interfaceOrientations: .landscapeRight))
            }
        }
    }
}

// =====================================================================
// PIEZAS REUTILIZABLES
// =====================================================================

/// Botón circular con icono (cuadrícula, flash, giro, ajustes)
struct BotonIcono: View {
    let simbolo: String
    let activo: Bool
    let u: CGFloat
    let accion: () -> Void

    var body: some View {
        Button(action: accion) {
            ZStack {
                // Fondo: azul sólido si está activo; cristal translúcido si no
                if activo { Circle().fill(Tema.acento) }
                else { Circle().fill(Color.clear).vidrio(Circle()) }
                Image(systemName: simbolo)
                    .font(.system(size: 5 * u, weight: .medium))
                    .foregroundColor(activo ? Tema.acentoOscuro : Tema.texto)
            }
            .frame(width: 11 * u, height: 11 * u)
        }
        .buttonStyle(.plain)
    }
}

/// Punto de color del estado; parpadea cuando se está transmitiendo
struct Punto: View {
    let color: Color
    let pulsa: Bool
    let tamano: CGFloat
    @State private var tenue = false

    var body: some View {
        Circle().fill(color).frame(width: tamano, height: tamano)
            .opacity(pulsa && tenue ? 0.35 : 1)
            .onAppear {
                if pulsa { withAnimation(.easeInOut(duration: 0.6).repeatForever(autoreverses: true)) { tenue = true } }
            }
    }
}

/// Selector segmentado (720p | 1080p | 4K)
struct Segmentos: View {
    let opciones: [String]
    @Binding var elegida: String
    var deshabilitadas: Set<String> = []   // opciones que se ven apagadas y no se pueden tocar

    var body: some View {
        HStack(spacing: 0) {
            ForEach(opciones, id: \.self) { o in
                let activo = o == elegida
                Button { elegida = o } label: {
                    Text(o)
                        .font(.system(size: 15, weight: activo ? .semibold : .regular))
                        .foregroundColor(activo ? Tema.acentoOscuro : Tema.texto2)
                        .padding(.horizontal, 16).padding(.vertical, 7)
                        .background(activo ? Tema.acento : Color.clear, in: Capsule())
                }
                .buttonStyle(.plain)
                .disabled(deshabilitadas.contains(o))
                .opacity(deshabilitadas.contains(o) ? 0.3 : 1)
            }
        }
        .padding(3)
        .background(Color.white.opacity(0.08), in: Capsule())
    }
}

/// Cuadrícula de tercios sobre el preview
struct Rejilla: View {
    var body: some View {
        GeometryReader { g in
            Path { p in
                for i in 1...2 {
                    let x = g.size.width * CGFloat(i) / 3
                    let y = g.size.height * CGFloat(i) / 3
                    p.move(to: CGPoint(x: x, y: 0)); p.addLine(to: CGPoint(x: x, y: g.size.height))
                    p.move(to: CGPoint(x: 0, y: y)); p.addLine(to: CGPoint(x: g.size.width, y: y))
                }
            }
            .stroke(Color.white.opacity(0.35), lineWidth: 1)
        }
        .allowsHitTesting(false)
    }
}
