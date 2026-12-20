# 🍎 macOS camera and screen capture

`MacCapture` is the internal backend for the existing `MediaDevices`/`MediaDeviceSession` entry points.
It supplies owned, even-sized 8-bit NV12 frames, normalized to the mixer's limited-range BT.601.
Camera capture uses AVFoundation; displays and windows use ScreenCaptureKit. This native target requires macOS 27.2 or later.

## 🔧 Build

```sh
bash Mixer/Devices/MacOS/capture/build.sh /path/to/app/libhkmaccapture.dylib
```

Use Xcode with Swift. The sample and its Homebrew dependencies are validated on macOS 27.2; older systems are not supported by this build. Build on the destination architecture.
The host application must have `NSCameraUsageDescription` and a stable application/signing identity.
Screen Recording consent belongs to that identity and is managed by macOS.

Enumeration does not request consent. It lists cameras, the combined desktop and active displays immediately, and adds
shareable windows only when Screen Recording is already authorized. Refresh after granting access.
Selecting a camera or screen can request consent; denial produces an actionable permission error.
An endpoint can disappear between listing and startup. Camera output dimensions can differ from the requested dimensions.
Screen/window capture defaults to 1280×720 and supports explicit even dimensions up to 8192 per side.
`MediaDeviceSession.ScreenAtSourceSize` follows ScreenCaptureKit frame metadata in backing pixels,
rounding down to even dimensions and scaling to fit that limit. The system picker and direct capture
share the same resize logic. Rebuild both native bridges to pick up the change.
For `ScreenTargetKind.Desktop`, one stream per active non-mirrored display is combined in
global point coordinates. The highest backing scale sets the source-size canvas, capped
at 8192 per side. Fixed-size requests fit the layout into the requested dimensions.
The bridge holds the last frame from idle screens, checks for layout changes twice
per second and rebuilds the streams after changes. If a stream ends first,
the bridge rechecks the layout immediately. An unchanged layout or a failed
rebuild ends the session and requires reconnecting the desktop.
System audio capture is disabled. HDR/BT.2020 capture is unsupported.

Native callbacks copy into a single latest-frame slot. The managed capture worker polls that slot,
copies ownership into `ScreenFrame`, and invokes the receiver on that worker. No managed pointers
are retained by native callbacks. Cancellation stops polling even with a static or unavailable source;
startup/content discovery has bounded native timeouts. A source producing no initial frame times out.
Screen startup cancellation can wait for the in-progress ScreenCaptureKit setup timeout.

## 🧪 Validation

```sh
bash validation/macos-capture/run.sh
# Only after granting permissions explicitly to the current host identity:
dotnet validation/macos-capture/bin/Release/net10.0/MacOSCaptureValidation.dll --capture screen
dotnet validation/macos-capture/bin/Release/net10.0/MacOSCaptureValidation.dll --capture camera
# Optional camera enumeration index (e.g. an existing virtual-camera provider):
dotnet validation/macos-capture/bin/Release/net10.0/MacOSCaptureValidation.dll --capture camera 0
```

The default checks never request permission. They check NV12 stride copying, backing-memory ownership,
range/matrix metadata, HDR/BT.2020 rejection, endpoint metadata and cancellation before startup.
Explicit capture tests also refuse to request permission; they require prior authorization, receive frames
without saving images, and stop/reopen the source twice. CLI camera tests may require an active platform
run loop and a correctly provisioned application identity; a granted status alone is not capture evidence.

Development checks on 2026-12-14, macOS 27.2 ARM64, Xcode 27.2 and .NET 10.0.405:

- Native and C# builds passed with zero warnings/errors.
- Synthetic pixel and metadata/cancellation checks passed.
- Authorized display capture passed two three-second runs: 39 and 43 frames at 2560×1440;
  cancellation returned at about 3.0 seconds; no images were saved.
- An authorized external software-camera source produced 77 frames at 1280×720 in an initial three-second run,
  followed by 81 and 88 frames in two stop/reopen runs of approximately three seconds each
  with the normal backend, without saving images. A built-in wide-angle camera reported
  `isSuspended=true` and produced no frames; it now fails startup promptly with a suspended-camera
  error. Those attempts do not verify physical camera capture. Signed Avalonia application
  validation is a separate integration step.
- Window-specific capture, device removal and Intel Macs were not runtime-verified in this backend check.
