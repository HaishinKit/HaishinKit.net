import AppKit
import CoreGraphics
import ScreenCaptureKit

// Opt-in. Capture only the synthetic window we create. No saved image and
// no access request, even if the validation host has no screen permission.
@main
struct WindowValidation {
    @MainActor
    static func main() async {
        guard CGPreflightScreenCaptureAccess() else {
            print("SKIP: requires existing Screen Recording consent.")
            exit(77)
        }
        let app = NSApplication.shared
        app.setActivationPolicy(.accessory)
        app.finishLaunching()
        let window = NSWindow(contentRect: NSRect(x: 30, y: 30, width: 320, height: 180),
                              styleMask: .borderless, backing: .buffered, defer: false)
        window.isReleasedWhenClosed = false
        window.hasShadow = false
        window.backgroundColor = .red
        window.title = "HaishinKit resize fixture"
        window.orderFrontRegardless()
        let number = CGWindowID(window.windowNumber)
        let id = "window:\(number):\(ProcessInfo.processInfo.processIdentifier)"
        do {
            // WindowServer may not publish the new window immediately.
            for _ in 0..<20 {
                let available = try await SCShareableContent.excludingDesktopWindows(true, onScreenWindowsOnly: true)
                if available.windows.contains(where: { $0.windowID == number }) { break }
                try await Task.sleep(for: .milliseconds(100))
            }
            for fixed in [false, true] {
                window.backgroundColor = .red
                window.display()
                try await Task.sleep(for: .milliseconds(500))
                let input = Capture()
                defer { input.stop() }
                try await Task.detached {
                    try input.startScreen(id, fps: 30, width: fixed ? 320 : nil, height: fixed ? 180 : nil)
                }.value
                var previousLuma = 0
                for (width, height, color) in [(320, 180, NSColor.red), (180, 320, .green), (320, 180, .yellow)] {
                    window.setContentSize(NSSize(width: width, height: height))
                    window.backgroundColor = color
                    window.display()
                    let scale = Int(window.backingScaleFactor)
                    let expected = fixed ? (320, 180) : (width * scale, height * scale)
                    let clock = ContinuousClock()
                    let start = clock.now
                    var last: (Int, Int)?
                    var luma = previousLuma
                    while start.duration(to: clock.now) < .seconds(5) {
                        if let frame = try input.next() {
                            last = (Int(frame.width), Int(frame.height))
                            // Ignore padding and the cursor when fitting a portrait source
                            // into a fixed landscape canvas.
                            var histogram = [Int](repeating: 0, count: 256)
                            for pixel in frame.pixels.prefix(Int(frame.width * frame.height)) where pixel > 30 {
                                histogram[Int(pixel)] += 1
                            }
                            let dominant = histogram.indices.max { histogram[$0] < histogram[$1] }!
                            luma = histogram[dominant] > 0 ? dominant : 0
                        }
                        if let last, last == expected, luma > previousLuma + 10,
                           start.duration(to: clock.now) > .milliseconds(500) { break }
                        try await Task.sleep(for: .milliseconds(25))
                    }
                    guard let last, last == expected, luma > previousLuma + 10 else {
                        throw NSError(domain: "Resize", code: 1, userInfo: [NSLocalizedDescriptionKey:
                            "Y=\(luma) after \(previousLuma). Expected \(expected), received \(String(describing: last))"])
                    }
                    previousLuma = luma
                    print("PASS: Y=\(luma) \(fixed ? "fixed" : "source") output \(last) at \(width) × \(height) points")
                }
            }
            window.close()
        } catch {
            window.close()
            print("FAIL: \(error) \(error.localizedDescription)")
            exit(1)
        }
    }
}
