import Darwin
import Foundation
import CoreMedia
import CoreVideo
@preconcurrency import ScreenCaptureKit

public typealias HKFrame = @convention(c) (UnsafeRawPointer?, Int32, Int32, Int32) -> Int32

// Only the calling worker invokes the managed function pointer. Picker and
// stream callbacks never retain it, including after cancellation during start.
@available(macOS 14.0, *)
private final class Sharing: NSObject, SCContentSharingPickerObserver, SCStreamOutput, SCStreamDelegate {
    private static var active: Sharing? // main queue only
    private let config = SCStreamConfiguration()
    private let queue = DispatchQueue(label: "com.haishinkit.desktop")
    private var resize: ScreenResize?
    private let useSourceSize: Bool
    private var capture: SCStream?
    private let condition = NSCondition()
    private var announceStart = false
    private var latest: CMSampleBuffer?
    private var error: String?

    init(_ width: Int32, _ height: Int32, _ rate: Int32) {
        useSourceSize = width == 0 && height == 0
        super.init()
        if !useSourceSize {
            config.width = Int(width)
            config.height = Int(height)
        }
        config.minimumFrameInterval = CMTime(value: 1, timescale: rate)
        config.pixelFormat = kCVPixelFormatType_32BGRA
        config.queueDepth = 3
        config.capturesAudio = false
        config.scalesToFit = true
        config.showsCursor = true
    }

    func present() {
        guard Self.active == nil else { fail("A screen picker session is already active."); return }
        Self.active = self
        let picker = SCContentSharingPicker.shared
        var options = SCContentSharingPickerConfiguration()
        options.allowedPickerModes = [.singleDisplay, .singleWindow]
        picker.defaultConfiguration = options
        picker.add(self)
        picker.isActive = true
        picker.present()
    }

    func close() {
        guard Self.active === self else { return }
        Self.active = nil
        let picker = SCContentSharingPicker.shared
        picker.remove(self)
        picker.isActive = false
        capture?.stopCapture(completionHandler: nil)
        capture = nil
    }

    func contentSharingPicker(_ picker: SCContentSharingPicker, didCancelFor stream: SCStream?) {
        if stream == nil { fail("Screen sharing cancelled.") }
    }
    func contentSharingPickerStartDidFailWithError(_ error: Error) { fail(error.localizedDescription) }
    func stream(_ stream: SCStream, didStopWithError error: Error) { fail(error.localizedDescription) }
    @available(macOS 15.2, *)
    @objc func streamDidBecomeInactive(_ stream: SCStream) { fail("The shared window closed.") }

    func contentSharingPicker(_ picker: SCContentSharingPicker, didUpdateWith filter: SCContentFilter, for stream: SCStream?) {
        DispatchQueue.main.async { [self] in
            guard Self.active === self else { return }
            if let stream {
                guard stream === self.capture else { return }
                stream.updateContentFilter(filter) { if let error = $0 { self.fail(error.localizedDescription) } }
                return
            }
            guard self.capture == nil else { return }
            if self.useSourceSize {
                self.resize = ScreenResize(filter: filter, config: self.config, queue: self.queue) { [weak self] error in
                    self?.fail(error.localizedDescription)
                }
                guard self.resize != nil else { self.fail("Cannot determine screen capture dimensions."); return }
            }
            let source = SCStream(filter: filter, configuration: self.config, delegate: self)
            do {
                try source.addStreamOutput(self, type: .screen, sampleHandlerQueue: self.queue)
                self.capture = source
                source.startCapture { error in
                    if let error { self.fail(error.localizedDescription); return }
                    self.condition.lock()
                    self.announceStart = true
                    self.condition.signal()
                    self.condition.unlock()
                    DispatchQueue.main.async {
                        if self.capture !== source { source.stopCapture(completionHandler: nil) }
                    }
                }
            } catch { self.fail(error.localizedDescription) }
        }
    }

    private func fail(_ message: String) {
        condition.lock()
        error = message
        condition.signal()
        condition.unlock()
    }

    func stream(_ stream: SCStream, didOutputSampleBuffer sample: CMSampleBuffer, of type: SCStreamOutputType) {
        guard type == .screen, sample.isValid,
              let info = CMSampleBufferGetSampleAttachmentsArray(sample, createIfNecessary: false) as? [[SCStreamFrameInfo: Any]],
              let frame = info.first, let status = frame[.status] as? Int else { return }
        if status == SCFrameStatus.stopped.rawValue { fail("Screen sharing stopped."); return }
        if status == SCFrameStatus.blank.rawValue { fail("Shared content became unavailable."); return }
        guard status == SCFrameStatus.complete.rawValue else { return }
        resize?.observe(frame, stream: stream)
        condition.lock()
        latest = sample
        condition.signal()
        condition.unlock()
    }

    func run(_ receive: HKFrame) -> String? {
        DispatchQueue.main.async { self.present() }
        defer { DispatchQueue.main.async { self.close() } }
        while true {
            condition.lock()
            if latest == nil && error == nil && !announceStart { _ = condition.wait(until: Date(timeIntervalSinceNow: 0.05)) }
            let (sample, failure, started) = (latest, error, announceStart)
            latest = nil
            announceStart = false
            condition.unlock()
            if let failure { return failure }
            // Only this worker can call the managed receiver. Older clients
            // see the stream-start marker as an ordinary cancellation poll.
            if started && receive(nil, -1, 0, 0) == 0 { return nil }
            guard let buffer = sample?.imageBuffer else {
                if !started && receive(nil, 0, 0, 0) == 0 { return nil }
                continue
            }
            guard CVPixelBufferGetPixelFormatType(buffer) == kCVPixelFormatType_32BGRA,
                  CVPixelBufferLockBaseAddress(buffer, .readOnly) == kCVReturnSuccess else { return "Cannot lock BGRA frame." }
            defer { CVPixelBufferUnlockBaseAddress(buffer, .readOnly) }
            guard let base = CVPixelBufferGetBaseAddress(buffer) else { return "Missing frame data." }
            if receive(UnsafeRawPointer(base), Int32(CVPixelBufferGetWidth(buffer)), Int32(CVPixelBufferGetHeight(buffer)),
                       Int32(CVPixelBufferGetBytesPerRow(buffer))) == 0 { return nil }
        }
    }
}

// A separate symbol keeps source-sized requests from passing 0×0 to older bridges.
@_cdecl("hk_screen_mac_source")
public func captureSource(_ rate: Int32, _ receive: HKFrame,
                          _ message: UnsafeMutablePointer<CChar>, _ capacity: Int32) -> Int32 {
    capture(0, 0, rate, receive, message, capacity)
}

@_cdecl("hk_screen_mac")
public func capture(_ width: Int32, _ height: Int32, _ rate: Int32, _ receive: HKFrame,
                    _ message: UnsafeMutablePointer<CChar>, _ capacity: Int32) -> Int32 {
    guard #available(macOS 14.0, *), !Thread.isMainThread, capacity > 0 else { return -1 }
    guard let failure = Sharing(width, height, rate).run(receive) else { return 0 }
    failure.withCString { _ = strlcpy(message, $0, Int(capacity)) }
    return -1
}
