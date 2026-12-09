import SwiftUI

@main
struct CamUSBApp: App {
    var body: some Scene { WindowGroup { ContentView() } }
}

struct ContentView: View {
    @State private var streamer = CameraStreamer()
    @State private var on = false
    @State private var status = "Detenido"

    var body: some View {
        VStack(spacing: 24) {
            Text(status).font(.title3)
            Button(on ? "Detener" : "Iniciar") {
                on.toggle()
                if on {
                    streamer.onStatus = { s in DispatchQueue.main.async { status = s } }
                    streamer.start()
                    UIApplication.shared.isIdleTimerDisabled = true
                } else {
                    streamer.stop()
                    status = "Detenido"
                    UIApplication.shared.isIdleTimerDisabled = false
                }
            }
            .buttonStyle(.borderedProminent)
        }
    }
}
