import AVFoundation

// One raw AAC-LC access unit in, one 1024-frame PCM16 block out. No SRC or channel mixing.
private final class AACDecoder {
    let converter: AVAudioConverter
    let compressed: AVAudioCompressedBuffer
    let pcm: AVAudioPCMBuffer
    let channels: Int
    private static let rates: [Int32] = [96000, 88200, 64000, 48000, 44100, 32000, 24000, 22050, 16000, 12000, 11025, 8000]

    init(rate: Int32, channels: Int32) throws {
        guard Self.rates.contains(rate), channels == 1 || channels == 2 else { throw AACDecodeError.configuration }
        var description = AudioStreamBasicDescription(mSampleRate: Double(rate), mFormatID: kAudioFormatMPEG4AAC,
            mFormatFlags: AudioFormatFlags(MPEG4ObjectID.AAC_LC.rawValue), mBytesPerPacket: 0,
            mFramesPerPacket: 1024, mBytesPerFrame: 0, mChannelsPerFrame: UInt32(channels), mBitsPerChannel: 0, mReserved: 0)
        guard let aac = AVAudioFormat(streamDescription: &description),
              let output = AVAudioFormat(commonFormat: .pcmFormatInt16, sampleRate: Double(rate),
                  channels: AVAudioChannelCount(channels), interleaved: true),
              let converter = AVAudioConverter(from: aac, to: output),
              let pcm = AVAudioPCMBuffer(pcmFormat: output, frameCapacity: 1024) else { throw AACDecodeError.configuration }
        self.converter = converter
        self.channels = Int(channels)
        self.pcm = pcm
        converter.primeMethod = .none
        compressed = AVAudioCompressedBuffer(format: aac, packetCapacity: 1, maximumPacketSize: 8192)
    }

    func decode(_ data: UnsafePointer<UInt8>, length: Int32, destination: UnsafeMutablePointer<Int16>, capacity: Int32) throws -> Int32 {
        guard length > 0, length <= compressed.maximumPacketSize, capacity >= 1024 * channels,
              let descriptions = compressed.packetDescriptions else { throw AACDecodeError.packet }
        compressed.data.copyMemory(from: data, byteCount: Int(length))
        compressed.packetCount = 1
        compressed.byteLength = UInt32(length)
        descriptions.pointee = AudioStreamPacketDescription(mStartOffset: 0, mVariableFramesInPacket: 1024, mDataByteSize: UInt32(length))
        pcm.frameLength = 0
        var supplied = false
        var error: NSError?
        let status = converter.convert(to: pcm, error: &error) { [compressed] _, status in
            if supplied { status.pointee = .noDataNow; return nil }
            supplied = true
            status.pointee = .haveData
            return compressed
        }
        guard error == nil, status != .error, supplied, pcm.frameLength == 1024,
              let samples = pcm.int16ChannelData?[0] else {
            converter.reset()
            throw AACDecodeError.packet
        }
        destination.update(from: samples, count: 1024 * channels)
        return Int32(1024 * channels)
    }
}

private enum AACDecodeError: Error { case configuration, packet }

@_cdecl("hk_aac_decoder_create")
public func createAACDecoder(_ rate: Int32, _ channels: Int32,
                             _ handle: UnsafeMutablePointer<UnsafeMutableRawPointer?>) -> Int32 {
    handle.pointee = nil
    return autoreleasepool {
        do {
            handle.pointee = try Unmanaged.passRetained(AACDecoder(rate: rate, channels: channels)).toOpaque()
            return 0
        } catch { return -1 }
    }
}

@_cdecl("hk_aac_decoder_decode")
public func decodeAAC(_ handle: UnsafeMutableRawPointer, _ packet: UnsafePointer<UInt8>, _ length: Int32,
                      _ samples: UnsafeMutablePointer<Int16>, _ capacity: Int32,
                      _ count: UnsafeMutablePointer<Int32>) -> Int32 {
    count.pointee = 0
    return autoreleasepool {
        do {
            count.pointee = try Unmanaged<AACDecoder>.fromOpaque(handle).takeUnretainedValue()
                .decode(packet, length: length, destination: samples, capacity: capacity)
            return 0
        } catch { return -1 }
    }
}

@_cdecl("hk_aac_decoder_destroy")
public func destroyAACDecoder(_ handle: UnsafeMutableRawPointer) {
    Unmanaged<AACDecoder>.fromOpaque(handle).release()
}
