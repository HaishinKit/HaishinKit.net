import AVFoundation

// Fixed-frame adapter for IAudioEncoder. Call each instance on one processing thread.
private final class AACEncoder {
    let converter: AVAudioConverter
    let input: AVAudioPCMBuffer
    let output: AVAudioCompressedBuffer
    let channels: Int

    init(rate: Int32, channels: Int32, bitrate: Int32) throws {
        guard [8000, 11025, 12000, 16000, 22050, 24000, 32000, 44100, 48000].contains(rate), [1, 2].contains(channels),
              let pcm = AVAudioFormat(commonFormat: .pcmFormatInt16, sampleRate: Double(rate),
                                      channels: AVAudioChannelCount(channels), interleaved: true),
              let aac = AVAudioFormat(settings: [AVFormatIDKey: kAudioFormatMPEG4AAC,
                  AVSampleRateKey: rate, AVNumberOfChannelsKey: channels]),
              let converter = AVAudioConverter(from: pcm, to: aac),
              converter.outputFormat.sampleRate == Double(rate),
              converter.outputFormat.channelCount == AVAudioChannelCount(channels),
              let input = AVAudioPCMBuffer(pcmFormat: pcm, frameCapacity: 1024),
              converter.applicableEncodeBitRates?.contains(NSNumber(value: bitrate)) == true else {
            throw AACError.invalidConfiguration
        }
        converter.bitRate = Int(bitrate)
        converter.primeMethod = .normal
        self.converter = converter
        self.input = input
        self.channels = Int(channels)
        output = AVAudioCompressedBuffer(format: aac, packetCapacity: 1,
                                        maximumPacketSize: converter.maximumOutputPacketSize)
    }

    func encode(_ pcm: UnsafePointer<Int16>, count: Int32,
                destination: UnsafeMutablePointer<UInt8>, capacity: Int32) throws -> Int32 {
        guard count == 1024 * channels, capacity >= converter.maximumOutputPacketSize,
              let inputBytes = input.int16ChannelData?[0] else { throw AACError.invalidConfiguration }
        input.frameLength = 1024
        inputBytes.update(from: pcm, count: Int(count))
        output.packetCount = 0
        output.byteLength = 0
        var supplied = false
        var error: NSError?
        let status = converter.convert(to: output, error: &error) { [input] _, status in
            if supplied {
                status.pointee = .noDataNow
                return nil
            }
            supplied = true
            status.pointee = .haveData
            return input
        }
        if let error { throw error }
        guard status != .error, supplied, output.packetCount == 1,
              let description = output.packetDescriptions?.pointee,
              description.mStartOffset >= 0, description.mDataByteSize > 0,
              description.mStartOffset + Int64(description.mDataByteSize) <= Int64(output.byteLength),
              description.mDataByteSize <= capacity else { throw AACError.invalidPacket }
        destination.update(from: output.data.advanced(by: Int(description.mStartOffset))
            .assumingMemoryBound(to: UInt8.self), count: Int(description.mDataByteSize))
        return Int32(description.mDataByteSize)
    }
}

private enum AACError: Error { case invalidConfiguration, invalidPacket }

@_cdecl("hk_aac_create")
public func createAAC(_ rate: Int32, _ channels: Int32, _ bitrate: Int32,
                      _ handle: UnsafeMutablePointer<UnsafeMutableRawPointer?>,
                      _ delay: UnsafeMutablePointer<Int32>, _ capacity: UnsafeMutablePointer<Int32>) -> Int32 {
    handle.pointee = nil
    return autoreleasepool {
        do {
            let encoder = try AACEncoder(rate: rate, channels: channels, bitrate: bitrate)
            guard let size = Int32(exactly: encoder.converter.maximumOutputPacketSize), size > 0,
                  let leading = Int32(exactly: encoder.converter.primeInfo.leadingFrames) else { return -1 }
            capacity.pointee = size
            delay.pointee = leading
            handle.pointee = Unmanaged.passRetained(encoder).toOpaque()
            return 0
        } catch { return -1 }
    }
}

@_cdecl("hk_aac_encode")
public func encodeAAC(_ handle: UnsafeMutableRawPointer, _ pcm: UnsafePointer<Int16>, _ count: Int32,
                      _ output: UnsafeMutablePointer<UInt8>, _ capacity: Int32,
                      _ length: UnsafeMutablePointer<Int32>) -> Int32 {
    length.pointee = 0
    return autoreleasepool {
        do {
            length.pointee = try Unmanaged<AACEncoder>.fromOpaque(handle).takeUnretainedValue()
                .encode(pcm, count: count, destination: output, capacity: capacity)
            return 0
        } catch { return -1 }
    }
}

@_cdecl("hk_aac_destroy")
public func destroyAAC(_ handle: UnsafeMutableRawPointer) {
    Unmanaged<AACEncoder>.fromOpaque(handle).release()
}
