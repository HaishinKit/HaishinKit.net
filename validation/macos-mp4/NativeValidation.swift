// Appended to Recording.swift in a temporary source file so production types remain private.
extension Recording {
    func checkVideoBudget(fps: Int) throws {
        var buffer: CVPixelBuffer?
        guard CVPixelBufferPoolCreatePixelBuffer(nil, pixelPool, &buffer) == kCVReturnSuccess,
              let buffer else { throw RecordingError.failed }
        var bytes = CVPixelBufferGetDataSize(buffer)
        if let surface = CVPixelBufferGetIOSurface(buffer)?.takeUnretainedValue() {
            bytes = max(bytes, IOSurfaceGetAllocSize(surface))
        }
        precondition(maxVideoFrames >= 2 && maxVideoFrames <= fps * 2)
        precondition(bytes * maxVideoFrames <= 64 * 1024 * 1024,
            "Aligned pending video allocations exceeded 64 MiB")
        print("PASS pending video budget \(width)x\(height): \(bytes) bytes/frame, \(maxVideoFrames) frames")
    }
}

@main
struct NativeValidation {
    static func main() throws {
        for (width, height, fps) in [(720, 1280, 30), (66, 4096, 240), (2, 4096, 240), (4096, 4096, 30)] {
            let destination = FileManager.default.temporaryDirectory.appendingPathComponent("hk-mp4-budget-\(UUID().uuidString).mp4")
            do {
                let recording = try Recording(path: destination.path, width: width, height: height,
                    fps: fps, bitrate: 1_800_000, audioBitrate: 128_000, withAudio: false)
                try recording.checkVideoBudget(fps: fps)
            }
            precondition(!FileManager.default.fileExists(atPath: destination.path))
        }
    }
}
