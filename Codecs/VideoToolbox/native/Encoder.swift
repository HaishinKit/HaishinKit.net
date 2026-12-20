import CoreMedia
import CoreVideo
import Foundation
import VideoToolbox

enum EncoderError: Error {
    case status(OSStatus)
    case invalidAccessUnit

    var code: OSStatus {
        switch self {
        case let .status(status): status
        case .invalidAccessUnit: -1
        }
    }
}

func check(_ status: OSStatus) throws {
    if status != noErr { throw EncoderError.status(status) }
}

private struct Packet {
    let data: Data
    let keyFrame: Bool
    let pts: Int64
    let dts: Int64

    init(_ sample: CMSampleBuffer, hlg: Bool, level: Int32) throws {
        let presentation = sample.presentationTimeStamp
        let decode = sample.decodeTimeStamp
        pts = presentation.convertScale(10_000_000, method: .default).value
        dts = decode.isNumeric ? decode.convertScale(10_000_000, method: .default).value : pts
        guard let format = sample.formatDescription, let block = sample.dataBuffer else {
            throw EncoderError.invalidAccessUnit
        }
        let attachments = CMSampleBufferGetSampleAttachmentsArray(sample, createIfNecessary: false)
            as? [[CFString: Any]]
        keyFrame = attachments?.first?[kCMSampleAttachmentKey_NotSync] as? Bool != true

        if hlg && keyFrame {
            // Never publish a silent downgrade to SDR or 8-bit when Main10 HLG was requested.
            let atoms = CMFormatDescriptionGetExtension(format, extensionKey: kCMFormatDescriptionExtension_SampleDescriptionExtensionAtoms)
                as? [String: Any]
            let transfer = CMFormatDescriptionGetExtension(format, extensionKey: kCMFormatDescriptionExtension_TransferFunction) as? String
            let primaries = CMFormatDescriptionGetExtension(format, extensionKey: kCMFormatDescriptionExtension_ColorPrimaries) as? String
            let matrix = CMFormatDescriptionGetExtension(format, extensionKey: kCMFormatDescriptionExtension_YCbCrMatrix) as? String
            let fullRange = CMFormatDescriptionGetExtension(format, extensionKey: kCMFormatDescriptionExtension_FullRangeVideo) as? Bool
            guard fullRange != true, let config = atoms?["hvcC"] as? Data, config.count >= 23,
                  config[1] & 31 == 2, config[16] & 3 == 1, config[17] & 7 == 2, config[18] & 7 == 2,
                  transfer == kCMFormatDescriptionTransferFunction_ITU_R_2100_HLG as String,
                  primaries == kCMFormatDescriptionColorPrimaries_ITU_R_2020 as String,
                  matrix == kCMFormatDescriptionYCbCrMatrix_ITU_R_2020 as String
            else { throw EncoderError.invalidAccessUnit }
        }
        var lengthSize: Int32 = 0
        var count = 0
        let hevc = CMFormatDescriptionGetMediaSubType(format) == kCMVideoCodecType_HEVC
        func parameterSet(_ index: Int, _ pointer: UnsafeMutablePointer<UnsafePointer<UInt8>?>?,
                          _ size: UnsafeMutablePointer<Int>?, _ count: UnsafeMutablePointer<Int>?,
                          _ length: UnsafeMutablePointer<Int32>?) throws {
            if hevc {
                try check(CMVideoFormatDescriptionGetHEVCParameterSetAtIndex(format, parameterSetIndex: index,
                    parameterSetPointerOut: pointer, parameterSetSizeOut: size,
                    parameterSetCountOut: count, nalUnitHeaderLengthOut: length))
            } else {
                try check(CMVideoFormatDescriptionGetH264ParameterSetAtIndex(format, parameterSetIndex: index,
                    parameterSetPointerOut: pointer, parameterSetSizeOut: size,
                    parameterSetCountOut: count, nalUnitHeaderLengthOut: length))
            }
        }
        try parameterSet(0, nil, nil, &count, &lengthSize)
        var parameterSets: [Data] = []
        if keyFrame {
            for index in 0..<count {
                var pointer: UnsafePointer<UInt8>?
                var size = 0
                try parameterSet(index, &pointer, &size, nil, nil)
                guard let pointer, size > 0 else { throw EncoderError.invalidAccessUnit }
                if level != 0 && pointer[0] & 31 == 7 && (size < 4 || pointer[3] != level) {
                    throw EncoderError.status(kVTParameterErr)
                }
                parameterSets.append(Data(bytes: pointer, count: size))
            }
        }
        let size = CMBlockBufferGetDataLength(block)
        guard size > 0 else { throw EncoderError.invalidAccessUnit }
        var bytes = Data(count: size)
        try bytes.withUnsafeMutableBytes { buffer in
            try check(CMBlockBufferCopyDataBytes(block, atOffset: 0, dataLength: size, destination: buffer.baseAddress!))
        }
        data = try AnnexB.convert(bytes, lengthSize: Int(lengthSize), parameterSets: parameterSets)
    }
}

// The callback may execute on a VideoToolbox thread.
private final class FrameResults: @unchecked Sendable {
    private let lock = NSLock()
    private var packets: [Result<Packet, Error>] = []

    func store(_ status: OSStatus, _ flags: VTEncodeInfoFlags, _ sample: CMSampleBuffer?, hlg: Bool, level: Int32) {
        if status == noErr && flags.contains(.frameDropped) { return }
        let value = Result {
            try check(status)
            guard let sample else { throw EncoderError.invalidAccessUnit }
            return try Packet(sample, hlg: hlg, level: level)
        }
        lock.withLock { packets.append(value) }
    }

    func read() throws -> Packet? {
        try lock.withLock { packets.isEmpty ? nil : try packets.removeFirst().get() }
    }
}

private final class Encoder {
    let session: VTCompressionSession
    let width: Int
    let height: Int
    let hlg: Bool
    let level: Int32
    let maxBFrames: Int32
    let results = FrameResults()
    private var pending = 0

    init(width: Int32, height: Int32, fps: Int32, bitrate: Int32, gop: Int32, profile: Int32, hevc: Bool = false, hlg: Bool = false, requireHardware: Bool = false, level: Int32 = 0, maxBFrames: Int32 = 0) throws {
        self.level = level
        self.maxBFrames = maxBFrames
        self.hlg = hlg
        self.width = Int(width)
        self.height = Int(height)
        let key = requireHardware ? kVTVideoEncoderSpecification_RequireHardwareAcceleratedVideoEncoder
                                  : kVTVideoEncoderSpecification_EnableHardwareAcceleratedVideoEncoder
        var specification: [CFString: Any] = [key: true]
        if let id = MetalPreference.shared.bindCodecRegistryID() {
            specification[kVTVideoEncoderSpecification_PreferredEncoderGPURegistryID] = id
        }
        let attributes: [CFString: Any] = [
            kCVPixelBufferPixelFormatTypeKey: hlg ? kCVPixelFormatType_420YpCbCr10BiPlanarVideoRange : kCVPixelFormatType_420YpCbCr8BiPlanarVideoRange
        ]
        var session: VTCompressionSession?
        try check(VTCompressionSessionCreate(
            allocator: nil, width: width, height: height, codecType: hevc ? kCMVideoCodecType_HEVC : kCMVideoCodecType_H264,
            encoderSpecification: specification as CFDictionary, imageBufferAttributes: attributes as CFDictionary,
            compressedDataAllocator: nil, outputCallback: nil, refcon: nil, compressionSessionOut: &session
        ))
        guard let session else { throw EncoderError.invalidAccessUnit }
        self.session = session
        do {
            let profiles = [
                66: kVTProfileLevel_H264_Baseline_AutoLevel, 77: kVTProfileLevel_H264_Main_AutoLevel,
                100: kVTProfileLevel_H264_High_AutoLevel
            ]
            let hevcProfile = hlg ? kVTProfileLevel_HEVC_Main10_AutoLevel : kVTProfileLevel_HEVC_Main_AutoLevel
            guard var profileLevel = hevc ? hevcProfile : profiles[Int(profile)] else { throw EncoderError.invalidAccessUnit }
            if level != 0 {
                guard !hevc, [30, 31, 32, 40, 41, 42, 50, 51, 52].contains(level) else { throw EncoderError.status(kVTParameterErr) }
                let name = (profileLevel as String).replacingOccurrences(of: "AutoLevel", with: "\(level / 10)_\(level % 10)")
                profileLevel = name as CFString
            }
            try check(VTSessionSetProperty(session, key: kVTCompressionPropertyKey_RealTime, value: kCFBooleanTrue))
            try check(VTSessionSetProperty(session, key: kVTCompressionPropertyKey_AllowFrameReordering, value: maxBFrames > 0 ? kCFBooleanTrue : kCFBooleanFalse))
            try check(VTSessionSetProperty(session, key: kVTCompressionPropertyKey_ProfileLevel, value: profileLevel))
            try check(VTSessionSetProperty(session, key: kVTCompressionPropertyKey_ExpectedFrameRate, value: NSNumber(value: fps)))
            try check(VTSessionSetProperty(session, key: kVTCompressionPropertyKey_MaxKeyFrameInterval, value: NSNumber(value: gop)))
            // The mixer supplies either limited-range BT.601 NV12 or BT.2020 HLG P010.
            try check(VTSessionSetProperty(session, key: kVTCompressionPropertyKey_YCbCrMatrix, value: hlg ? kCVImageBufferYCbCrMatrix_ITU_R_2020 : kCVImageBufferYCbCrMatrix_ITU_R_601_4))
            try check(VTSessionSetProperty(session, key: kVTCompressionPropertyKey_ColorPrimaries, value: hlg ? kCVImageBufferColorPrimaries_ITU_R_2020 : kCVImageBufferColorPrimaries_SMPTE_C))
            try check(VTSessionSetProperty(session, key: kVTCompressionPropertyKey_TransferFunction, value: hlg ? kCVImageBufferTransferFunction_ITU_R_2100_HLG : kCVImageBufferTransferFunction_ITU_R_709_2))
            try setBitrate(bitrate)
            try check(VTCompressionSessionPrepareToEncodeFrames(session))
        } catch {
            VTCompressionSessionInvalidate(session)
            throw error
        }
    }

    deinit { VTCompressionSessionInvalidate(session) }

    func setBitrate(_ bitrate: Int32) throws {
        try check(VTSessionSetProperty(session, key: kVTCompressionPropertyKey_AverageBitRate, value: NSNumber(value: bitrate)))
    }

    func encode(_ input: UnsafePointer<UInt8>, time: Int64, duration: Int64, forceKey: Bool) throws -> Packet? {
        guard let pool = VTCompressionSessionGetPixelBufferPool(session) else { throw EncoderError.invalidAccessUnit }
        var pixelBuffer: CVPixelBuffer?
        try check(CVPixelBufferPoolCreatePixelBuffer(nil, pool, &pixelBuffer))
        guard let pixelBuffer else { throw EncoderError.invalidAccessUnit }
        try copy(input, to: pixelBuffer)
        if hlg {
            CVBufferSetAttachment(pixelBuffer, kCVImageBufferColorPrimariesKey, kCVImageBufferColorPrimaries_ITU_R_2020, .shouldPropagate)
            CVBufferSetAttachment(pixelBuffer, kCVImageBufferTransferFunctionKey, kCVImageBufferTransferFunction_ITU_R_2100_HLG, .shouldPropagate)
            CVBufferSetAttachment(pixelBuffer, kCVImageBufferYCbCrMatrixKey, kCVImageBufferYCbCrMatrix_ITU_R_2020, .shouldPropagate)
        }
        return try submit(pixelBuffer, time: time, duration: duration, forceKey: forceKey)
    }

    func submit(_ pixelBuffer: CVPixelBuffer, time: Int64, duration: Int64, forceKey: Bool) throws -> Packet? {
        guard matchesSurface(pixelBuffer, width: width, height: height, hlg: hlg) else {
            throw EncoderError.invalidAccessUnit
        }
        let pts = CMTime(value: time, timescale: 10_000_000)
        var flags: VTEncodeInfoFlags = []
        let properties = forceKey ? [kVTEncodeFrameOptionKey_ForceKeyFrame: true] as CFDictionary : nil
        try check(VTCompressionSessionEncodeFrame(
            session, imageBuffer: pixelBuffer, presentationTimeStamp: pts,
            duration: CMTime(value: duration, timescale: 10_000_000),
            frameProperties: properties, infoFlagsOut: &flags
        ) { [hlg, level, results] status, flags, sample in
            results.store(status, flags, sample, hlg: hlg, level: level)
        })
        // VideoToolbox chooses B-pictures automatically. Force a boundary after
        // at most N+1 submissions so the encoder cannot reference a later anchor.
        pending += 1
        if pending > maxBFrames { try flush() }
        return maxBFrames > 0 ? nil : try results.read()
    }

    func flush() throws {
        try check(VTCompressionSessionCompleteFrames(session, untilPresentationTimeStamp: .invalid))
        pending = 0
    }

    private func copy(_ input: UnsafePointer<UInt8>, to buffer: CVPixelBuffer) throws {
        let expected = hlg ? kCVPixelFormatType_420YpCbCr10BiPlanarVideoRange : kCVPixelFormatType_420YpCbCr8BiPlanarVideoRange
        guard CVPixelBufferGetPixelFormatType(buffer) == expected, CVPixelBufferGetPlaneCount(buffer) == 2,
              CVPixelBufferGetWidth(buffer) == width, CVPixelBufferGetHeight(buffer) == height else {
            throw EncoderError.invalidAccessUnit
        }
        let rowBytes = hlg ? width * 2 : width
        try check(CVPixelBufferLockBaseAddress(buffer, []))
        defer { CVPixelBufferUnlockBaseAddress(buffer, []) }
        for plane in 0..<2 {
            guard let base = CVPixelBufferGetBaseAddressOfPlane(buffer, plane) else { throw EncoderError.invalidAccessUnit }
            let stride = CVPixelBufferGetBytesPerRowOfPlane(buffer, plane)
            guard stride >= rowBytes else { throw EncoderError.invalidAccessUnit }
            let source = input.advanced(by: plane * rowBytes * height)
            for row in 0..<(height >> plane) {
                base.advanced(by: row * stride).copyMemory(from: source.advanced(by: row * rowBytes), byteCount: rowBytes)
            }
        }
    }
}

@_cdecl("hk_vt_create")
public func create(_ width: Int32, _ height: Int32, _ fps: Int32, _ bitrate: Int32, _ gop: Int32,
            _ profile: Int32, _ output: UnsafeMutablePointer<UnsafeMutableRawPointer?>) -> Int32 {
    do {
        output.pointee = try Unmanaged.passRetained(
            Encoder(width: width, height: height, fps: fps, bitrate: bitrate, gop: gop, profile: profile)
        ).toOpaque()
        return noErr
    } catch {
        return (error as? EncoderError)?.code ?? -1
    }
}

@_cdecl("hk_vt_destroy")
public func destroy(_ handle: UnsafeMutableRawPointer) {
    Unmanaged<Encoder>.fromOpaque(handle).release()
}

@_cdecl("hk_vt_bitrate")
public func bitrate(_ handle: UnsafeMutableRawPointer, _ value: Int32) -> Int32 {
    do {
        try Unmanaged<Encoder>.fromOpaque(handle).takeUnretainedValue().setBitrate(value)
        return noErr
    } catch {
        return (error as? EncoderError)?.code ?? -1
    }
}

@_cdecl("hk_vt_encode")
public func encode(_ handle: UnsafeMutableRawPointer, _ input: UnsafePointer<UInt8>, _ pts: Int64,
            _ duration: Int64, _ forceKey: Int32, _ output: UnsafeMutablePointer<UnsafeMutablePointer<UInt8>?>,
            _ length: UnsafeMutablePointer<Int32>, _ key: UnsafeMutablePointer<Int32>) -> Int32 {
    // A real-time session can drop a frame and still return noErr.
    output.pointee = nil
    length.pointee = 0
    key.pointee = 0
    do {
        guard let packet = try Unmanaged<Encoder>.fromOpaque(handle).takeUnretainedValue()
            .encode(input, time: pts, duration: duration, forceKey: forceKey != 0) else {
            return noErr
        }
        try copyPacket(packet, output, length, key)
        return noErr
    } catch {
        return (error as? EncoderError)?.code ?? -1
    }
}

private func copyPacket(_ packet: Packet, _ output: UnsafeMutablePointer<UnsafeMutablePointer<UInt8>?>,
                        _ length: UnsafeMutablePointer<Int32>, _ key: UnsafeMutablePointer<Int32>) throws {
    guard let size = Int32(exactly: packet.data.count) else { throw EncoderError.invalidAccessUnit }
    let bytes = UnsafeMutablePointer<UInt8>.allocate(capacity: Int(size))
    packet.data.copyBytes(to: bytes, count: Int(size))
    output.pointee = bytes
    length.pointee = size
    key.pointee = packet.keyFrame ? 1 : 0
}

@_cdecl("hk_vt_take")
public func takePacket(_ handle: UnsafeMutableRawPointer, _ flush: Int32,
                       _ output: UnsafeMutablePointer<UnsafeMutablePointer<UInt8>?>,
                       _ length: UnsafeMutablePointer<Int32>, _ key: UnsafeMutablePointer<Int32>,
                       _ pts: UnsafeMutablePointer<Int64>, _ dts: UnsafeMutablePointer<Int64>) -> Int32 {
    output.pointee = nil
    do {
        let encoder = Unmanaged<Encoder>.fromOpaque(handle).takeUnretainedValue()
        if flush != 0 { try encoder.flush() }
        guard let packet = try encoder.results.read() else { return noErr }
        try copyPacket(packet, output, length, key)
        pts.pointee = packet.pts
        dts.pointee = packet.dts
        return noErr
    } catch { return (error as? EncoderError)?.code ?? -1 }
}

@_cdecl("hk_vt_free")
public func freePacket(_ bytes: UnsafeMutablePointer<UInt8>) {
    bytes.deallocate()
}

@_cdecl("hk_vt_create_v2")
public func createV2(_ hevc: Int32, _ width: Int32, _ height: Int32, _ fps: Int32, _ bitrate: Int32,
                     _ gop: Int32, _ profile: Int32, _ output: UnsafeMutablePointer<UnsafeMutableRawPointer?>) -> Int32 {
    guard hevc == 0 || hevc == 1 else { output.pointee = nil; return -1 }
    return makeEncoder(hevc != 0, false, width, height, fps, bitrate, gop, profile, output)
}

@_cdecl("hk_vt_create_v3")
public func createV3(_ hevc: Int32, _ width: Int32, _ height: Int32, _ fps: Int32, _ bitrate: Int32,
                     _ gop: Int32, _ profile: Int32, _ level: Int32, _ maxBFrames: Int32, _ hardware: Int32,
                     _ output: UnsafeMutablePointer<UnsafeMutableRawPointer?>) -> Int32 {
    guard hevc == 0 || hevc == 1, (0...16).contains(maxBFrames) else { output.pointee = nil; return -1 }
    return makeEncoder(hevc != 0, false, width, height, fps, bitrate, gop, profile, output,
                       requireHardware: hardware != 0, level: level, maxBFrames: maxBFrames)
}

@_cdecl("hk_vt_create_hardware")
public func createHardware(_ hevc: Int32, _ width: Int32, _ height: Int32, _ fps: Int32, _ bitrate: Int32,
                           _ gop: Int32, _ profile: Int32, _ output: UnsafeMutablePointer<UnsafeMutableRawPointer?>) -> Int32 {
    guard hevc == 0 || hevc == 1 else { output.pointee = nil; return -1 }
    return makeEncoder(hevc != 0, false, width, height, fps, bitrate, gop, profile, output, requireHardware: true)
}

@_cdecl("hk_vt_create_hevc_hlg")
public func createHevcHlg(_ width: Int32, _ height: Int32, _ fps: Int32, _ bitrate: Int32,
                          _ gop: Int32, _ output: UnsafeMutablePointer<UnsafeMutableRawPointer?>) -> Int32 {
    makeEncoder(true, true, width, height, fps, bitrate, gop, 0, output)
}

@_cdecl("hk_vt_create_hevc_hlg_hardware")
public func createHevcHlgHardware(_ width: Int32, _ height: Int32, _ fps: Int32, _ bitrate: Int32,
                                  _ gop: Int32, _ output: UnsafeMutablePointer<UnsafeMutableRawPointer?>) -> Int32 {
    makeEncoder(true, true, width, height, fps, bitrate, gop, 0, output, requireHardware: true)
}

private func makeEncoder(_ hevc: Bool, _ hlg: Bool, _ width: Int32, _ height: Int32, _ fps: Int32,
                         _ bitrate: Int32, _ gop: Int32, _ profile: Int32,
                         _ output: UnsafeMutablePointer<UnsafeMutableRawPointer?>, requireHardware: Bool = false,
                         level: Int32 = 0, maxBFrames: Int32 = 0) -> Int32 {
    output.pointee = nil
    guard width >= 2, height >= 2, width <= 8192, height <= 8192,
          width % 2 == 0, height % 2 == 0, fps > 0, bitrate > 0, gop > 0 else { return -1 }
    do {
        output.pointee = try Unmanaged.passRetained(Encoder(width: width, height: height, fps: fps,
            bitrate: bitrate, gop: gop, profile: profile, hevc: hevc, hlg: hlg, requireHardware: requireHardware,
            level: level, maxBFrames: maxBFrames)).toOpaque()
        return noErr
    } catch { return (error as? EncoderError)?.code ?? -1 }
}

@_cdecl("hk_vt_encode_surface")
public func encodeSurface(_ handle: UnsafeMutableRawPointer, _ image: UnsafeMutableRawPointer, _ pts: Int64,
            _ duration: Int64, _ forceKey: Int32, _ output: UnsafeMutablePointer<UnsafeMutablePointer<UInt8>?>,
            _ length: UnsafeMutablePointer<Int32>, _ key: UnsafeMutablePointer<Int32>) -> Int32 {
    output.pointee = nil
    length.pointee = 0
    key.pointee = 0
    do {
        let buffer = Unmanaged<CVPixelBuffer>.fromOpaque(image).takeUnretainedValue()
        guard let packet = try Unmanaged<Encoder>.fromOpaque(handle).takeUnretainedValue()
            .submit(buffer, time: pts, duration: duration, forceKey: forceKey != 0) else { return noErr }
        try copyPacket(packet, output, length, key)
        return noErr
    } catch { return (error as? EncoderError)?.code ?? -1 }
}
