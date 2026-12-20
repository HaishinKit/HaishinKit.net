import Foundation
@preconcurrency import ScreenCaptureKit

// Both the system picker and enumerated sources use backing pixels. The pixel
// buffer itself only tells us the previously configured output dimensions.
@available(macOS 14.0, *)
struct ScreenSize: Equatable {
    let width: Int
    let height: Int

    init?(points: CGSize, scale: CGFloat) {
        guard points.width.isFinite, points.height.isFinite, points.width > 0, points.height > 0,
              scale.isFinite, scale > 0 else { return nil }
        let factor = min(scale, 8192 / max(points.width, points.height))
        width = max(2, Int(points.width * factor) & ~1)
        height = max(2, Int(points.height * factor) & ~1)
    }

    init?(frame: [SCStreamFrameInfo: Any]) {
        func extent(_ key: SCStreamFrameInfo) -> CGSize? {
            if let rect = frame[key] as? CGRect { return rect.size }
            if let dict = frame[key] as? [String: Any] {
                return CGRect(dictionaryRepresentation: dict as CFDictionary)?.size
            }
            return nil
        }
        guard let scale = frame[.scaleFactor] as? NSNumber else { return nil }
        if let points = extent(.screenRect), points.width > 0, points.height > 0 {
            self.init(points: points, scale: CGFloat(scale.doubleValue))
        } else {
            // contentRect is expressed in surface points after fitting to the canvas.
            guard let points = extent(.contentRect), let fit = frame[.contentScale] as? NSNumber,
                  fit.doubleValue > 0 else { return nil }
            self.init(points: points, scale: CGFloat(scale.doubleValue / fit.doubleValue))
        }
    }
}

// All post-start changes run on the stream's serial sample queue. Coalesce
// drag events, including a final resize that arrives while an update is pending.
@available(macOS 14.0, *)
final class ScreenResize: @unchecked Sendable {
    private let config: SCStreamConfiguration
    private let queue: DispatchQueue
    private var requested: ScreenSize
    private var applying = false
    private let failure: (Error) -> Void

    init?(filter: SCContentFilter, config: SCStreamConfiguration, queue: DispatchQueue, failure: @escaping (Error) -> Void) {
        guard let size = ScreenSize(points: filter.contentRect.size, scale: max(1, CGFloat(filter.pointPixelScale))) else { return nil }
        self.config = config
        self.queue = queue
        self.failure = failure
        requested = size
        config.width = size.width
        config.height = size.height
    }

    func observe(_ frame: [SCStreamFrameInfo: Any], stream: SCStream) {
        guard let size = ScreenSize(frame: frame), requested != size else { return }
        requested = size
        apply(stream)
    }

    private func apply(_ stream: SCStream) {
        guard !applying, config.width != requested.width || config.height != requested.height else { return }
        applying = true
        config.width = requested.width
        config.height = requested.height
        stream.updateConfiguration(config) { [weak self, weak stream] error in
            self?.queue.async { [weak self, weak stream] in
                guard let self, let stream else { return }
                if let error { self.failure(error); return }
                self.applying = false
                self.apply(stream)
            }
        }
    }
}
