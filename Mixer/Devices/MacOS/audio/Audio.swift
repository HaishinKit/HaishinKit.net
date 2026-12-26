import AVFoundation
import AudioToolbox
import CoreAudio
import Foundation

private let inputPrefix = "mac-audio-in:"
private let outputPrefix = "mac-audio-out:"
private typealias Disconnect = @convention(c) () -> Void
private typealias Cancelled = @convention(c) () -> Int32

private func check(_ status: OSStatus) throws {
    if status != noErr { throw AudioError.status(status) }
}
private enum AudioError: Error { case status(OSStatus) }
private func code(_ error: Error) -> Int32 {
    if case let AudioError.status(status) = error { return status }
    return Int32(clamping: (error as NSError).code)
}
private func property(_ selector: AudioObjectPropertySelector, scope: AudioObjectPropertyScope = kAudioObjectPropertyScopeGlobal) -> AudioObjectPropertyAddress {
    AudioObjectPropertyAddress(mSelector: selector, mScope: scope, mElement: kAudioObjectPropertyElementMain)
}
private func text(_ device: AudioDeviceID, _ selector: AudioObjectPropertySelector) -> String? {
    var address = property(selector)
    var value: Unmanaged<CFString>?
    var size = UInt32(MemoryLayout<Unmanaged<CFString>?>.size)
    guard AudioObjectGetPropertyData(device, &address, 0, nil, &size, &value) == noErr else { return nil }
    return value?.takeRetainedValue() as String?
}
private func deviceIDs() throws -> [AudioDeviceID] {
    var address = property(kAudioHardwarePropertyDevices)
    var size: UInt32 = 0
    try check(AudioObjectGetPropertyDataSize(AudioObjectID(kAudioObjectSystemObject), &address, 0, nil, &size))
    if size == 0 { return [] }
    var ids = [AudioDeviceID](repeating: 0, count: Int(size) / MemoryLayout<AudioDeviceID>.size)
    try ids.withUnsafeMutableBytes { bytes in
        try check(AudioObjectGetPropertyData(AudioObjectID(kAudioObjectSystemObject), &address, 0, nil, &size, bytes.baseAddress!))
    }
    return ids
}
private func channels(_ device: AudioDeviceID, playback: Bool) -> Int {
    var address = property(kAudioDevicePropertyStreamConfiguration,
        scope: playback ? kAudioDevicePropertyScopeOutput : kAudioDevicePropertyScopeInput)
    var size: UInt32 = 0
    guard AudioObjectGetPropertyDataSize(device, &address, 0, nil, &size) == noErr, size >= MemoryLayout<AudioBufferList>.size else { return 0 }
    let storage = UnsafeMutableRawPointer.allocate(byteCount: Int(size), alignment: MemoryLayout<AudioBufferList>.alignment)
    defer { storage.deallocate() }
    guard AudioObjectGetPropertyData(device, &address, 0, nil, &size, storage) == noErr else { return 0 }
    return UnsafeMutableAudioBufferListPointer(storage.assumingMemoryBound(to: AudioBufferList.self)).reduce(0) { $0 + Int($1.mNumberChannels) }
}
private func defaultDevice(playback: Bool) throws -> AudioDeviceID {
    var address = property(playback ? kAudioHardwarePropertyDefaultOutputDevice : kAudioHardwarePropertyDefaultInputDevice)
    var device = AudioDeviceID(kAudioObjectUnknown)
    var size = UInt32(MemoryLayout<AudioDeviceID>.size)
    try check(AudioObjectGetPropertyData(AudioObjectID(kAudioObjectSystemObject), &address, 0, nil, &size, &device))
    guard device != kAudioObjectUnknown else { throw AudioError.status(-2) }
    return device
}
private func find(_ uid: String, playback: Bool) throws -> AudioDeviceID {
    for id in try deviceIDs() where text(id, kAudioDevicePropertyDeviceUID) == uid && channels(id, playback: playback) > 0 { return id }
    throw AudioError.status(-2)
}

// The 100 ms stereo ring bounds latency/memory. Native callbacks never call a PCM provider in C#.
private final class AudioStream: NSObject, AVCaptureAudioDataOutputSampleBufferDelegate, @unchecked Sendable {
    let engine = AVAudioEngine()
    let condition = NSCondition()
    let captureLock = NSLock()
    var ring = [Int16](repeating: 0, count: 4800 * 2)
    var first = 0, count = 0
    var stopped = false, closed = false
    var error: Int32 = 0
    var disconnect: Disconnect?
    var notifications = 0
    var observer: NSObjectProtocol?
    var source: AVAudioSourceNode?
    var captureSession: AVCaptureSession?
    let captureQueue = DispatchQueue(label: "HaishinKit.macOS.microphone")
    var captureFormat: AVAudioFormat?
    var captureConverter: AVAudioConverter?
    var captureDeviceObserver: NSObjectProtocol?
    let playback: Bool

    init(playback: Bool, disconnect: @escaping Disconnect) {
        self.playback = playback
        self.disconnect = disconnect
        super.init()
    }

    func stop() { condition.lock(); stopped = true; condition.broadcast(); condition.unlock() }
    func fail(_ status: Int32) {
        condition.lock()
        guard !closed && !stopped && error == 0 else { condition.unlock(); return }
        error = status == 0 ? -1 : status
        stopped = true
        notifications += 1
        let callback = disconnect
        condition.broadcast()
        condition.unlock()
        callback?()
        condition.lock(); notifications -= 1; condition.broadcast(); condition.unlock()
    }

    func start(device: AudioDeviceID) throws {
        if !playback { try setupInput(device: device); return }
        let io = engine.outputNode
        func select(_ unit: AudioUnit?) throws {
            guard let unit else { throw AudioError.status(-2) }
            var selected = device
            try check(AudioUnitSetProperty(unit, kAudioOutputUnitProperty_CurrentDevice,
                kAudioUnitScope_Global, 0, &selected, UInt32(MemoryLayout<AudioDeviceID>.size)))
        }
        if #available(macOS 27.0, *) { try io.withAudioUnit { try select($0) } }
        else { try select(io.audioUnit) }
        try setupOutput()
        engine.prepare()
        try engine.start()
        observer = NotificationCenter.default.addObserver(forName: .AVAudioEngineConfigurationChange,
            object: engine, queue: nil) { [weak self] _ in self?.fail(-6) }
    }

    private func setupOutput() throws {
        guard let format = AVAudioFormat(commonFormat: .pcmFormatFloat32, sampleRate: 48000,
            channels: 2, interleaved: false) else { throw AudioError.status(-1) }
        let source = AVAudioSourceNode(format: format) { [weak self] silence, _, frames, buffers in
            let output = UnsafeMutableAudioBufferListPointer(buffers)
            guard output.count == 2, let left = output[0].mData?.assumingMemoryBound(to: Float.self),
                  let right = output[1].mData?.assumingMemoryBound(to: Float.self) else { return -1 }
            guard let self else {
                left.initialize(repeating: 0, count: Int(frames)); right.initialize(repeating: 0, count: Int(frames))
                silence.pointee = true; return noErr
            }
            condition.lock()
            let available = stopped ? 0 : min(Int(frames), count / 2)
            for i in 0..<available {
                left[i] = Float(ring[first]) / 32768
                right[i] = Float(ring[(first + 1) % ring.count]) / 32768
                first = (first + 2) % ring.count
            }
            for i in available..<Int(frames) { left[i] = 0; right[i] = 0 }
            count -= available * 2
            silence.pointee = ObjCBool(available == 0)
            condition.broadcast(); condition.unlock()
            return noErr
        }
        self.source = source
        engine.attach(source)
        if #available(macOS 27.0, *) { try engine.connectNode(source, to: engine.mainMixerNode, format: format) }
        else { engine.connect(source, to: engine.mainMixerNode, format: format) }
    }

    private func setupInput(device: AudioDeviceID) throws {
        guard let uid = text(device, kAudioDevicePropertyDeviceUID), let microphone = AVCaptureDevice(uniqueID: uid) else {
            throw AudioError.status(-2)
        }
        let session = AVCaptureSession()
        let input = try AVCaptureDeviceInput(device: microphone)
        let output = AVCaptureAudioDataOutput()
        session.beginConfiguration()
        guard session.canAddInput(input), session.canAddOutput(output) else {
            session.commitConfiguration(); throw AudioError.status(-2)
        }
        session.addInput(input); session.addOutput(output)
        output.setSampleBufferDelegate(self, queue: captureQueue)
        session.commitConfiguration()
        captureSession = session
        observer = NotificationCenter.default.addObserver(forName: AVCaptureSession.runtimeErrorNotification,
            object: session, queue: nil) { [weak self] _ in self?.fail(-6) }
        captureDeviceObserver = NotificationCenter.default.addObserver(forName: AVCaptureDevice.wasDisconnectedNotification,
            object: microphone, queue: nil) { [weak self] _ in self?.fail(-6) }
        session.startRunning()
        guard session.isRunning else { throw AudioError.status(-2) }
    }

    func captureOutput(_ output: AVCaptureOutput, didOutput sampleBuffer: CMSampleBuffer, from connection: AVCaptureConnection) {
        autoreleasepool {
            do {
                guard let description = CMSampleBufferGetFormatDescription(sampleBuffer) else { throw AudioError.status(-1) }
                let format: AVAudioFormat
                if #available(macOS 27.0, *) {
                    guard let value = AVAudioFormat(formatDescription: description) else { throw AudioError.status(-1) }
                    format = value
                } else { format = AVAudioFormat(cmAudioFormatDescription: description) }
                let frames = CMSampleBufferGetNumSamples(sampleBuffer)
                guard frames > 0, frames <= 192000, format.channelCount > 0, format.channelCount <= 64,
                      let pcm = AVAudioPCMBuffer(pcmFormat: format, frameCapacity: AVAudioFrameCount(frames)),
                      let stereo = AVAudioFormat(commonFormat: .pcmFormatInt16, sampleRate: 48000,
                          channels: 2, interleaved: true) else { throw AudioError.status(-1) }
                pcm.frameLength = AVAudioFrameCount(frames)
                try check(CMSampleBufferCopyPCMDataIntoAudioBufferList(sampleBuffer, at: 0, frameCount: Int32(frames),
                    into: pcm.mutableAudioBufferList))
                if captureFormat != format {
                    guard let converter = AVAudioConverter(from: format, to: stereo) else { throw AudioError.status(-1) }
                    converter.channelMap = format.channelCount == 1 ? [0, 0] : [0, 1]
                    converter.primeMethod = .none
                    captureConverter = converter; captureFormat = format
                }
                guard let converter = captureConverter else { throw AudioError.status(-1) }
                convertCapture(pcm, converter: converter, stereo: stereo)
            } catch { fail(code(error)) }
        }
    }

    private func convertCapture(_ buffer: AVAudioPCMBuffer, converter: AVAudioConverter, stereo: AVAudioFormat) {
        captureLock.lock(); defer { captureLock.unlock() }
        let capacity = AVAudioFrameCount(ceil(Double(buffer.frameLength) * 48000 / buffer.format.sampleRate)) + 32
        guard let converted = AVAudioPCMBuffer(pcmFormat: stereo, frameCapacity: capacity) else { fail(-1); return }
        var supplied = false
        var conversionError: NSError?
        let status = converter.convert(to: converted, error: &conversionError) { _, state in
            if supplied { state.pointee = .noDataNow; return nil }
            supplied = true; state.pointee = .haveData; return buffer
        }
        guard status != .error, conversionError == nil, let samples = converted.int16ChannelData?[0] else {
            fail(-1); return
        }
        append(samples, samples: Int(converted.frameLength) * 2)
    }

    private func append(_ input: UnsafePointer<Int16>, samples: Int) {
        condition.lock(); defer { condition.unlock() }
        if stopped { return }
        // Retain the newest 100 ms if the consumer stalls.
        let incoming = min(samples, ring.count)
        let dropped = max(0, count + incoming - ring.count)
        first = (first + dropped) % ring.count; count -= dropped
        for i in 0..<incoming { ring[(first + count + i) % ring.count] = input[samples - incoming + i] }
        count += incoming
        condition.broadcast()
    }

    func transfer(_ pcm: UnsafeMutablePointer<Int16>, frames: Int, timeoutMs: Int32 = 0) -> Int32 {
        guard frames > 0, frames <= 4800 else { return -1 }
        let samples = frames * 2
        condition.lock(); defer { condition.unlock() }
        var previousCount = ring.count + 1
        var deadline: UInt64 = 0
        while !stopped && (playback ? ring.count - count < samples : count < samples) {
            var interval = 0.25
            if playback && timeoutMs > 0 {
                // The render callback can consume less than one write. Ignore wakeups without progress.
                let now = DispatchTime.now().uptimeNanoseconds
                if count < previousCount {
                    deadline = now + UInt64(timeoutMs) * 1_000_000
                    previousCount = count
                }
                if now >= deadline { return -2 }
                interval = min(interval, Double(deadline - now) / 1_000_000_000)
            }
            _ = condition.wait(until: Date(timeIntervalSinceNow: interval))
        }
        if stopped { return error == 0 ? 0 : error }
        if playback {
            for i in 0..<samples { ring[(first + count + i) % ring.count] = pcm[i] }
            count += samples
        } else {
            for i in 0..<samples { pcm[i] = ring[(first + i) % ring.count] }
            first = (first + samples) % ring.count; count -= samples
        }
        condition.broadcast()
        return 1
    }

    func close() {
        condition.lock(); closed = true; stopped = true; condition.broadcast()
        while notifications > 0 { condition.wait() }
        disconnect = nil
        condition.unlock()
        if let observer { NotificationCenter.default.removeObserver(observer) }
        observer = nil
        engine.stop()
        if let captureDeviceObserver { NotificationCenter.default.removeObserver(captureDeviceObserver) }
        captureDeviceObserver = nil
        if let captureSession {
            for output in captureSession.outputs { (output as? AVCaptureAudioDataOutput)?.setSampleBufferDelegate(nil, queue: nil) }
            captureSession.stopRunning()
            captureQueue.sync { }
            self.captureSession = nil
        }
        if let source { engine.detach(source); self.source = nil }

    }
}

@_cdecl("hk_mac_audio_authorization")
public func audioAuthorization() -> Int32 { Int32(AVCaptureDevice.authorizationStatus(for: .audio).rawValue) }

// The raw UID is borrowed only for the synchronous callback, like the strings in hk_mac_audio_list.
@_cdecl("hk_mac_audio_default_output")
public func defaultAudioOutput(_ callback: @convention(c) (UnsafePointer<CChar>) -> Void) -> Int32 {
    do {
        let device = try defaultDevice(playback: true)
        guard let uid = text(device, kAudioDevicePropertyDeviceUID), !uid.isEmpty, !uid.utf8.contains(0),
              channels(device, playback: true) > 0 else { return -2 }
        uid.withCString { callback($0) }
        return 0
    } catch { return code(error) }
}

@_cdecl("hk_mac_audio_list")
public func listAudio(_ callback: @convention(c) (UnsafePointer<CChar>, UnsafePointer<CChar>, Int32) -> Void) -> Int32 {
    do {
        let devices = try deviceIDs()
        for playback in [false, true] {
            let preferred = try? defaultDevice(playback: playback)
            let ordered = preferred.map { first in [first] + devices.filter { $0 != first } } ?? devices
            for device in ordered where channels(device, playback: playback) > 0 {
                guard let uid = text(device, kAudioDevicePropertyDeviceUID), let name = text(device, kAudioObjectPropertyName) else { continue }
                let id = (playback ? outputPrefix : inputPrefix) + uid
                id.withCString { id in name.withCString { callback(id, $0, playback ? 1 : 0) } }
            }
        }
        return 0
    } catch { return code(error) }
}

@_cdecl("hk_mac_audio_open")
public func openAudio(_ uid: UnsafePointer<CChar>, _ playback: Int32, _ disconnect: @escaping @convention(c) () -> Void,
                      _ cancelled: @escaping @convention(c) () -> Int32,
                      _ status: UnsafeMutablePointer<Int32>) -> UnsafeMutableRawPointer? {
    status.pointee = -1
    return autoreleasepool {
        do {
            guard playback == 0 || playback == 1 else { return nil }
            if cancelled() != 0 { status.pointee = -5; return nil }
            let device = try find(String(cString: uid), playback: playback != 0)
            if playback == 0 {
                var authorization = AVCaptureDevice.authorizationStatus(for: .audio)
                if authorization == .notDetermined {
                    guard let usage = Bundle.main.object(forInfoDictionaryKey: "NSMicrophoneUsageDescription") as? String,
                          !usage.isEmpty else { status.pointee = -3; return nil }
                    let finished = DispatchSemaphore(value: 0)
                    AVCaptureDevice.requestAccess(for: .audio) { _ in finished.signal() }
                    while finished.wait(timeout: .now() + 0.1) == .timedOut {
                        if cancelled() != 0 { status.pointee = -5; return nil }
                    }
                    authorization = AVCaptureDevice.authorizationStatus(for: .audio)
                }
                guard authorization == .authorized else { status.pointee = -4; return nil }
            }
            if cancelled() != 0 { status.pointee = -5; return nil }
            let stream = AudioStream(playback: playback != 0, disconnect: disconnect)
            do { try stream.start(device: device) }
            catch { stream.close(); throw error }
            status.pointee = 0
            return Unmanaged.passRetained(stream).toOpaque()
        } catch { status.pointee = code(error); return nil }
    }
}

@_cdecl("hk_mac_audio_transfer")
public func transferAudio(_ stream: UnsafeMutableRawPointer, _ pcm: UnsafeMutablePointer<Int16>, _ frames: Int32) -> Int32 {
    Unmanaged<AudioStream>.fromOpaque(stream).takeUnretainedValue().transfer(pcm, frames: Int(frames))
}
@_cdecl("hk_mac_audio_write")
public func writeAudio(_ stream: UnsafeMutableRawPointer, _ pcm: UnsafeMutablePointer<Int16>,
                       _ frames: Int32, _ timeoutMs: Int32) -> Int32 {
    let instance = Unmanaged<AudioStream>.fromOpaque(stream).takeUnretainedValue()
    guard instance.playback, timeoutMs > 0 else { return -1 }
    return instance.transfer(pcm, frames: Int(frames), timeoutMs: timeoutMs)
}
@_cdecl("hk_mac_audio_stop")
public func stopAudio(_ stream: UnsafeMutableRawPointer) { Unmanaged<AudioStream>.fromOpaque(stream).takeUnretainedValue().stop() }
@_cdecl("hk_mac_audio_close")
public func closeAudio(_ stream: UnsafeMutableRawPointer) {
    let instance = Unmanaged<AudioStream>.fromOpaque(stream).takeRetainedValue()
    instance.close()
}
