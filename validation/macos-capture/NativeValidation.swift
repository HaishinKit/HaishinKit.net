import CoreMedia
import CoreVideo
import Foundation
import ScreenCaptureKit

@main
struct NativeValidation {
    static func main() throws {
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
}
