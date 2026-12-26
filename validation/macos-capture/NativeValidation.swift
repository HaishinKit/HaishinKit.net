import CoreMedia
import CoreVideo
import Foundation
import ScreenCaptureKit

@main
struct NativeValidation {
    static func main() throws {
        let window = WindowTarget("window:21:42")!
        precondition(window.matches(21, owner: 42))
        precondition(!window.matches(21, owner: 43) && !window.matches(21, owner: nil))
        precondition(!window.matches(22, owner: 42))
        precondition(WindowTarget("window:21")!.matches(21, owner: 42))
        for invalid in ["window:", "window:21:", "window:21:0", "window:21:-1", "window:21:42:43", "window:21:2147483648"] {
            precondition(WindowTarget(invalid) == nil)
        }
        print("PASS macOS window owner validation, ID reuse and legacy open IDs")

        // Simulate a resize, a move to a display with another backing scale, and
        // a surface that has already been scaled into a smaller capture canvas.
        var info: [SCStreamFrameInfo: Any] = [.scaleFactor: 2, .screenRect: CGRect(x: -80, y: 10, width: 800, height: 450).dictionaryRepresentation]
        let initial = ScreenSize(frame: info)!
        precondition(initial.width == 1600 && initial.height == 900)
        info[.screenRect] = CGRect(x: 0, y: 0, width: 301, height: 455)
        let portrait = ScreenSize(frame: info)!
        precondition(portrait.width == 602 && portrait.height == 910)
        info[.scaleFactor] = 1
        let standard = ScreenSize(frame: info)!
        precondition(standard.width == 300 && standard.height == 454)
        info = [.scaleFactor: 2, .contentScale: 0.5, .contentRect: CGRect(x: 0, y: 0, width: 400, height: 225)]
        precondition(ScreenSize(frame: info) == initial)
        info[.contentScale] = 0
        precondition(ScreenSize(frame: info) == nil)
        precondition(ScreenSize(points: .zero, scale: 2) == nil)
        precondition(ScreenSize(points: CGSize(width: CGFloat.infinity, height: 1), scale: 1) == nil)
        let large = ScreenSize(points: CGSize(width: 8192, height: 4096), scale: 2)!
        precondition(large.width == 8192 && large.height == 4096)
        print("PASS source-sized ScreenCaptureKit resize, Retina scaling, fitted frames, even dimensions and cap")

        let pair = [CGRect(x: -4, y: -2, width: 4, height: 4), CGRect(x: 0, y: 0, width: 4, height: 4)]
        let retina = try DesktopLayout(displays: pair, backingScale: 2, width: nil, height: nil)
        precondition(retina.width == 16 && retina.height == 12 && retina.tiles[1].x == 8 && retina.tiles[1].y == 4)
        let capped = try DesktopLayout(displays: [CGRect(x: 0, y: 0, width: 12000, height: 3000)],
                                       backingScale: 2, width: nil, height: nil)
        precondition(capped.width == 8192 && capped.height == 2048)
        let layout = try DesktopLayout(displays: pair, backingScale: 2, width: 12, height: 6)
        let left = CapturedFrame(pixels: Data(repeating: 80, count: 16) + Data(repeating: 100, count: 8),
                                 width: 4, height: 4, fullRange: 0, bt709: 1)
        let right = CapturedFrame(pixels: Data(repeating: 150, count: 16) + Data(repeating: 175, count: 8),
                                  width: 4, height: 4, fullRange: 0, bt709: 1)
        let desktop = try layout.compose([left, right])
        precondition(desktop.width == 12 && desktop.height == 6 && desktop.pixels.count == 108)
        for row in 0..<6 {
            for col in 0..<12 {
                let a = (2..<6).contains(col) && row < 4
                let b = (6..<10).contains(col) && row >= 2
                precondition(desktop.pixels[row * 12 + col] == (a ? 80 : b ? 150 : 16))
                precondition(desktop.pixels[72 + row / 2 * 12 + col] == (a ? 100 : b ? 175 : 128))
            }
        }
        do { _ = try layout.compose([left]); fatalError("Partial desktop accepted") } catch { }
        print("PASS macOS combined desktop origin, scaling, NV12 planes, padding and incomplete display set")
        try desktopDeadlines(left, right)

        for format in [kCVPixelFormatType_420YpCbCr8BiPlanarVideoRange, kCVPixelFormatType_420YpCbCr8BiPlanarFullRange] {
            var pixel: CVPixelBuffer?
            let status = CVPixelBufferCreate(nil, 8, 6, format, nil, &pixel)
            guard status == 0, let pixel else { fatalError("pixel allocation") }
            CVBufferSetAttachment(pixel, kCVImageBufferYCbCrMatrixKey, kCVImageBufferYCbCrMatrix_ITU_R_709_2, .shouldPropagate)
            precondition(CVPixelBufferLockBaseAddress(pixel, []) == 0)
            for plane in 0..<2 {
                let pointer = CVPixelBufferGetBaseAddressOfPlane(pixel, plane)!.assumingMemoryBound(to: UInt8.self)
                let stride = CVPixelBufferGetBytesPerRowOfPlane(pixel, plane)
                for row in 0..<(6 >> plane) {
                    for col in 0..<8 { pointer[row * stride + col] = plane == 0 ? 80 : col % 2 == 0 ? 100 : 150 }
                }
            }
            CVPixelBufferUnlockBaseAddress(pixel, [])
            let frame = try CapturedFrame(pixel)
            precondition(frame.width == 8 && frame.height == 6 && frame.pixels.count == 72)
            precondition(frame.bt709 == 1 && frame.fullRange == (format == kCVPixelFormatType_420YpCbCr8BiPlanarFullRange ? 1 : 0))
            precondition(CVPixelBufferLockBaseAddress(pixel, []) == 0)
            CVPixelBufferGetBaseAddressOfPlane(pixel, 0)!.assumingMemoryBound(to: UInt8.self)[0] = 200
            CVPixelBufferUnlockBaseAddress(pixel, [])
            precondition(frame.pixels.prefix(48).allSatisfy { $0 == 80 })
            precondition(frame.pixels[48] == 100 && frame.pixels[49] == 150)
            CVBufferSetAttachment(pixel, kCVImageBufferYCbCrMatrixKey, kCVImageBufferYCbCrMatrix_ITU_R_2020, .shouldPropagate)
            do { _ = try CapturedFrame(pixel); fatalError("BT2020 accepted") } catch { }
            CVBufferSetAttachment(pixel, kCVImageBufferYCbCrMatrixKey, kCVImageBufferYCbCrMatrix_ITU_R_709_2, .shouldPropagate)
            CVBufferSetAttachment(pixel, kCVImageBufferTransferFunctionKey, kCVImageBufferTransferFunction_ITU_R_2100_HLG, .shouldPropagate)
            do { _ = try CapturedFrame(pixel); fatalError("HLG accepted") } catch { }
        }
        for status in [SCFrameStatus.idle, .started] {
            let capture = Capture()
            precondition(!capture.acceptsScreenStatus(status))
            let frame = try capture.next()
            precondition(frame == nil)
        }
        for status in [SCFrameStatus.blank, .suspended, .stopped] {
            let capture = Capture()
            precondition(!capture.acceptsScreenStatus(status))
            do { _ = try capture.next(); fatalError("ended source retained") } catch { }
        }
        let inactive = Capture()
        inactive.sourceEnded()
        do { _ = try inactive.next(); fatalError("inactive source retained") } catch { }
        for value: Any? in [nil, "", " \n\t", false] {
            precondition(!hasCameraUsageDescription(value))
        }
        precondition(hasCameraUsageDescription("Camera capture"))
        print("PASS native capture status/permission guard, NV12 stride/copy ownership/range/matrix/HDR boundary")
    }

    private final class Stream: DesktopStream {
        var read: () throws -> CapturedFrame? = { nil }
        var stopped = false

        func next() throws -> CapturedFrame? {
            precondition(!stopped)
            defer { read = { nil } }
            return try read()
        }

        func stop() { precondition(!stopped); stopped = true }
    }

    private static func desktopDeadlines(_ left: CapturedFrame, _ right: CapturedFrame) throws {
        enum Poll { case frame, empty, refresh, rebuild, disconnected, expired }
        let cases: [(Poll, Int)] = [
            (.frame, 9_999), (.frame, 10_000), (.frame, 10_001), (.empty, 10_000),
            (.refresh, 10_000), (.rebuild, 10_000), (.disconnected, 10_000), (.expired, 10_000)
        ]
        for fixed in [false, true] {
            for (poll, arrival) in cases {
                var time = 0
                var onOpen = { time += 500 }
                var id: CGDirectDisplayID = 2
                var streams: [Stream] = []
                let desktop = try DesktopCapture(fps: 30, width: fixed ? 8 : nil, height: fixed ? 4 : nil,
                    now: { DispatchTime(uptimeNanoseconds: 1) + .milliseconds(time) },
                    displays: {
                        [.init(id: 1, bounds: CGRect(x: 0, y: 0, width: 4, height: 4), scale: 1),
                         .init(id: id, bounds: CGRect(x: 4, y: 0, width: 4, height: 4), scale: 1)]
                    }, open: { monitors, _, _ in
                        precondition(streams.allSatisfy(\.stopped))
                        streams = monitors.map { _ in Stream() }
                        onOpen()
                        return streams
                    })
                defer { desktop.stop(); precondition(streams.allSatisfy(\.stopped)) }
                func pending() throws {
                    let frame = try desktop.next()
                    precondition(frame == nil)
                }
                func expect(_ reason: CaptureError) throws {
                    do { _ = try desktop.next(); fatalError("Missing \(reason) for \(poll) at \(arrival) ms") }
                    catch let error as CaptureError { precondition(error == reason) }
                }

                // Startup ends only when both displays contribute. A static desktop can stay idle.
                streams[0].read = { left }
                try pending()
                time += 9_999
                streams[1].read = { right }
                let first = try desktop.next()
                precondition(first != nil)
                time += 60_000
                try pending()

                // A new layout gets a fresh wait after setup. Subsequent changes share it,
                // but must discard the previous display samples.
                id += 1
                time += 500
                try pending()
                let start = time
                streams[0].read = { left }
                try pending()
                id += 1
                time = start + 8_000
                try pending()
                streams[1].read = { right }
                try pending()

                time = start + 9_998
                switch poll {
                case .expired:
                    time = start + arrival
                    streams[0].read = { fatalError("Polled an expired stream") }
                case .refresh:
                    id += 1
                    onOpen = {
                        time = start + arrival
                        streams[0].read = { fatalError("Polled after a late refresh") }
                    }
                case .rebuild:
                    // An early stream failure forces a rescan. Reopening crosses the deadline.
                    onOpen = { time = start + arrival }
                    streams[0].read = { id += 1; throw CaptureError.unavailable }
                case .disconnected:
                    streams[0].read = { time = start + arrival; throw CaptureError.unavailable }
                case .frame, .empty:
                    streams[0].read = { time = start + arrival; return poll == .frame ? left : nil }
                }
                if poll == .disconnected {
                    try expect(.unavailable)
                } else if arrival >= 10_000 {
                    try expect(.timeout)
                } else {
                    let complete = try desktop.next()
                    precondition(complete?.pixels == first?.pixels)
                    time += 60_000
                    try pending()
                    id += 1
                    try pending() // The next poll is not due yet.
                    time += 500
                    try pending()
                    time += 10_000
                    try expect(.timeout)
                }
            }
        }
        print("PASS combined desktop deadlines, monitor replacement, idle, disconnect and stream cleanup")
    }
}
