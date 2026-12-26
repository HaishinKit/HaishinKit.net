// Appended to Audio.swift in a temporary file so tests can exercise its private adapter without exported test APIs.
extension AudioStream {
    static func validate() throws {
        func require(_ valid: Bool, _ message: String) throws {
            if !valid { throw NSError(domain: "MacAudioValidation", code: 1, userInfo: [NSLocalizedDescriptionKey: message]) }
        }
        let mono = AVAudioFormat(commonFormat: .pcmFormatFloat32, sampleRate: 44100, channels: 1, interleaved: false)!
        let stereo = AVAudioFormat(commonFormat: .pcmFormatInt16, sampleRate: 48000, channels: 2, interleaved: true)!
        let converter = AVAudioConverter(from: mono, to: stereo)!
        converter.channelMap = [0, 0]; converter.primeMethod = .none
        let input = AVAudioPCMBuffer(pcmFormat: mono, frameCapacity: 4410)!
        input.frameLength = 4410
        for frame in 0..<4410 { input.floatChannelData![0][frame] = Float(sin(Double(frame) * 440 * 2 * .pi / 44100) * 0.1) }
        let capture = AudioStream(playback: false, disconnect: {})
        capture.convertCapture(input, converter: converter, stereo: stereo)
        var pcm = [Int16](repeating: 0, count: 1920)
        try require(capture.transfer(&pcm, frames: 960) == 1, "Converted capture did not supply 20 ms")
        var squares: Double = 0
        for i in stride(from: 0, to: pcm.count, by: 2) {
            try require(pcm[i] == pcm[i + 1], "Mono input was not duplicated into stereo")
            squares += Double(pcm[i]) * Double(pcm[i])
        }
        try require(sqrt(squares / 960) > 1000, "Resampled signal is silent")
        capture.close()
        print("PASS 44.1kHz mono -> 48kHz stereo PCM16 resampling and channel duplication")

        let nativeStereo = AVAudioFormat(commonFormat: .pcmFormatFloat32, sampleRate: 48000, channels: 2, interleaved: false)!
        let stereoInput = AVAudioPCMBuffer(pcmFormat: nativeStereo, frameCapacity: 4800)!
        stereoInput.frameLength = 4800
        stereoInput.floatChannelData![0].update(repeating: 0.125, count: 4800)
        stereoInput.floatChannelData![1].update(repeating: -0.25, count: 4800)
        let stereoConverter = AVAudioConverter(from: nativeStereo, to: stereo)!
        stereoConverter.channelMap = [0, 1]; stereoConverter.primeMethod = .none
        let distinct = AudioStream(playback: false, disconnect: {})
        distinct.convertCapture(stereoInput, converter: stereoConverter, stereo: stereo)
        try require(distinct.transfer(&pcm, frames: 960) == 1, "Stereo conversion returned no audio")
        for i in stride(from: 0, to: pcm.count, by: 2) {
            try require(abs(Int(pcm[i]) - 4096) <= 1 && abs(Int(pcm[i + 1]) + 8192) <= 1, "Stereo channel order or interleaving changed")
        }
        distinct.close()
        print("PASS distinct stereo channels remain interleaved and correctly ordered")

        let newest = AudioStream(playback: false, disconnect: {})
        let old = [Int16](repeating: 1, count: 4800)
        var fresh = [Int16](repeating: 2, count: 9600)
        old.withUnsafeBufferPointer { newest.append($0.baseAddress!, samples: $0.count) }
        fresh.withUnsafeBufferPointer { newest.append($0.baseAddress!, samples: $0.count) }
        try require(newest.transfer(&fresh, frames: 4800) == 1 && fresh.allSatisfy({ $0 == 2 }), "Capture queue did not retain newest 100ms")
        newest.close()
        print("PASS bounded capture queue drops stale samples after consumer stalls")

        let playback = AudioStream(playback: true, disconnect: {})
        var full = [Int16](repeating: 0, count: 9600)
        try require(playback.transfer(&full, frames: 4800) == 1, "Cannot fill output queue")
        let handle = Unmanaged.passUnretained(playback).toOpaque()
        let start = DispatchTime.now()
        try require(writeAudio(handle, &pcm, 960, 100) == -2 && DispatchTime.now() >= start + 0.1,
                    "A full output queue did not report a write timeout")

        // Release 240 stereo frames at a time. The entire write takes longer than the deadline.
        DispatchQueue.global().async {
            for _ in 0..<4 {
                Thread.sleep(forTimeInterval: 0.2)
                playback.condition.lock()
                playback.first = (playback.first + 480) % playback.ring.count
                playback.count -= 480
                playback.condition.broadcast()
                playback.condition.unlock()
            }
        }
        try require(writeAudio(handle, &pcm, 960, 600) == 1 && playback.count == full.count,
                    "A partial drain did not restart the output deadline")
        print("PASS blocked output timeout and progress during a long write")

        let finished = DispatchSemaphore(value: 0)
        let result = TestResult()
        DispatchQueue.global().async {
            var waiting = [Int16](repeating: 0, count: 1920)
            result.value = playback.transfer(&waiting, frames: 960, timeoutMs: 3000)
            finished.signal()
        }
        try require(finished.wait(timeout: .now() + 0.05) == .timedOut, "Full queue did not apply backpressure")
        playback.stop()
        try require(finished.wait(timeout: .now() + 1) == .success && result.value == 0, "Cancellation did not wake a blocked transfer")
        playback.close()
        print("PASS output backpressure and cancellation wakeup")
    }
}
private final class TestResult: @unchecked Sendable { var value: Int32 = -100 }
@main private struct AudioValidation {
    static func main() throws { try AudioStream.validate() }
}
