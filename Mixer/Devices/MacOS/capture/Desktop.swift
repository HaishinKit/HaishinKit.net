import CoreGraphics
import Foundation
import ScreenCaptureKit

// Place every display in the same global point space, including monitors to
// the left or above the primary. Round shared edges once to NV12 pixel pairs.
struct DesktopLayout {
    struct Tile {
        let x, y, width, height: Int
    }
    let width, height: Int
    let tiles: [Tile]

    init(displays: [CGRect], backingScale: CGFloat, width: Int?, height: Int?) throws {
        guard !displays.isEmpty, displays.allSatisfy({ !$0.isEmpty && !$0.isInfinite }) else {
            throw CaptureError.unavailable
        }
        let bounds = displays.reduce(CGRect.null) { $0.union($1) }
        guard let size = ScreenSize(points: bounds.size, scale: backingScale) else { throw CaptureError.unsupported }
        let w = width ?? size.width, h = height ?? size.height
        guard (2...8192).contains(w), (2...8192).contains(h), (w | h) & 1 == 0 else { throw CaptureError.unsupported }
        self.width = w
        self.height = h
        let fit = min(CGFloat(w) / bounds.width, CGFloat(h) / bounds.height)
        let xOffset = (CGFloat(w) - bounds.width * fit) / 2
        let yOffset = (CGFloat(h) - bounds.height * fit) / 2
        func x(_ value: CGFloat) -> Int { Int(((value - bounds.minX) * fit + xOffset).rounded()) & ~1 }
        func y(_ value: CGFloat) -> Int { Int(((value - bounds.minY) * fit + yOffset).rounded()) & ~1 }
        tiles = try displays.map { rect in
            let left = x(rect.minX), top = y(rect.minY), right = x(rect.maxX), bottom = y(rect.maxY)
            guard left >= 0, top >= 0, right <= w, bottom <= h, right > left, bottom > top else {
                throw CaptureError.unsupported
            }
            return Tile(x: left, y: top, width: right - left, height: bottom - top)
        }
    }

    func compose(_ frames: [CapturedFrame]) throws -> CapturedFrame {
        guard let first = frames.first, frames.count == tiles.count else { throw CaptureError.unavailable }
        if tiles.count == 1 && first.width == width && first.height == height { return first }
        var pixels = Data(repeating: first.fullRange == 0 ? 16 : 0, count: width * height * 3 / 2)
        try pixels.withUnsafeMutableBytes { output in
            let dst = output.baseAddress!
            memset(dst.advanced(by: width * height), 128, width * height / 2)
            for (tile, frame) in zip(tiles, frames) {
                guard frame.width == tile.width, frame.height == tile.height,
                      frame.pixels.count == tile.width * tile.height * 3 / 2,
                      frame.fullRange == first.fullRange, frame.bt709 == first.bt709 else {
                    throw CaptureError.unsupported
                }
                frame.pixels.withUnsafeBytes { input in
                    for plane in 0..<2 {
                        let source = input.baseAddress!.advanced(by: plane * tile.width * tile.height)
                        let target = dst.advanced(by: plane * width * height + (tile.y >> plane) * width + tile.x)
                        for row in 0..<(tile.height >> plane) {
                            target.advanced(by: row * width).copyMemory(from: source.advanced(by: row * tile.width), byteCount: tile.width)
                        }
                    }
                }
            }
        }
        return CapturedFrame(pixels: pixels, width: Int32(width), height: Int32(height),
                             fullRange: first.fullRange, bt709: first.bt709)
    }
}

protocol DesktopStream: AnyObject {
    func next() throws -> CapturedFrame?
    func stop()
}

extension Capture: DesktopStream {}

// Only the capture worker touches this object. Each child owns its stream
// and retains just the newest sample while another display is being read.
final class DesktopCapture {
    struct Monitor: Equatable {
        let id: CGDirectDisplayID
        let bounds: CGRect
        let scale: CGFloat
    }
    typealias OpenStreams = ([Monitor], DesktopLayout, Int) throws -> [any DesktopStream]

    private let fps: Int
    private let width, height: Int?
    private let now: () -> DispatchTime
    private let displays: () throws -> [Monitor]
    private let open: OpenStreams
    private var monitors: [Monitor] = []
    private var layout: DesktopLayout?
    private var sources: [any DesktopStream] = []
    private var frames: [CapturedFrame?] = []
    private var nextPoll, nextFrame: DispatchTime
    private var firstFrameDeadline: DispatchTime?

    init(fps: Int, width: Int?, height: Int?, now: @escaping () -> DispatchTime = DispatchTime.now,
         displays: @escaping () throws -> [Monitor] = DesktopCapture.activeMonitors,
         open: @escaping OpenStreams = DesktopCapture.startStreams) throws {
        self.fps = fps
        self.width = width
        self.height = height
        self.now = now
        self.displays = displays
        self.open = open
        nextPoll = now()
        nextFrame = nextPoll
        try refresh()
    }

    private static func activeMonitors() throws -> [Monitor] {
        try activeDisplays().filter { CGDisplayMirrorsDisplay($0) == kCGNullDirectDisplay }.sorted().map { id in
            let bounds = CGDisplayBounds(id)
            let mode = CGDisplayCopyDisplayMode(id)
            let scale = mode.map { CGFloat($0.pixelWidth) / CGFloat(max(1, $0.width)) } ?? 1
            return Monitor(id: id, bounds: bounds, scale: max(1, scale))
        }
    }

    private static func startStreams(_ active: [Monitor], _ layout: DesktopLayout, _ fps: Int) throws -> [any DesktopStream] {
        let content = try sharedContent()
        var sources: [Capture] = []
        do {
            for (monitor, tile) in zip(active, layout.tiles) {
                guard let display = content.displays.first(where: { $0.displayID == monitor.id }) else {
                    throw CaptureError.unavailable
                }
                let source = Capture()
                sources.append(source)
                try source.startStream(SCContentFilter(display: display, excludingWindows: []),
                                       fps: fps, width: tile.width, height: tile.height)
            }
        } catch {
            for source in sources { source.stop() }
            throw error
        }
        return sources
    }

    @discardableResult
    private func refresh() throws -> Bool {
        let active = try displays()
        guard !active.isEmpty else { throw CaptureError.unavailable }
        nextPoll = now() + .milliseconds(500)
        if active == monitors { return false }
        stop()
        try checkDeadline()
        let layout = try DesktopLayout(displays: active.map(\.bounds), backingScale: active.map(\.scale).max()!,
                                       width: width, height: height)
        sources = try open(active, layout, fps)
        self.layout = layout
        monitors = active
        frames = Array(repeating: nil, count: active.count)
        // Replacements share the pending wait until the first complete desktop.
        if firstFrameDeadline == nil { firstFrameDeadline = now() + .seconds(10) }
        return true
    }

    private func checkDeadline() throws {
        if let firstFrameDeadline, now() >= firstFrameDeadline { throw CaptureError.timeout }
    }

    func next() throws -> CapturedFrame? {
        try checkDeadline()
        let frame = try poll()
        // A refresh, an empty poll or composition itself can cross the deadline.
        try checkDeadline()
        if frame != nil { firstFrameDeadline = nil }
        return frame
    }

    private func poll() throws -> CapturedFrame? {
        if now() >= nextPoll {
            try refresh()
            try checkDeadline()
        }
        guard now() >= nextFrame, let layout else { return nil }
        var changed = false
        do {
            for i in sources.indices {
                if let frame = try sources[i].next() {
                    frames[i] = frame
                    changed = true
                }
            }
        } catch {
            // ScreenCaptureKit may end a removed display before the next layout poll.
            // Never compose old frames with the replacement streams.
            guard try refresh() else { throw error }
            return nil
        }
        // ScreenCaptureKit can stop delivering frames for a static monitor.
        guard changed, frames.allSatisfy({ $0 != nil }) else { return nil }
        nextFrame = now() + .nanoseconds(1_000_000_000 / fps)
        return try layout.compose(frames.compactMap { $0 })
    }

    func stop() {
        for source in sources { source.stop() }
        sources.removeAll()
        frames.removeAll()
    }
}
