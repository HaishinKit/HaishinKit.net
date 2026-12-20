import AppKit
import WebKit
import Foundation
import Darwin

private final class Result: @unchecked Sendable {
    let lock = NSLock(); var done = false; var failed = false
    func finish(_ error: Error?) { lock.lock(); failed = error != nil; done = true; lock.unlock() }
    var finished: Bool { lock.lock(); defer { lock.unlock() }; return done }
}
private enum Failure: Error { case check(String) }
private func require(_ value: @autoclosure () -> Bool, _ message: String) throws {
    if !value() { throw Failure.check(message) }
}
@main struct Validation {
    static func main() {
        _ = NSApplication.shared
        NSApp.setActivationPolicy(.prohibited)
        let result = Result()
        let url = CommandLine.arguments[1]
        DispatchQueue.global().async {
            do {
                let profile = UUID()
                for index in 0..<5 {
                    let navigating = index == 4
                    let handle = (navigating ? url + "?navigate" : url).withCString { address in
                        "#marker {background:rgb(0,255,0) !important}".withCString { css in
                            if navigating { return createConfiguredBrowser(address, css, 64, 64, 1800, nil) }
                            if index < 2 {
                                return profile.uuidString.withCString { createConfiguredBrowser(address, css, 64, 64, 500, $0) }
                            }
                            return createBrowser(address, css, 64, 64)
                        }
                    }
                    guard let handle = handle else { throw Failure.check("create") }
                    do {
                        var bytes = [UInt8](repeating: 0, count: 64*64*4)
                        var sequence: Int64 = 0
                        var firstSnapshot: Date?
                        var changed = false; var first: [UInt8]?
                        let deadline = Date().addingTimeInterval(15)
                        while Date() < deadline && !changed {
                            try require(browserState(handle) < 2, "WebKit failed")
                            var next: Int64 = 0
                            let size = bytes.withUnsafeMutableBufferPointer { ptr in copyBrowser(handle, ptr.baseAddress!, Int32(ptr.count), sequence, &next) }
                            if size > 0 {
                                if index < 2 || navigating, let firstSnapshot = firstSnapshot {
                                    try require(Date().timeIntervalSince(firstSnapshot) > (navigating ? 1.45 : 0.32), "configured snapshot interval ignored")
                                } else { firstSnapshot = Date() }
                                try require(size == 64*64*4, "frame dimensions")
                                try require(stride(from: 3, to: bytes.count, by: 4).contains { bytes[$0] == 0 }, "transparent pixels")
                                try require(stride(from: 3, to: bytes.count, by: 4).contains { bytes[$0] > 100 && bytes[$0] < 200 }, "partial alpha")
                                try require(stride(from: 0, to: bytes.count, by: 4).contains { bytes[$0+1] > 200 && bytes[$0] < 30 && bytes[$0+2] < 30 && bytes[$0+3] == 255 }, "custom CSS")
                                if let first = first { changed = bytes != first } else { first = bytes }
                                sequence = next
                            }
                            Thread.sleep(forTimeInterval: 0.05)
                        }
                        try require(changed && sequence > 1, "requestAnimationFrame did not advance")
                    } catch { freeBrowser(handle); throw error }
                    freeBrowser(handle)
                    try require(browserActiveCount() == 0, "view retained after free")
                }
                DispatchQueue.main.async {
                    WKWebsiteDataStore.remove(forIdentifier: profile) { error in
                        if let error = error { print("FAIL: profile cleanup \(error)") }
                        else { print("PASS: SDK WebKit interval, CSS, transparency, animation, profile removal and repeated native teardown") }
                        result.finish(error)
                    }
                }
            } catch { print("FAIL: SDK WebKit \(error)"); result.finish(error) }
        }
        let deadline = Date().addingTimeInterval(40)
        while !result.finished && Date() < deadline { _ = RunLoop.main.run(mode: .default, before: Date().addingTimeInterval(0.05)) }
        exit(result.finished && !result.failed ? 0 : 1)
    }
}
