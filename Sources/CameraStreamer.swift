import AVFoundation
import VideoToolbox
import Network

/// Captura la cámara, codifica H.264 y lo envía como Annex B por TCP (puerto 5000).
final class CameraStreamer: NSObject, AVCaptureVideoDataOutputSampleBufferDelegate {
    private let session = AVCaptureSession()
    private let queue = DispatchQueue(label: "camusb")
    private var enc: VTCompressionSession?
    private var listener: NWListener?
    private var conn: NWConnection?
    private var forceKey = true
    private let startCode = Data([0, 0, 0, 1])
    var onStatus: ((String) -> Void)?

    // Ajustes: cámbialos aquí
    private let bitrate = 8_000_000
    private let fps: Int32 = 30

    func start() {
        startServer()
        AVCaptureDevice.requestAccess(for: .video) { ok in
            guard ok else { self.onStatus?("Sin permiso de cámara"); return }
            self.queue.async { self.setupCamera() }
        }
    }

    func stop() {
        session.stopRunning()
        conn?.cancel(); listener?.cancel()
        if let e = enc { VTCompressionSessionInvalidate(e) }
        enc = nil
    }

    private func startServer() {
        do {
            let l = try NWListener(using: .tcp, on: 5000)
            l.newConnectionHandler = { [weak self] c in
                guard let self = self else { return }
                self.conn?.cancel()
                self.conn = c
                c.start(queue: self.queue)
                self.forceKey = true
                self.onStatus?("PC conectada")
            }
            l.start(queue: queue)
            listener = l
            onStatus?("Esperando a la PC (puerto 5000)")
        } catch { onStatus?("Error de red: \(error)") }
    }

    private func setupCamera() {
        session.beginConfiguration()
        session.sessionPreset = .hd1920x1080
        guard let dev = AVCaptureDevice.default(.builtInWideAngleCamera, for: .video, position: .back),
              let input = try? AVCaptureDeviceInput(device: dev),
              session.canAddInput(input) else { return }
        session.addInput(input)
        let out = AVCaptureVideoDataOutput()
        out.alwaysDiscardsLateVideoFrames = true
        out.setSampleBufferDelegate(self, queue: queue)
        if session.canAddOutput(out) { session.addOutput(out) }
        out.connection(with: .video)?.videoOrientation = .landscapeRight
        session.commitConfiguration()
        if (try? dev.lockForConfiguration()) != nil {
            dev.activeVideoMinFrameDuration = CMTime(value: 1, timescale: fps)
            dev.activeVideoMaxFrameDuration = CMTime(value: 1, timescale: fps)
            dev.unlockForConfiguration()
        }
        session.startRunning()
    }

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
    }

    func captureOutput(_ output: AVCaptureOutput, didOutput sb: CMSampleBuffer, from c: AVCaptureConnection) {
        guard let px = CMSampleBufferGetImageBuffer(sb) else { return }
        if enc == nil { makeEncoder(w: CVPixelBufferGetWidth(px), h: CVPixelBufferGetHeight(px)) }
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
}
