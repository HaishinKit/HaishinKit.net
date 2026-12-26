import AVFoundation
import CoreGraphics
import CoreMedia
import CoreVideo
import Foundation
import ScreenCaptureKit

private struct Endpoint: Codable {
    let id: String
    let name: String
    let kind: String
    var ownerPid: pid_t?
}

struct WindowTarget {
    let id: CGWindowID
    let ownerPid: pid_t?

    init?(_ target: String) {
        guard target.hasPrefix("window:") else { return nil }
        let parts = target.dropFirst(7).split(separator: ":", maxSplits: 1, omittingEmptySubsequences: false)
        guard let id = CGWindowID(parts[0]) else { return nil }
        self.id = id
        if parts.count == 1 {
            ownerPid = nil // Older managed clients pass only the public window number.
        } else {
            guard let pid = pid_t(parts[1]), pid > 0 else { return nil }
            ownerPid = pid
        }
    }

    func matches(_ windowID: CGWindowID, owner: pid_t?) -> Bool {
        id == windowID && (ownerPid == nil || ownerPid == owner)
    }
}

struct CapturedFrame {
    let pixels: Data
    let width: Int32
    let height: Int32
    let fullRange: Int32
    let bt709: Int32
}

extension CapturedFrame {
    init(_ buffer: CVPixelBuffer) throws {
        let width = CVPixelBufferGetWidth(buffer) & ~1
        let height = CVPixelBufferGetHeight(buffer) & ~1
        let format = CVPixelBufferGetPixelFormatType(buffer)
        guard width >= 2, height >= 2, width <= 8192, height <= 8192,
              CVPixelBufferGetPlaneCount(buffer) == 2,
              [kCVPixelFormatType_420YpCbCr8BiPlanarVideoRange,
               kCVPixelFormatType_420YpCbCr8BiPlanarFullRange].contains(format) else { throw CaptureError.unsupported }
        let matrix = CVBufferCopyAttachment(buffer, kCVImageBufferYCbCrMatrixKey, nil) as? String
        guard matrix == nil || matrix == kCVImageBufferYCbCrMatrix_ITU_R_601_4 as String ||
            matrix == kCVImageBufferYCbCrMatrix_ITU_R_709_2 as String else { throw CaptureError.unsupported }
        let transfer = CVBufferCopyAttachment(buffer, kCVImageBufferTransferFunctionKey, nil) as? String
        guard transfer != kCVImageBufferTransferFunction_ITU_R_2100_HLG as String &&
            transfer != kCVImageBufferTransferFunction_SMPTE_ST_2084_PQ as String else { throw CaptureError.unsupported }
        self.width = Int32(width); self.height = Int32(height)
        fullRange = format == kCVPixelFormatType_420YpCbCr8BiPlanarFullRange ? 1 : 0
        bt709 = matrix == kCVImageBufferYCbCrMatrix_ITU_R_709_2 as String ? 1 : 0
        guard CVPixelBufferLockBaseAddress(buffer, .readOnly) == kCVReturnSuccess else { throw CaptureError.failed }
        defer { CVPixelBufferUnlockBaseAddress(buffer, .readOnly) }
        var data = Data(count: width * height * 3 / 2)
        try data.withUnsafeMutableBytes { destination in
            for plane in 0..<2 {
                guard let source = CVPixelBufferGetBaseAddressOfPlane(buffer, plane),
                      CVPixelBufferGetBytesPerRowOfPlane(buffer, plane) >= width else { throw CaptureError.failed }
                let stride = CVPixelBufferGetBytesPerRowOfPlane(buffer, plane)
                for row in 0..<(height >> plane) {
                    destination.baseAddress!.advanced(by: plane * width * height + row * width)
                        .copyMemory(from: source.advanced(by: row * stride), byteCount: width)
                }
            }
        }
        pixels = data
    }
}

enum CaptureError: Int32, Error {
    case failed = -1
    case permission = -2
    case unavailable = -3
    case unsupported = -4
    case timeout = -5
    case suspended = -6
}

func sharedContent() throws -> SCShareableContent {
    guard CGPreflightScreenCaptureAccess() else { throw CaptureError.permission }
    let semaphore = DispatchSemaphore(value: 0)
    let result = ContentResult()
    SCShareableContent.getExcludingDesktopWindows(true, onScreenWindowsOnly: true) { content, error in
        result.set(content, error)
        semaphore.signal()
    }
    guard semaphore.wait(timeout: .now() + 10) == .success else { throw CaptureError.timeout }
    return try result.get()
}

private final class ContentResult: @unchecked Sendable {
    let lock = NSLock()
    var content: SCShareableContent?
    var error: Error?
    func set(_ content: SCShareableContent?, _ error: Error?) { lock.withLock { self.content = content; self.error = error } }
    func get() throws -> SCShareableContent {
        try lock.withLock {
            if let error { throw error }
            guard let content else { throw CaptureError.failed }
            return content
        }
    }
}

private final class StartResult: @unchecked Sendable {
    let lock = NSLock()
    var error: Error?
    var cancelled = false
    func set(_ error: Error?) -> Bool { lock.withLock { self.error = error; return cancelled } }
    func cancel() { lock.withLock { cancelled = true } }
    func check() throws { try lock.withLock { if let error { throw error } } }
}

final class Capture: NSObject, AVCaptureVideoDataOutputSampleBufferDelegate, SCStreamOutput, SCStreamDelegate, @unchecked Sendable {
    private let lock = NSLock()
    private let queue = DispatchQueue(label: "com.haishinkit.csharp.capture")
    private var latest: CapturedFrame?
    private var failure: Int32 = 0
    private var stopped = false
    private var camera: AVCaptureSession?
    private var desktop: DesktopCapture?
    private var stream: SCStream?
    private var resize: ScreenResize?
    private var observer: NSObjectProtocol?

    func startCamera(_ id: String, width: Int, height: Int, fps: Int) throws {
        guard AVCaptureDevice.authorizationStatus(for: .video) == .authorized else { throw CaptureError.permission }
        guard let device = AVCaptureDevice(uniqueID: id), device.hasMediaType(.video) else { throw CaptureError.unavailable }
        guard !device.isSuspended else { throw CaptureError.suspended }
        let session = AVCaptureSession()
        session.beginConfiguration()
        session.sessionPreset = .high
        let input = try AVCaptureDeviceInput(device: device)
        let output = AVCaptureVideoDataOutput()
        output.alwaysDiscardsLateVideoFrames = true
        output.videoSettings = [kCVPixelBufferPixelFormatTypeKey as String: kCVPixelFormatType_420YpCbCr8BiPlanarVideoRange]
        output.setSampleBufferDelegate(self, queue: queue)
        guard session.canAddInput(input), session.canAddOutput(output) else { throw CaptureError.unavailable }
        session.addInput(input); session.addOutput(output)
        try device.lockForConfiguration()
        do {
        defer { device.unlockForConfiguration() }
        let candidates = device.formats.filter {
            let size = CMVideoFormatDescriptionGetDimensions($0.formatDescription)
            return size.width >= 2 && size.height >= 2 && size.width <= 8192 && size.height <= 8192
        }
        if let format = candidates.min(by: {
            let a = CMVideoFormatDescriptionGetDimensions($0.formatDescription)
            let b = CMVideoFormatDescriptionGetDimensions($1.formatDescription)
            return abs(Int(a.width) - width) + abs(Int(a.height) - height) < abs(Int(b.width) - width) + abs(Int(b.height) - height)
        }) {
            device.activeFormat = format
            if format.videoSupportedFrameRateRanges.contains(where: { $0.minFrameRate <= Double(fps) && Double(fps) <= $0.maxFrameRate }) {
                device.activeVideoMinFrameDuration = CMTime(value: 1, timescale: Int32(fps))
                device.activeVideoMaxFrameDuration = CMTime(value: 1, timescale: Int32(fps))
            }
        }
        }
        session.commitConfiguration()
        observer = NotificationCenter.default.addObserver(forName: AVCaptureSession.runtimeErrorNotification, object: session, queue: nil) { [weak self] _ in
            self?.fail(CaptureError.failed.rawValue)
        }
        camera = session
        session.startRunning()
        guard session.isRunning else { throw CaptureError.failed }
    }

    func startScreen(_ id: String, fps: Int, width: Int? = nil, height: Int? = nil) throws {
        if id == "desktop" {
            desktop = try DesktopCapture(fps: fps, width: width, height: height)
            return
        }
        let content = try sharedContent()
        let filter: SCContentFilter
        if id.hasPrefix("display:"), let value = UInt32(id.dropFirst(8)), let display = content.displays.first(where: { $0.displayID == value }) {
            filter = SCContentFilter(display: display, excludingWindows: [])
        } else if let target = WindowTarget(id), let window = content.windows.first(where: {
            target.matches($0.windowID, owner: $0.owningApplication?.processID)
        }) {
            filter = SCContentFilter(desktopIndependentWindow: window)
        } else { throw CaptureError.unavailable }
        try startStream(filter, fps: fps, width: width, height: height)
    }

    func startStream(_ filter: SCContentFilter, fps: Int, width: Int?, height: Int?) throws {
        let config = SCStreamConfiguration()
        if let width, let height {
            config.width = width
            config.height = height
        } else {
            resize = ScreenResize(filter: filter, config: config, queue: queue) { [weak self] _ in
                self?.fail(CaptureError.failed.rawValue)
            }
            guard resize != nil else { throw CaptureError.unavailable }
        }
        config.scalesToFit = true
        config.pixelFormat = kCVPixelFormatType_420YpCbCr8BiPlanarVideoRange
        config.colorSpaceName = CGColorSpace.itur_709
        config.minimumFrameInterval = CMTime(value: 1, timescale: Int32(fps))
        config.queueDepth = 3
        config.showsCursor = true
        config.capturesAudio = false
        let capture = SCStream(filter: filter, configuration: config, delegate: self)
        try capture.addStreamOutput(self, type: .screen, sampleHandlerQueue: queue)
        stream = capture
        let semaphore = DispatchSemaphore(value: 0)
        let result = StartResult()
        capture.startCapture { error in
            if result.set(error), error == nil { capture.stopCapture { _ in } }
            semaphore.signal()
        }
        guard semaphore.wait(timeout: .now() + 10) == .success else { result.cancel(); throw CaptureError.timeout }
        try result.check()
    }

    func captureOutput(_ output: AVCaptureOutput, didOutput sampleBuffer: CMSampleBuffer, from connection: AVCaptureConnection) { receive(sampleBuffer) }
    func stream(_ stream: SCStream, didOutputSampleBuffer sampleBuffer: CMSampleBuffer, of type: SCStreamOutputType) {
        guard type == .screen, sampleBuffer.isValid,
            let attachments = CMSampleBufferGetSampleAttachmentsArray(sampleBuffer, createIfNecessary: false) as? [[SCStreamFrameInfo: Any]],
            let frame = attachments.first, let raw = frame[.status] as? Int, let status = SCFrameStatus(rawValue: raw),
            acceptsScreenStatus(status) else { return }
        resize?.observe(frame, stream: stream)
        receive(sampleBuffer)
    }
    func stream(_ stream: SCStream, didStopWithError error: Error) { fail(CaptureError.failed.rawValue) }
    @available(macOS 15.2, *)
    @objc func streamDidBecomeInactive(_ stream: SCStream) { sourceEnded() }
    func sourceEnded() { fail(CaptureError.unavailable.rawValue) }
    func acceptsScreenStatus(_ status: SCFrameStatus) -> Bool {
        switch status {
        case .complete: return true
        case .blank, .suspended, .stopped: sourceEnded(); return false
        default: return false // Idle/static content and startup do not invalidate the source.
        }
    }
    private func receive(_ sample: CMSampleBuffer) {
        guard let image = sample.imageBuffer else { return }
        do {
            let frame = try CapturedFrame(image)
            lock.withLock { if !stopped { latest = frame } }
        } catch { fail((error as? CaptureError)?.rawValue ?? -1) }
    }
    private func fail(_ code: Int32) { lock.withLock { if !stopped { failure = code } } }
    func next() throws -> CapturedFrame? {
        if let desktop { return try desktop.next() }
        return try lock.withLock {
            if failure != 0 { throw CaptureError(rawValue: failure) ?? .failed }
            let frame = latest; latest = nil
            return frame
        }
    }
    func stop() {
        let alreadyStopped = lock.withLock { let value = stopped; stopped = true; latest = nil; return value }
        if alreadyStopped { return }
        desktop?.stop()
        desktop = nil
        if let observer { NotificationCenter.default.removeObserver(observer) }
        observer = nil
        camera?.stopRunning()
        camera = nil
        if let capture = stream {
            let semaphore = DispatchSemaphore(value: 0)
            capture.stopCapture { _ in semaphore.signal() }
            _ = semaphore.wait(timeout: .now() + 5)
            try? capture.removeStreamOutput(self, type: .screen)
        }
        stream = nil
        // Do not return while a queued delegate invocation is still copying an image.
        queue.sync {}
    }
    deinit { stop() }
}

func activeDisplays() throws -> [CGDirectDisplayID] {
    var count: UInt32 = 0
    guard CGGetActiveDisplayList(0, nil, &count) == .success else { throw CaptureError.failed }
    if count == 0 { return [] }
    var displays = [CGDirectDisplayID](repeating: 0, count: Int(count))
    guard CGGetActiveDisplayList(count, &displays, &count) == .success else { throw CaptureError.failed }
    return Array(displays.prefix(Int(count)))
}

private func cameras() -> [Endpoint] {
    AVCaptureDevice.DiscoverySession(deviceTypes: [.builtInWideAngleCamera, .external], mediaType: .video, position: .unspecified).devices.map {
        Endpoint(id: "mac-camera:" + $0.uniqueID, name: $0.localizedName, kind: "camera")
    }
}

private func endpoints(refreshScreens: Bool) -> [Endpoint]? {
    var result = refreshScreens ? [] : cameras()
    if let displays = try? activeDisplays() {
        // Preserve the first single-display choice for existing callers.
        result += displays.map { Endpoint(id: "mac-screen:display:\($0)", name: "Display \($0)", kind: "screen") }
        if !displays.isEmpty {
            result.append(Endpoint(id: "mac-screen:desktop", name: "Desktop (all monitors)", kind: "screen"))
        }
    } else if refreshScreens { return nil }
    // Do not trigger Screen Recording consent simply by opening a device menu.
    if CGPreflightScreenCaptureAccess() {
        guard let content = try? sharedContent() else { return refreshScreens ? nil : result }
        let ownPid = ProcessInfo.processInfo.processIdentifier
        result += content.windows.compactMap { window in
            guard let owner = window.owningApplication, owner.processID > 0, owner.processID != ownPid else { return nil }
            return Endpoint(id: "mac-screen:window:\(window.windowID)", name: owner.applicationName + " — " + (window.title ?? "Untitled"),
                            kind: "screen", ownerPid: owner.processID)
        }
    }
    return result
}

@_cdecl("hk_capture_list")
public func captureList() -> UnsafeMutablePointer<CChar>? {
    encodedEndpoints(endpoints(refreshScreens: false))
}
// Endpoint diagnostics do not need screen metadata or the ScreenCaptureKit timeout.
@_cdecl("hk_capture_list_cameras")
public func captureListCameras() -> UnsafeMutablePointer<CChar>? {
    encodedEndpoints(cameras())
}
// A failed refresh must not look like all windows or displays have gone away.
@_cdecl("hk_capture_refresh_screens")
public func refreshScreens() -> UnsafeMutablePointer<CChar>? {
    encodedEndpoints(endpoints(refreshScreens: true))
}
private func encodedEndpoints(_ devices: [Endpoint]?) -> UnsafeMutablePointer<CChar>? {
    guard let devices,
          let data = try? JSONEncoder().encode(devices), let text = String(data: data, encoding: .utf8) else { return nil }
    return strdup(text)
}
@_cdecl("hk_capture_free_string")
public func captureFreeString(_ text: UnsafeMutablePointer<CChar>) { free(text) }
@_cdecl("hk_capture_open")
public func captureOpen(_ mode: Int32, _ id: UnsafePointer<CChar>, _ width: Int32, _ height: Int32, _ fps: Int32,
                        _ handle: UnsafeMutablePointer<UnsafeMutableRawPointer?>) -> Int32 {
    handle.pointee = nil
    guard mode == 0 || mode == 1 || mode == 2, width >= 2, height >= 2, width <= 8192, height <= 8192, fps >= 1, fps <= 120 else { return -4 }
    let capture = Capture()
    do {
        if mode == 0 { try capture.startCamera(String(cString: id), width: Int(width), height: Int(height), fps: Int(fps)) }
        else { try capture.startScreen(String(cString: id), fps: Int(fps), width: mode == 2 ? Int(width) : nil, height: mode == 2 ? Int(height) : nil) }
        handle.pointee = Unmanaged.passRetained(capture).toOpaque()
        return 0
    } catch { capture.stop(); return (error as? CaptureError)?.rawValue ?? -1 }
}
@_cdecl("hk_capture_next")
public func captureNext(_ handle: UnsafeMutableRawPointer, _ output: UnsafeMutablePointer<UnsafeMutablePointer<UInt8>?>,
                        _ width: UnsafeMutablePointer<Int32>, _ height: UnsafeMutablePointer<Int32>,
                        _ fullRange: UnsafeMutablePointer<Int32>, _ bt709: UnsafeMutablePointer<Int32>) -> Int32 {
    output.pointee = nil
    do {
        guard let frame = try Unmanaged<Capture>.fromOpaque(handle).takeUnretainedValue().next() else { return 0 }
        let bytes = UnsafeMutablePointer<UInt8>.allocate(capacity: frame.pixels.count)
        frame.pixels.copyBytes(to: bytes, count: frame.pixels.count)
        output.pointee = bytes; width.pointee = frame.width; height.pointee = frame.height
        fullRange.pointee = frame.fullRange; bt709.pointee = frame.bt709
        return 1
    } catch { return (error as? CaptureError)?.rawValue ?? -1 }
}
@_cdecl("hk_capture_free_frame")
public func captureFreeFrame(_ bytes: UnsafeMutablePointer<UInt8>) { bytes.deallocate() }
@_cdecl("hk_capture_close")
public func captureClose(_ handle: UnsafeMutableRawPointer) {
    let value = Unmanaged<Capture>.fromOpaque(handle)
    value.takeUnretainedValue().stop()
    value.release()
}
@_cdecl("hk_capture_camera_authorization")
public func cameraAuthorization() -> Int32 { Int32(AVCaptureDevice.authorizationStatus(for: .video).rawValue) }
func hasCameraUsageDescription(_ value: Any?) -> Bool {
    guard let text = value as? String else { return false }
    return !text.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty
}
@_cdecl("hk_capture_request_camera_access")

public func requestCameraAccess() -> Int32 {
    if AVCaptureDevice.authorizationStatus(for: .video) == .notDetermined {
        guard hasCameraUsageDescription(Bundle.main.object(forInfoDictionaryKey: "NSCameraUsageDescription")) else { return -7 }
        AVCaptureDevice.requestAccess(for: .video) { _ in }
    }
    return AVCaptureDevice.authorizationStatus(for: .video) == .authorized ? 1 : 0
}

@_cdecl("hk_capture_screen_authorized")
public func screenAuthorized() -> Int32 { CGPreflightScreenCaptureAccess() ? 1 : 0 }
@_cdecl("hk_capture_request_screen_access")
public func requestScreenAccess() -> Int32 { CGRequestScreenCaptureAccess() ? 1 : 0 }
