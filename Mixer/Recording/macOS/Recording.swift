import AVFoundation
import CoreMedia
import CoreVideo
import Foundation
import IOSurface

private enum RecordingError: Error, LocalizedError {
    case invalidInput, failed, timeout, noSamples, queueFull
    var errorDescription: String? {
        switch self {
        case .invalidInput: return "Invalid MP4 input geometry, samples or timestamps."
        case .failed: return "AVAssetWriter could not accept the recording data."
        case .timeout: return "Timed out while finalizing the MP4 recording."
        case .noSamples: return "Every enabled MP4 track must receive samples before finalization."
        case .queueFull: return "MP4 recording cannot keep up or one track has outrun the other."
        }
    }
}

private final class Recording {
    let destination: URL
    let temporary: URL
    let writer: AVAssetWriter
    let video: AVAssetWriterInput
    let audio: AVAssetWriterInput?
    let videoReceiver: AVAssetWriterInput.PixelBufferReceiver
    let audioReceiver: AVAssetWriterInput.SampleBufferReceiver?
    let pixelPool: CVPixelBufferPool
    let width: Int
    let height: Int
    private var videoPTS: Int64 = -1
    private var audioEnd: CMTime = .invalid
    private var finished = false
    private var pendingVideo: [(CVPixelBuffer, CMTime)] = []
    private var pendingAudio: [(CMSampleBuffer, Int)] = []
    private var pendingAudioFrames = 0
    private let maxVideoFrames: Int

    init(path: String, width: Int, height: Int, fps: Int, bitrate: Int, audioBitrate: Int, withAudio: Bool) throws {
        guard width >= 2, height >= 2, width <= 4096, height <= 4096,
              width % 2 == 0, height % 2 == 0, fps > 0, fps <= 240,
              bitrate > 0, audioBitrate > 0 else { throw RecordingError.invalidInput }
        self.width = width; self.height = height
        destination = URL(fileURLWithPath: path)
        guard !FileManager.default.fileExists(atPath: path) else { throw CocoaError(.fileWriteFileExists) }
        temporary = destination.deletingLastPathComponent().appendingPathComponent(".haishinkit-\(UUID().uuidString).partial")
        let pending = temporary
        let createdWriter = try AVAssetWriter(url: pending, fileType: .mp4)
        writer = createdWriter
        var initialized = false
        defer {
            if !initialized { createdWriter.cancelWriting(); try? FileManager.default.removeItem(at: pending) }
        }
        video = AVAssetWriterInput(mediaType: .video, outputSettings: [
            AVVideoCodecKey: AVVideoCodecType.h264, AVVideoWidthKey: width, AVVideoHeightKey: height,
            AVVideoCompressionPropertiesKey: [AVVideoAverageBitRateKey: bitrate,
                AVVideoExpectedSourceFrameRateKey: fps, AVVideoMaxKeyFrameIntervalKey: fps * 2,
                AVVideoAllowFrameReorderingKey: false],
            AVVideoColorPropertiesKey: [AVVideoColorPrimariesKey: AVVideoColorPrimaries_SMPTE_C,
                AVVideoTransferFunctionKey: AVVideoTransferFunction_ITU_R_709_2,
                AVVideoYCbCrMatrixKey: AVVideoYCbCrMatrix_ITU_R_601_4]])
        guard writer.canAdd(video) else { throw RecordingError.failed }
        videoReceiver = writer.inputPixelBufferReceiver(for: video, pixelBufferAttributes: nil)
        var pool: CVPixelBufferPool?
        let attributes: [String: Any] = [
            kCVPixelBufferPixelFormatTypeKey as String: kCVPixelFormatType_420YpCbCr8BiPlanarVideoRange,
            kCVPixelBufferWidthKey as String: width, kCVPixelBufferHeightKey as String: height,
            kCVPixelBufferIOSurfacePropertiesKey as String: [:]]
        guard CVPixelBufferPoolCreate(nil, nil, attributes as CFDictionary, &pool) == kCVReturnSuccess,
              let pool else { throw RecordingError.failed }
        pixelPool = pool
        // CVPixelBuffer/IOSurface allocations include row and plane alignment; packed
        // NV12 input bytes undercount the memory held by portrait/narrow frame queues.
        var probe: CVPixelBuffer?
        guard CVPixelBufferPoolCreatePixelBuffer(nil, pool, &probe) == kCVReturnSuccess,
              let probe else { throw RecordingError.failed }
        var allocation = CVPixelBufferGetDataSize(probe)
        if let surface = CVPixelBufferGetIOSurface(probe)?.takeUnretainedValue() {
            allocation = max(allocation, IOSurfaceGetAllocSize(surface))
        }
        guard allocation > 0 else { throw RecordingError.failed }
        maxVideoFrames = max(2, min(fps * 2, 64 * 1024 * 1024 / allocation))
        if withAudio {
            audio = AVAssetWriterInput(mediaType: .audio, outputSettings: [
                AVFormatIDKey: kAudioFormatMPEG4AAC, AVSampleRateKey: 48000,
                AVNumberOfChannelsKey: 2, AVEncoderBitRateKey: audioBitrate])
            guard writer.canAdd(audio!) else { throw RecordingError.failed }
            audioReceiver = writer.inputReceiver(for: audio!)
        } else { audio = nil; audioReceiver = nil }
        try writer.start()
        writer.startSession(atSourceTime: .zero)
        initialized = true
    }

    // Never wait for one input before accepting the other: the MP4 interleaver can
    // backpressure video until a later AAC packet arrives (and vice versa).
    private func drain() throws {
        guard !finished, writer.status == .writing else { throw writer.error ?? RecordingError.failed }
        var advanced = true
        while advanced {
            advanced = false
            if let (pixel, time) = pendingVideo.first,
               try videoReceiver.appendImmediately(CVReadOnlyPixelBuffer(unsafeBuffer: pixel), with: time) {
                pendingVideo.removeFirst(); advanced = true
            }
            if let (sample, frames) = pendingAudio.first, let audioReceiver,
               try audioReceiver.appendImmediately(CMReadySampleBuffer(unsafeBuffer: sample)) {
                pendingAudio.removeFirst(); pendingAudioFrames -= frames; advanced = true
            }
        }
    }

    private func waitForCapacity(video: Bool, audioFrames: Int = 0) throws {
        let deadline = DispatchTime.now().uptimeNanoseconds + 10_000_000_000
        while true {
            try drain()
            if video ? pendingVideo.count < maxVideoFrames : pendingAudioFrames + audioFrames <= 96000 { return }
            guard DispatchTime.now().uptimeNanoseconds < deadline else { throw RecordingError.queueFull }
            Thread.sleep(forTimeInterval: 0.001)
        }
    }

    func appendVideo(_ data: UnsafePointer<UInt8>, pts: Int64) throws {
        guard pts >= 0, pts > videoPTS else { throw RecordingError.invalidInput }
        try waitForCapacity(video: true)
        var optional: CVPixelBuffer?
        guard CVPixelBufferPoolCreatePixelBuffer(nil, pixelPool, &optional) == kCVReturnSuccess,
              let pixel = optional else { throw RecordingError.failed }
        guard CVPixelBufferLockBaseAddress(pixel, []) == kCVReturnSuccess else { throw RecordingError.failed }
        for plane in 0..<2 {
            let target = CVPixelBufferGetBaseAddressOfPlane(pixel, plane)!
            let stride = CVPixelBufferGetBytesPerRowOfPlane(pixel, plane)
            let source = data.advanced(by: plane == 0 ? 0 : width * height)
            for row in 0..<(height >> plane) { memcpy(target.advanced(by: row * stride), source.advanced(by: row * width), width) }
        }
        CVPixelBufferUnlockBaseAddress(pixel, [])
        CVBufferSetAttachment(pixel, kCVImageBufferYCbCrMatrixKey, kCVImageBufferYCbCrMatrix_ITU_R_601_4, .shouldPropagate)
        pendingVideo.append((pixel, CMTime(value: pts, timescale: 10_000_000)))
        try drain()
        videoPTS = pts
    }

    func appendAudio(_ data: UnsafeRawPointer, frames: Int, pts: Int64) throws {
        guard audioReceiver != nil, frames > 0, frames <= 48000, pts >= 0 else { throw RecordingError.invalidInput }
        let time = CMTime(value: pts, timescale: 10_000_000)
        // Mixer tick conversion can round adjacent audio boundaries by one 100 ns tick.
        guard !audioEnd.isValid || CMTimeCompare(time, CMTimeSubtract(audioEnd, CMTime(value: 1, timescale: 10_000_000))) >= 0 else { throw RecordingError.invalidInput }
        try waitForCapacity(video: false, audioFrames: frames)
        var asbd = AudioStreamBasicDescription(mSampleRate: 48000, mFormatID: kAudioFormatLinearPCM,
            mFormatFlags: kAudioFormatFlagIsSignedInteger | kAudioFormatFlagIsPacked, mBytesPerPacket: 4,
            mFramesPerPacket: 1, mBytesPerFrame: 4, mChannelsPerFrame: 2, mBitsPerChannel: 16, mReserved: 0)
        var format: CMAudioFormatDescription?
        guard CMAudioFormatDescriptionCreate(allocator: kCFAllocatorDefault, asbd: &asbd, layoutSize: 0,
            layout: nil, magicCookieSize: 0, magicCookie: nil, extensions: nil, formatDescriptionOut: &format) == noErr,
            let format else { throw RecordingError.failed }
        var block: CMBlockBuffer?
        let bytes = frames * 4
        guard CMBlockBufferCreateWithMemoryBlock(allocator: kCFAllocatorDefault, memoryBlock: nil,
            blockLength: bytes, blockAllocator: kCFAllocatorDefault, customBlockSource: nil, offsetToData: 0,
            dataLength: bytes, flags: 0, blockBufferOut: &block) == noErr, let block,
            CMBlockBufferReplaceDataBytes(with: data, blockBuffer: block, offsetIntoDestination: 0,
                dataLength: bytes) == noErr else { throw RecordingError.failed }
        var timing = CMSampleTimingInfo(duration: CMTime(value: 1, timescale: 48000),
            presentationTimeStamp: time, decodeTimeStamp: .invalid)
        var size = 4
        var sample: CMSampleBuffer?
        guard CMSampleBufferCreateReady(allocator: kCFAllocatorDefault, dataBuffer: block, formatDescription: format,
            sampleCount: frames, sampleTimingEntryCount: 1, sampleTimingArray: &timing,
            sampleSizeEntryCount: 1, sampleSizeArray: &size, sampleBufferOut: &sample) == noErr,
            let sample else { throw RecordingError.failed }
        pendingAudio.append((sample, frames)); pendingAudioFrames += frames
        try drain()
        audioEnd = CMTimeAdd(time, CMTime(value: Int64(frames), timescale: 48000))
    }

    func finish() throws {
        guard !finished, videoPTS >= 0, audio == nil || audioEnd.isValid else { throw RecordingError.noSamples }
        let deadline = DispatchTime.now() + .seconds(30)
        var videoFinished = false
        var audioFinished = audioReceiver == nil
        while !videoFinished || !audioFinished {
            try drain()
            // Mark each exhausted track immediately so it cannot block the remaining track.
            if !videoFinished && pendingVideo.isEmpty { videoReceiver.finish(); videoFinished = true }
            if !audioFinished && pendingAudio.isEmpty { audioReceiver?.finish(); audioFinished = true }
            if videoFinished && audioFinished { break }
            guard DispatchTime.now() < deadline else { throw RecordingError.timeout }
            Thread.sleep(forTimeInterval: 0.001)
        }
        let done = DispatchSemaphore(value: 0)
        writer.finishWriting { done.signal() }
        guard done.wait(timeout: deadline) == .success else { throw RecordingError.timeout }
        guard writer.status == .completed else { throw writer.error ?? RecordingError.failed }
        try FileManager.default.moveItem(at: temporary, to: destination)
        finished = true
    }

    deinit {
        if !finished { writer.cancelWriting(); try? FileManager.default.removeItem(at: temporary) }
    }
}

private func report(_ error: Error, _ buffer: UnsafeMutablePointer<CChar>?, _ capacity: Int32) {
    guard let buffer, capacity > 0 else { return }
    let message = (error as NSError).localizedDescription
    message.withCString { source in
        let count = min(strlen(source), Int(capacity) - 1)
        memcpy(buffer, source, count); buffer[count] = 0
    }
}

@_cdecl("hk_mp4_open")
public func openRecording(_ path: UnsafePointer<CChar>?, _ width: Int32, _ height: Int32, _ fps: Int32,
    _ bitrate: Int32, _ audioBitrate: Int32, _ withAudio: Int32, _ output: UnsafeMutablePointer<UnsafeMutableRawPointer?>?,
    _ error: UnsafeMutablePointer<CChar>?, _ capacity: Int32) -> Int32 {
    guard let path, let output else { return -1 }
    output.pointee = nil
    do {
        output.pointee = Unmanaged.passRetained(try Recording(path: String(cString: path), width: Int(width),
            height: Int(height), fps: Int(fps), bitrate: Int(bitrate), audioBitrate: Int(audioBitrate), withAudio: withAudio != 0)).toOpaque()
        return 0
    } catch let failure { report(failure, error, capacity); return -1 }
}
@_cdecl("hk_mp4_video")
public func appendVideo(_ handle: UnsafeMutableRawPointer?, _ data: UnsafePointer<UInt8>?, _ pts: Int64,
    _ error: UnsafeMutablePointer<CChar>?, _ capacity: Int32) -> Int32 {
    guard let handle, let data else { return -1 }
    do { try Unmanaged<Recording>.fromOpaque(handle).takeUnretainedValue().appendVideo(data, pts: pts); return 0 }
    catch let failure { report(failure, error, capacity); return -1 }
}
@_cdecl("hk_mp4_audio")
public func appendAudio(_ handle: UnsafeMutableRawPointer?, _ data: UnsafeRawPointer?, _ frames: Int32, _ pts: Int64,
    _ error: UnsafeMutablePointer<CChar>?, _ capacity: Int32) -> Int32 {
    guard let handle, let data else { return -1 }
    do { try Unmanaged<Recording>.fromOpaque(handle).takeUnretainedValue().appendAudio(data, frames: Int(frames), pts: pts); return 0 }
    catch let failure { report(failure, error, capacity); return -1 }
}
@_cdecl("hk_mp4_finish")
public func finishRecording(_ handle: UnsafeMutableRawPointer?, _ error: UnsafeMutablePointer<CChar>?, _ capacity: Int32) -> Int32 {
    guard let handle else { return -1 }
    do { try Unmanaged<Recording>.fromOpaque(handle).takeUnretainedValue().finish(); return 0 }
    catch let failure { report(failure, error, capacity); return -1 }
}
@_cdecl("hk_mp4_release")
public func releaseRecording(_ handle: UnsafeMutableRawPointer?) {
    if let handle { Unmanaged<Recording>.fromOpaque(handle).release() }
}
