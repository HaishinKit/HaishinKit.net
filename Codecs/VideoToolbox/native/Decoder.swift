import CoreMedia
import CoreVideo
import Foundation
import VideoToolbox

private struct DecodedFrame {
    let image: CVPixelBuffer
    let width: Int32
    let height: Int32
    let pts: Int64
    let duration: Int64
    let fullRange: Int32
    let bt709: Int32

    init(_ buffer: CVPixelBuffer, pts: CMTime, duration: CMTime, hlg: Bool) throws {
        let width = CVPixelBufferGetWidth(buffer), height = CVPixelBufferGetHeight(buffer)
        let pixelFormat = CVPixelBufferGetPixelFormatType(buffer)
        guard width >= 2, height >= 2, width <= 8192, height <= 8192,
              width % 2 == 0, height % 2 == 0, CVPixelBufferGetPlaneCount(buffer) == 2,
              pts.isNumeric else {
            throw EncoderError.status(-2)
        }
        func attachment(_ key: CFString) -> String? {
            CVBufferCopyAttachment(buffer, key, nil) as? String
        }
        let matrix = attachment(kCVImageBufferYCbCrMatrixKey)
        let transfer = attachment(kCVImageBufferTransferFunctionKey)
        if hlg {
            guard pixelFormat == kCVPixelFormatType_420YpCbCr10BiPlanarVideoRange,
                  matrix == kCVImageBufferYCbCrMatrix_ITU_R_2020 as String,
                  transfer == kCVImageBufferTransferFunction_ITU_R_2100_HLG as String,
                  attachment(kCVImageBufferColorPrimariesKey) == kCVImageBufferColorPrimaries_ITU_R_2020 as String
            else { throw EncoderError.status(-2) }
        } else {
            guard [kCVPixelFormatType_420YpCbCr8BiPlanarVideoRange,
                   kCVPixelFormatType_420YpCbCr8BiPlanarFullRange].contains(pixelFormat),
                  matrix == nil || matrix == kCVImageBufferYCbCrMatrix_ITU_R_601_4 as String ||
                    matrix == kCVImageBufferYCbCrMatrix_ITU_R_709_2 as String,
                  transfer != kCVImageBufferTransferFunction_ITU_R_2100_HLG as String,
                  transfer != kCVImageBufferTransferFunction_SMPTE_ST_2084_PQ as String
            else { throw EncoderError.status(-2) }
        }
        self.width = Int32(width); self.height = Int32(height)
        self.pts = CMTimeConvertScale(pts, timescale: 10_000_000, method: .default).value
        self.duration = duration.isNumeric && duration > .zero
            ? CMTimeConvertScale(duration, timescale: 10_000_000, method: .default).value : 333333
        fullRange = pixelFormat == kCVPixelFormatType_420YpCbCr8BiPlanarFullRange ? 1 : 0
        bt709 = matrix == kCVImageBufferYCbCrMatrix_ITU_R_709_2 as String ? 1 : 0
        image = buffer
    }
}

// VideoToolbox callbacks never enter managed code. The owning C# thread drains retained images.
private final class DecoderOutput: @unchecked Sendable {
    let lock = NSLock()
    let hlg: Bool
    init(hlg: Bool) { self.hlg = hlg }
    var frames: [DecodedFrame] = []
    var pending: [DecodedFrame] = []
    var reorderDepth = 0
    var error: OSStatus = noErr

    func receive(_ status: OSStatus, _ flags: VTDecodeInfoFlags, _ image: CVPixelBuffer?, _ pts: CMTime, _ duration: CMTime) {
        do {
            try check(status)
            if flags.contains(.frameDropped) { return }
            guard let image else { throw EncoderError.invalidAccessUnit }
            let frame = try DecodedFrame(image, pts: pts, duration: duration, hlg: hlg)
            lock.withLock {
                if frames.count >= 128 { error = -1; return }
                pending.append(frame)
                pending.sort { $0.pts < $1.pts }
                while pending.count > reorderDepth { frames.append(pending.removeFirst()) }
            }
        } catch {
            lock.withLock { self.error = (error as? EncoderError)?.code ?? -1 }
        }
    }

    func finish() {
        lock.withLock { frames.append(contentsOf: pending); pending.removeAll() }
    }

    func setReorderDepth(_ depth: Int) { lock.withLock { reorderDepth = depth } }

    // Only the synchronous decoder owner consumes frames. On export failure,
    // the next host read must return this same picture before any later one.
    func restore(_ frame: DecodedFrame) {
        lock.withLock { frames.insert(frame, at: 0) }
    }

    func next() throws -> DecodedFrame? {
        try lock.withLock {
            try check(error)
            return frames.isEmpty ? nil : frames.removeFirst()
        }
    }
}

private final class Decoder {
    let hevc: Bool
    let output: DecoderOutput
    var session: VTDecompressionSession?
    var format: CMVideoFormatDescription?
    var parameterSets: [Int: Data] = [:]
    var configuredSets: [Int: Data] = [:]

    let requireHardware: Bool
    init(hevc: Bool, hlg: Bool = false, requireHardware: Bool = false) {
        self.requireHardware = requireHardware
        self.hevc = hevc
        self.output = DecoderOutput(hlg: hlg)
    }
    deinit {
        if let session { VTDecompressionSessionInvalidate(session) }
    }

    func drain() throws {
        if let session {
            try check(VTDecompressionSessionFinishDelayedFrames(session))
            try check(VTDecompressionSessionWaitForAsynchronousFrames(session))
        }
        output.finish()
    }

    // av1C and the color fields come from the in-band sequence header. Do not
    // request hardware "if available": the caller owns the libaom fallback.
    func configureAV1(_ config: Data, width: Int32, height: Int32, matrix: Int32) throws {
        var extensions: [CFString: Any] = [
            kCMFormatDescriptionExtension_SampleDescriptionExtensionAtoms: ["av1C": config],
            kCMFormatDescriptionExtension_FullRangeVideo: false
        ]
        if output.hlg {
            extensions[kCMFormatDescriptionExtension_ColorPrimaries] = kCMFormatDescriptionColorPrimaries_ITU_R_2020
            extensions[kCMFormatDescriptionExtension_TransferFunction] = kCMFormatDescriptionTransferFunction_ITU_R_2100_HLG
            extensions[kCMFormatDescriptionExtension_YCbCrMatrix] = kCMFormatDescriptionYCbCrMatrix_ITU_R_2020
        } else {
            extensions[kCMFormatDescriptionExtension_YCbCrMatrix] = matrix == 1
                ? kCMFormatDescriptionYCbCrMatrix_ITU_R_709_2 : kCMFormatDescriptionYCbCrMatrix_ITU_R_601_4
        }
        var description: CMVideoFormatDescription?
        try check(CMVideoFormatDescriptionCreate(allocator: nil, codecType: kCMVideoCodecType_AV1,
            width: width, height: height, extensions: extensions as CFDictionary, formatDescriptionOut: &description))
        guard let description else { throw EncoderError.invalidAccessUnit }
        try open(description, requireHardware: true)
    }

    func configure() throws {
        let types = hevc ? [32, 33, 34] : [7, 8]
        guard types.allSatisfy({ parameterSets[$0] != nil }) else { throw EncoderError.invalidAccessUnit }
        if session != nil && parameterSets == configuredSets { return }
        let sets = types.map { parameterSets[$0]! }
        let pointers = sets.map { data -> UnsafeMutablePointer<UInt8> in
            let p = UnsafeMutablePointer<UInt8>.allocate(capacity: data.count)
            data.copyBytes(to: p, count: data.count)
            return p
        }
        defer { pointers.forEach { $0.deallocate() } }
        var description: CMFormatDescription?
        let sizes = sets.map(\.count)
        let immutable = pointers.map { UnsafePointer($0) }
        let status = immutable.withUnsafeBufferPointer { p in
            sizes.withUnsafeBufferPointer { sizes in
                hevc ? CMVideoFormatDescriptionCreateFromHEVCParameterSets(allocator: nil,
                    parameterSetCount: p.count, parameterSetPointers: p.baseAddress!, parameterSetSizes: sizes.baseAddress!,
                    nalUnitHeaderLength: 4, extensions: nil, formatDescriptionOut: &description)
                : CMVideoFormatDescriptionCreateFromH264ParameterSets(allocator: nil,
                    parameterSetCount: p.count, parameterSetPointers: p.baseAddress!, parameterSetSizes: sizes.baseAddress!,
                    nalUnitHeaderLength: 4, formatDescriptionOut: &description)
            }
        }
        try check(status)
        guard let description else { throw EncoderError.invalidAccessUnit }
        let dimensions = CMVideoFormatDescriptionGetDimensions(description)
        guard dimensions.width >= 2, dimensions.height >= 2, dimensions.width <= 8192, dimensions.height <= 8192,
              dimensions.width % 2 == 0, dimensions.height % 2 == 0 else { throw EncoderError.status(-2) }
        let transfer = CMFormatDescriptionGetExtension(description, extensionKey: kCMFormatDescriptionExtension_TransferFunction) as? String
        // Validate the actual SPS before requesting x420. VideoToolbox can also
        // convert an SDR, full-range or 8-bit input to that pixel format.
        let depth = try ReorderDepth.read(parameterSets[hevc ? 33 : 7]!, hevc: hevc, hlg: output.hlg)
        if output.hlg {
            let matrix = CMFormatDescriptionGetExtension(description, extensionKey: kCMFormatDescriptionExtension_YCbCrMatrix) as? String
            let primaries = CMFormatDescriptionGetExtension(description, extensionKey: kCMFormatDescriptionExtension_ColorPrimaries) as? String
            let fullRange = CMFormatDescriptionGetExtension(description, extensionKey: kCMFormatDescriptionExtension_FullRangeVideo) as? Bool
            guard fullRange == false, matrix == kCMFormatDescriptionYCbCrMatrix_ITU_R_2020 as String,
                  primaries == kCMFormatDescriptionColorPrimaries_ITU_R_2020 as String,
                  transfer == kCMFormatDescriptionTransferFunction_ITU_R_2100_HLG as String
            else { throw EncoderError.status(-2) }
        } else if transfer == kCMFormatDescriptionTransferFunction_ITU_R_2100_HLG as String ||
                    transfer == kCMFormatDescriptionTransferFunction_SMPTE_ST_2084_PQ as String {
            throw EncoderError.status(-2)
        }
        // Match Swift's format-change lifecycle; drain the previous session before replacement.
        try drain()
        if let session { VTDecompressionSessionInvalidate(session) }
        session = nil
        try open(description, requireHardware: requireHardware)
        output.setReorderDepth(depth)
        configuredSets = parameterSets
    }

    func open(_ description: CMVideoFormatDescription, requireHardware: Bool) throws {
        var specification: [CFString: Any] = [:]
        if requireHardware {
            specification[kVTVideoDecoderSpecification_RequireHardwareAcceleratedVideoDecoder] = true
        }
        if let id = MetalPreference.shared.bindCodecRegistryID() {
            specification[kVTVideoDecoderSpecification_PreferredDecoderGPURegistryID] = id
        }
        let attributes: [CFString: Any] = [
            kCVPixelBufferPixelFormatTypeKey: output.hlg
                ? kCVPixelFormatType_420YpCbCr10BiPlanarVideoRange : kCVPixelFormatType_420YpCbCr8BiPlanarVideoRange,
            kCVPixelBufferIOSurfacePropertiesKey: [:] as [String: Any],
            kCVPixelBufferMetalCompatibilityKey: true
        ]
        try check(VTDecompressionSessionCreate(allocator: nil, formatDescription: description,
            decoderSpecification: specification.isEmpty ? nil : specification as CFDictionary, imageBufferAttributes: attributes as CFDictionary,
            outputCallback: nil, decompressionSessionOut: &session))
        guard session != nil else { throw EncoderError.invalidAccessUnit }
        format = description
    }

    func push(_ bytes: Data, pts: Int64, dts: Int64) throws {
        if let format, CMFormatDescriptionGetMediaSubType(format) == kCMVideoCodecType_AV1 {
            try decode(bytes, pts: pts, dts: dts, temporal: false)
            return
        }
        let nals = try AnnexB.split(bytes)
        var sample = Data()
        var hasPicture = false
        for nal in nals {
            guard let first = nal.first, !hevc || nal.count >= 2 else { throw EncoderError.invalidAccessUnit }
            let type = hevc ? Int((first >> 1) & 63) : Int(first & 31)
            if (hevc ? [32, 33, 34] : [7, 8]).contains(type) {
                parameterSets[type] = nal
            } else {
                hasPicture = hasPicture || (hevc ? type <= 31 : [1, 2, 3, 4, 5].contains(type))
                var length = UInt32(nal.count).bigEndian
                withUnsafeBytes(of: &length) { sample.append(contentsOf: $0) }
                sample.append(nal)
            }
        }
        if !hasPicture { return }
        try configure()
        try decode(sample, pts: pts, dts: dts, temporal: true)
    }

    func decode(_ sample: Data, pts: Int64, dts: Int64, temporal: Bool) throws {
        guard let session, let format else { throw EncoderError.invalidAccessUnit }
        var block: CMBlockBuffer?
        try check(CMBlockBufferCreateWithMemoryBlock(allocator: nil, memoryBlock: nil, blockLength: sample.count,
            blockAllocator: nil, customBlockSource: nil, offsetToData: 0, dataLength: sample.count,
            flags: 0, blockBufferOut: &block))
        guard let block else { throw EncoderError.invalidAccessUnit }
        try sample.withUnsafeBytes { raw in
            try check(CMBlockBufferReplaceDataBytes(with: raw.baseAddress!, blockBuffer: block,
                offsetIntoDestination: 0, dataLength: sample.count))
        }
        var timing = CMSampleTimingInfo(duration: .invalid, presentationTimeStamp: CMTime(value: pts, timescale: 10_000_000),
            decodeTimeStamp: CMTime(value: dts, timescale: 10_000_000))
        var size = sample.count
        var buffer: CMSampleBuffer?
        try check(CMSampleBufferCreateReady(allocator: nil, dataBuffer: block, formatDescription: format,
            sampleCount: 1, sampleTimingEntryCount: 1, sampleTimingArray: &timing,
            sampleSizeEntryCount: 1, sampleSizeArray: &size, sampleBufferOut: &buffer))
        guard let buffer else { throw EncoderError.invalidAccessUnit }
        let output = self.output
        // Swift uses asynchronous/temporal processing. Wait before returning to satisfy C#'s synchronous callback contract.
        try check(VTDecompressionSessionDecodeFrame(session, sampleBuffer: buffer,
            flags: temporal ? [._EnableAsynchronousDecompression, ._EnableTemporalProcessing] : [], infoFlagsOut: nil) { status, flags, image, pts, duration in
                output.receive(status, flags, image, pts, duration)
            })
        try check(VTDecompressionSessionWaitForAsynchronousFrames(session))
    }
}

@_cdecl("hk_vt_decoder_create")
public func decoderCreate(_ hevc: Int32) -> UnsafeMutableRawPointer? {
    guard hevc == 0 || hevc == 1 else { return nil }
    return Unmanaged.passRetained(Decoder(hevc: hevc != 0)).toOpaque()
}

@_cdecl("hk_vt_decoder_create_hardware")
public func decoderCreateHardware(_ hevc: Int32) -> UnsafeMutableRawPointer? {
    guard hevc == 0 || hevc == 1,
          VTIsHardwareDecodeSupported(hevc == 1 ? kCMVideoCodecType_HEVC : kCMVideoCodecType_H264) else { return nil }
    return Unmanaged.passRetained(Decoder(hevc: hevc != 0, requireHardware: true)).toOpaque()
}

@_cdecl("hk_vt_decoder_create_hlg")
public func decoderCreateHlg() -> UnsafeMutableRawPointer {
    Unmanaged.passRetained(Decoder(hevc: true, hlg: true)).toOpaque()
}

@_cdecl("hk_vt_decoder_create_hlg_hardware")
public func decoderCreateHlgHardware() -> UnsafeMutableRawPointer? {
    guard VTIsHardwareDecodeSupported(kCMVideoCodecType_HEVC) else { return nil }
    return Unmanaged.passRetained(Decoder(hevc: true, hlg: true, requireHardware: true)).toOpaque()
}

@_cdecl("hk_vt_decoder_av1_supported")
public func decoderAV1Supported() -> Int32 {
    VTIsHardwareDecodeSupported(kCMVideoCodecType_AV1) ? 1 : 0
}

@_cdecl("hk_vt_decoder_create_av1")
public func decoderCreateAV1(_ config: UnsafePointer<UInt8>, _ length: Int32, _ width: Int32, _ height: Int32,
                             _ matrix: Int32, _ hlg: Int32) -> UnsafeMutableRawPointer? {
    guard (5...65536).contains(length), (2...8192).contains(width), (2...8192).contains(height),
          width % 2 == 0, height % 2 == 0 else { return nil }
    let decoder = Decoder(hevc: false, hlg: hlg != 0)
    do {
        try decoder.configureAV1(Data(bytes: config, count: Int(length)), width: width, height: height, matrix: matrix)
        return Unmanaged.passRetained(decoder).toOpaque()
    } catch { return nil }
}

@_cdecl("hk_vt_decoder_destroy")
public func decoderDestroy(_ handle: UnsafeMutableRawPointer) {
    Unmanaged<Decoder>.fromOpaque(handle).release()
}

@_cdecl("hk_vt_decoder_push")
public func decoderPush(_ handle: UnsafeMutableRawPointer, _ input: UnsafePointer<UInt8>, _ length: Int32,
                        _ pts: Int64, _ dts: Int64) -> Int32 {
    guard length > 0, length <= 64 * 1024 * 1024 else { return -1 }
    do {
        try Unmanaged<Decoder>.fromOpaque(handle).takeUnretainedValue()
            .push(Data(bytes: input, count: Int(length)), pts: pts, dts: dts)
        return noErr
    } catch { return (error as? EncoderError)?.code ?? -1 }
}

@_cdecl("hk_vt_decoder_drain")
public func decoderDrain(_ handle: UnsafeMutableRawPointer) -> Int32 {
    do {
        try Unmanaged<Decoder>.fromOpaque(handle).takeUnretainedValue().drain()
        return noErr
    } catch { return (error as? EncoderError)?.code ?? -1 }
}

@_cdecl("hk_vt_decoder_next")
public func decoderNext(_ handle: UnsafeMutableRawPointer, _ pixels: UnsafeMutablePointer<UnsafeMutablePointer<UInt8>?>,
    _ length: UnsafeMutablePointer<Int32>, _ width: UnsafeMutablePointer<Int32>, _ height: UnsafeMutablePointer<Int32>,
    _ pts: UnsafeMutablePointer<Int64>, _ duration: UnsafeMutablePointer<Int64>,
    _ fullRange: UnsafeMutablePointer<Int32>, _ bt709: UnsafeMutablePointer<Int32>) -> Int32 {
    pixels.pointee = nil; length.pointee = 0
    do {
        guard let frame = try Unmanaged<Decoder>.fromOpaque(handle).takeUnretainedValue().output.next() else { return 0 }
        let count = packedSize(frame.image)
        let data = UnsafeMutablePointer<UInt8>.allocate(capacity: count)
        guard transferPixels(frame.image, data, count, read: true) else {
            data.deallocate()
            return -1
        }
        pixels.pointee = data; length.pointee = Int32(count)
        width.pointee = frame.width; height.pointee = frame.height
        pts.pointee = frame.pts; duration.pointee = frame.duration
        fullRange.pointee = frame.fullRange; bt709.pointee = frame.bt709
        return 1
    } catch { return (error as? EncoderError)?.code ?? -1 }
}

@_cdecl("hk_vt_decoder_next_surface")
public func decoderNextSurface(_ handle: UnsafeMutableRawPointer, _ image: UnsafeMutablePointer<UnsafeMutableRawPointer?>,
    _ width: UnsafeMutablePointer<Int32>, _ height: UnsafeMutablePointer<Int32>,
    _ pts: UnsafeMutablePointer<Int64>, _ duration: UnsafeMutablePointer<Int64>) -> Int32 {
    image.pointee = nil
    do {
        let output = Unmanaged<Decoder>.fromOpaque(handle).takeUnretainedValue().output
        guard let frame = try output.next() else { return 0 }
        // NV12 full-range / BT.709 cannot be passed off as limited-range BT.601.
        guard CVPixelBufferGetIOSurface(frame.image) != nil,
              let pixels = try? normalizedSurface(frame.image, fullRange: frame.fullRange != 0, bt709: frame.bt709 != 0) else {
            output.restore(frame)
            return 2
        }
        image.pointee = Unmanaged.passRetained(pixels).toOpaque()
        width.pointee = frame.width; height.pointee = frame.height
        pts.pointee = frame.pts; duration.pointee = frame.duration
        return 1
    } catch { return (error as? EncoderError)?.code ?? -1 }
}
