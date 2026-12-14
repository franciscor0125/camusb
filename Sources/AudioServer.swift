import Foundation
import Network

// =====================================================================
// AudioServer.swift  (NUEVO)
// Puerto 5002: aquí sale el audio del micrófono del iPhone hacia la app de Windows.
// Formato: audio crudo (PCM de 16 bits, mono, 48 000 Hz), sin cabecera.
//
// El micrófono solo se enciende mientras la app de Windows está conectada a este puerto,
// así que el puntito naranja de iOS no aparece cuando no se usa.
// =====================================================================

final class AudioServer {
    private let cola = DispatchQueue(label: "camusb.audio")   // todo lo de esta clase corre aquí
    private var listener: NWListener?
    private var conn: NWConnection?

    /// Se llama con true cuando la PC se conecta al audio y con false cuando se desconecta
    var alCambiarCliente: ((Bool) -> Void)?

    func iniciar() { cola.async { self.abrir() } }

    private func abrir() {
        do {
            let tcp = NWProtocolTCP.Options()
            tcp.noDelay = true
            let l = try NWListener(using: NWParameters(tls: nil, tcp: tcp), on: 5002)
            l.newConnectionHandler = { [weak self] c in self?.nueva(c) }
            l.stateUpdateHandler = { [weak self] estado in
                if case .failed = estado {
                    self?.listener?.cancel(); self?.listener = nil
                    self?.cola.asyncAfter(deadline: .now() + 2) { self?.abrir() }
                }
            }
            l.start(queue: cola)
            listener = l
        } catch {
            cola.asyncAfter(deadline: .now() + 2) { [weak self] in self?.abrir() }
        }
    }

    private func nueva(_ c: NWConnection) {
        conn?.cancel()          // solo atendemos a una PC a la vez
        conn = c
        c.stateUpdateHandler = { [weak self, weak c] st in
            guard let self = self, let c = c else { return }
            switch st {
            case .ready: self.alCambiarCliente?(true)
            case .failed, .cancelled: self.cerrar(c)
            default: break
            }
        }
        c.start(queue: cola)
        vigilar(c)
    }

    /// La PC no nos manda nada, pero dejamos una lectura abierta para enterarnos cuando se desconecta
    private func vigilar(_ c: NWConnection) {
        c.receive(minimumIncompleteLength: 1, maximumLength: 64) { [weak self] _, _, fin, error in
            guard let self = self else { return }
            if fin || error != nil { self.cerrar(c); return }
            self.vigilar(c)
        }
    }

    private func cerrar(_ c: NWConnection) {
        guard conn === c else { return }
        conn = nil
        c.cancel()
        alCambiarCliente?(false)
    }

    /// Envía un trozo de audio a la PC (si hay una conectada)
    func enviar(_ datos: Data) {
        cola.async {
            guard let c = self.conn else { return }
            c.send(content: datos, completion: .contentProcessed { _ in })
        }
    }
}
