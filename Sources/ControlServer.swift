import Foundation
import Network
import Combine
import UIKit

// =====================================================================
// ControlServer.swift  (NUEVO)
// Canal de control con la app de Windows, por el puerto 5001.
//
// Protocolo: mensajes JSON, uno por línea.
//   PC → iPhone:  {"cmd":"lente","id":"..."}   {"cmd":"flash","on":true}
//                 {"cmd":"resolucion","valor":"1080p"}   {"cmd":"fps","valor":30}
//                 {"cmd":"bitrate","valor":8}   {"cmd":"transmitir","on":true}
//                 {"cmd":"hola"}  (pide el estado completo)
//   iPhone → PC:  {"tipo":"estado", ...}  con todo lo que la app de Windows necesita mostrar.
//                 Se envía cada vez que algo cambia y cada 5 segundos (batería y temperatura).
//
// Todo corre en el hilo principal para evitar problemas de concurrencia
// (los mensajes son pequeños, no pesa nada).
// =====================================================================

final class ControlServer {
    private unowned let motor: CameraStreamer
    private var listener: NWListener?
    private var conn: NWConnection?
    private var buffer = Data()
    private var suscripciones = Set<AnyCancellable>()
    private var temporizador: Timer?

    init(motor: CameraStreamer) { self.motor = motor }

    /// Abre el puerto 5001 y empieza a avisar de los cambios.
    func iniciar() {
        UIDevice.current.isBatteryMonitoringEnabled = true
        abrirPuerto()

        // Cuando algo cambia en el motor, avisamos a la PC (con 60 ms de pausa para agrupar cambios seguidos)
        motor.objectWillChange
            .debounce(for: .milliseconds(60), scheduler: DispatchQueue.main)
            .sink { [weak self] _ in self?.enviarEstado() }
            .store(in: &suscripciones)

        // Y cada 5 segundos, para refrescar batería y temperatura
        temporizador = Timer.scheduledTimer(withTimeInterval: 5, repeats: true) { [weak self] _ in
            self?.enviarEstado()
        }
    }

    private func abrirPuerto() {
        do {
            let tcp = NWProtocolTCP.Options()
            tcp.noDelay = true
            let l = try NWListener(using: NWParameters(tls: nil, tcp: tcp), on: 5001)
            l.newConnectionHandler = { [weak self] c in self?.nuevaConexion(c) }
            // Si el puerto falla (por ejemplo al volver de segundo plano), lo reabrimos
            l.stateUpdateHandler = { [weak self] estado in
                if case .failed = estado {
                    self?.listener?.cancel(); self?.listener = nil
                    DispatchQueue.main.asyncAfter(deadline: .now() + 2) { self?.abrirPuerto() }
                }
            }
            l.start(queue: .main)
            listener = l
        } catch {
            DispatchQueue.main.asyncAfter(deadline: .now() + 2) { [weak self] in self?.abrirPuerto() }
        }
    }

    // ---------- Conexión con la PC ----------

    private func nuevaConexion(_ c: NWConnection) {
        conn?.cancel()          // solo atendemos a una PC a la vez
        conn = c
        buffer = Data()
        c.stateUpdateHandler = { [weak self, weak c] st in
            guard let self = self, let c = c else { return }
            switch st {
            case .ready: self.enviarEstado()
            case .failed, .cancelled: if self.conn === c { self.conn = nil }
            default: break
            }
        }
        c.start(queue: .main)
        recibir(c)
    }

    private func recibir(_ c: NWConnection) {
        c.receive(minimumIncompleteLength: 1, maximumLength: 4096) { [weak self] data, _, fin, error in
            guard let self = self else { return }
            if let d = data, !d.isEmpty {
                self.buffer.append(d)
                self.procesarLineas()
            }
            if fin || error != nil {
                if self.conn === c { self.conn = nil }
                return
            }
            self.recibir(c)
        }
    }

    /// Separa lo recibido en líneas (cada línea es una orden JSON)
    private func procesarLineas() {
        while let fin = buffer.firstIndex(of: 10) {
            let linea = buffer[buffer.startIndex..<fin]
            buffer.removeSubrange(buffer.startIndex...fin)
            if let obj = try? JSONSerialization.jsonObject(with: Data(linea)) as? [String: Any] {
                ejecutar(obj)
            }
        }
    }

    // ---------- Órdenes que llegan de la PC ----------

    private func ejecutar(_ d: [String: Any]) {
        guard let cmd = d["cmd"] as? String else { return }
        switch cmd {
        case "hola":
            enviarEstado()
        case "lente":
            if let id = d["id"] as? String { motor.elegirLente(id) }
        case "flash":
            if let on = d["on"] as? Bool, on != motor.flashEncendido { motor.alternarFlash() }
        case "resolucion":
            if let v = d["valor"] as? String, let r = Resolucion(rawValue: v) { motor.cambiarResolucion(r) }
        case "fps":
            if let v = d["valor"] as? Int { motor.cambiarFps(v) }
        case "bitrate":
            if let v = d["valor"] as? Int { motor.cambiarBitrate(max(2, min(50, v))) }
        case "transmitir":
            if let on = d["on"] as? Bool, on != motor.transmitiendo { motor.alternarTransmision() }
        default:
            break
        }
    }

    // ---------- Estado que se envía a la PC ----------

    private func enviarEstado() {
        guard let c = conn else { return }

        let conexion: String
        switch motor.estado {
        case .detenido:   conexion = "detenido"
        case .esperando:  conexion = "esperando"
        case .envivo:     conexion = "envivo"
        case .sinPermiso: conexion = "sinPermiso"
        case .errorRed:   conexion = "errorRed"
        }

        let termico: String
        switch ProcessInfo.processInfo.thermalState {
        case .nominal:  termico = "nominal"
        case .fair:     termico = "fair"
        case .serious:  termico = "serious"
        case .critical: termico = "critical"
        @unknown default: termico = "nominal"
        }

        var disponibilidad: [String: [Int]] = [:]
        for (r, fps) in motor.disponibilidad { disponibilidad[r.rawValue] = fps }

        let o = motor.orientacion
        let vertical = (o == .portrait || o == .portraitUpsideDown)

        let estado: [String: Any] = [
            "tipo": "estado",
            "conexion": conexion,
            "lentes": motor.lentes.map { ["id": $0.id, "etiqueta": $0.etiqueta] },
            "lente": motor.lenteActual,
            "flash": motor.flashEncendido,
            "flashDisponible": motor.flashDisponible,
            "resolucion": motor.resolucion.rawValue,
            "fps": motor.fps,
            "mbps": motor.mbps,
            "disponibilidad": disponibilidad,
            "orientacion": vertical ? "vertical" : "horizontal",
            "bateria": Double(UIDevice.current.batteryLevel),   // 0 a 1 (-1 si no se sabe)
            "termico": termico
        ]

        guard var datos = try? JSONSerialization.data(withJSONObject: estado) else { return }
        datos.append(10)   // salto de línea: marca el final del mensaje
        c.send(content: datos, completion: .contentProcessed { _ in })
    }
}
