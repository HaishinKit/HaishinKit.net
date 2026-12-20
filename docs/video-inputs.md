# Shared video inputs

`MediaDeviceSession.Camera(receive, width, height, frameRate)` requests a capture mode. On Windows, Media Foundation tries native modes in order of closest dimensions and then closest frame rate. If the requested mode cannot be used, the SDK can select another mode or use the reader default. On all platforms, use the actual frame dimensions delivered to the callback.

`MediaDeviceSession.Screen(receive, width, height, frameRate)` requests an even output size. On Linux, the SDK scales X11 and Wayland captures to fit, centering the image on black when aspect ratios differ. This also applies to `VideoInputTrack` and `DeviceVideoSource`, whose default request is 1280×720. `MediaDeviceSession.Screen(receive, frameRate)` now requests 1280×720 on all three platforms.

Use `MediaDeviceSession.ScreenAtSourceSize(receive, frameRate)` to choose source dimensions. Migrate Linux callers that previously omitted width and height to this method to keep variable-sized frames. All three platforms follow size changes within the same session. Use each frame’s own dimensions. Linux crops odd edges. Windows and macOS fit the source within 8192 pixels per side and round down to even dimensions. The Windows desktop source rebuilds its monitor layout when the layout changes. Both macOS bridges need rebuilding. ScreenCaptureKit may deliver frames at the previous size while applying an update.

To bound source-sized frames on every OS, pass `maxDimension` alongside the frame rate.
The SDK scales down proportionally to even dimensions only when either edge exceeds this
limit (even, 2–8192). This bounds the frames delivered to the receiver. Native capture
buffers can still be larger. An 8192 limit also accommodates the Vulkan compositor.

To keep a camera mode request and follow only screen dimensions, pass a session factory to `VideoInputTrack`.

```csharp
using var track = new VideoInputTrack(width, height, fps, (kind, receive) =>
    kind == MediaDeviceKind.Screen
        ? MediaDeviceSession.ScreenAtSourceSize(receive, fps, maxDimension: 8192)
        : MediaDeviceSession.Camera(receive, width, height, fps));
```

## Managed display and window tracks

Use `MediaDevice.ScreenTarget` to group screen choices. `MediaDevices.GetScreenTargets`
combines the choices present in the discovery snapshot. Permission, device removal or
a portal refusal can still prevent opening one.

```csharp
var screens = await MediaDevices.ListScreensAsync();
var targets = MediaDevices.GetScreenTargets(screens);
if (targets.HasFlag(ScreenTargetKind.Display))
    foreach (var display in screens.Where(d => d.ScreenTarget == ScreenTargetKind.Display))
        Console.WriteLine(display.Name);
```

| Choice | Sources |
| --- | --- |
| `Desktop` | All monitors on Windows and macOS, or the X11 root desktop |
| `Display` | A Windows monitor, X11 RandR logical monitor or macOS display |
| `Window` | An application window on Windows, X11 with XComposite, or macOS with permission |
| `Picker` | A screen or window chosen in the Wayland portal or macOS system picker |
| `MultipleDisplayPicker` | A request for multiple monitors through a compatible Wayland portal |

Use `MediaDevices.CanRefreshScreens` to show a refresh action. If starting
from `ListDevices()`, run an additional scan when `HasDeferredScreenDiscovery`
is true to include optional sources without delaying startup.

```csharp
var result = await MediaDevices.RefreshScreensAsync(screens);
if (result.Screens != null) screens = result.Screens;
```

A null list means discovery failed. Keep the current devices and captures.
An empty list means no choices remain. For a partial refresh, `FailedTargets`
identifies the groups that could not be refreshed. Their previous choices are
already included in the returned list. On X11 the SDK probes RandR and XComposite
independently. Pass previously bound but currently absent windows as the optional
`unlistedWindows` argument to preserve their identity only when rediscovered.

The synchronous `TryRefreshScreens()` omits deferred choices. Initial discovery
with `ListScreensAsync()` is best effort and omits failed optional groups.
Rebuild `libhkmaccapture.dylib` on macOS for strict refresh and the combined
desktop. The desktop uses active displays in their global layout, with black
padding for gaps. It follows changes to the display arrangement. The system
picker remains a separate single-source option.

For X11 displays, install `libxcb-randr0-dev` on Debian-based systems and rebuild
`Mixer/Devices/Desktop/native`. The X server must provide RandR 1.5. The SDK keeps
the desktop choice if monitor discovery is unavailable. To list just X11 displays
on Linux use `await DesktopCapture.TryListX11DisplaysAsync()`. A failed or timed-out RandR query returns
`null` so a refresh can retain the previous display choices. The combined `ListScreensAsync`
omits unavailable optional sources.

Pass the original device object to the mixer's owner thread. Refresh choices when
the display layout changes. Monitor handles can change after reconnection, and a
window ID alone cannot restore a selection. Complete any permission setup first.
Opening waits up to eight seconds for initial media. Keep this work off the UI thread,
especially when an OS picker needs user input.

```csharp
using HaishinKit.Mixer;
using HaishinKit.Mixer.Devices;

// selectedScreen is the display or window chosen by the host.
using var inputs = new ManagedMediaMixer(1280, 720);
inputs.AttachScreen(0, selectedScreen, width: 1280, height: 720, frameRate: 30);
inputs.StartRunning();
// Drive inputs.Mixer from the render loop.
inputs.StopRunning();
```

`AttachScreen` defaults to 1280×720 at 30 fps. Each dimension must be even and
between 2 and 8192. Use `AttachScreenAtSourceSize(0, selectedScreen)` for the
source size rules above. Placement, opacity and z-order work as for `AttachCamera`.
Using the same video track replaces its input. A failed open preserves the previous
input. Pass `null` to detach, or stop and restart to reuse the configuration.
The host can supply a fresh screen session per open through `sessionFactory`.

## Shared video tracks

`VideoInputTrack` owns a camera session, a screen session and the latest independently owned frame. Switching stops and joins the previous capture before opening the next and clears its last frame. Use `Read(null)` to stop; dispose the track to release both sessions. Control calls are serialized by the consumer, outside capture callbacks. A custom session factory must return independent owned sessions, and can use `MediaDeviceSession.Video` to integrate a host renderer that honors cancellation.

`VideoInputPool` snapshots selected device membership, shares a track among duplicate layers and releases removed inputs or inputs promoted to primary before the primary opens. Select first, then call `TryRead` on selected additional devices. A failed input remains failed until selection removal or `Reconnect`; a healthy screen device with identifier `portal` is also reopened by reconnect so its picker can run again. Failures return once through `error`; cleanup errors are aggregated with the original failure. Clear/dispose attempts every input even if cleanup fails.

The pool does not own primary capture, scene placement, aspect fit, Android layer selection, UI errors or product configuration. Physical captures require OS permission. The `validation/video-inputs` harness uses synthetic session renderers only and checks switching, single capture ownership, duplicate sharing, caller-array mutation, primary exclusion, portal reconnect, failure caching/retry and cleanup failures.

## Capture validation

The following tests use synthetic frames and a mock Media Foundation reader. The screen-session test also lists available sources without starting capture.

```sh
dotnet run --project validation/screen-session -c Release
dotnet run --project validation/managed-inputs -c Release
dotnet run --project validation/video-inputs -c Release
dotnet run --project validation/windows-camera -c Release
dotnet run --project validation/linux-desktop -c Release -- --frames
```

To check an actual resize, run `dotnet run --project validation/screen-session -c Release -- --window` on Windows (also try `--window-low-fps`) or `bash validation/macos-capture/run.sh --window` on macOS with existing Screen Recording permission. These opt-in tests create synthetic windows, resize and restore the selected window, check source and fixed sizes, and save no images.

On Windows, `dotnet run --project validation/windows-camera -c Release -- --device 0 1280 720 30` opens camera index 0, reports the delivered dimensions and observed rate over 30 intervals, then releases it. The measured rate includes processing time. No images are saved. On Linux X11 or macOS with the updated screen bridge installed and screen access granted, `dotnet run --project validation/screen-session -c Release -- --desktop` checks for a 320×180 NV12 frame. On macOS this also opens the combined desktop at source size.

On a desktop with existing screen capture permission, use `dotnet run --project validation/screen-session -c Release -- --display` to open the first individual display and validate a 320×180 NV12 frame. No image is saved.
