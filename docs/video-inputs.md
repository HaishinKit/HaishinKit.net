# Shared video inputs

`MediaDeviceSession.Camera(receive, width, height, frameRate)` requests a capture mode. On Windows, Media Foundation tries native modes in order of closest dimensions and then closest frame rate. If the requested mode cannot be used, the SDK can select another mode or use the reader default. On all platforms, use the actual frame dimensions delivered to the callback.

`MediaDeviceSession.Screen(receive, width, height, frameRate)` requests an even output size. On Linux, the SDK scales X11 and Wayland captures to fit, centering the image on black when aspect ratios differ. This also applies to `VideoInputTrack` and `DeviceVideoSource`, whose default request is 1280×720. `MediaDeviceSession.Screen(receive, frameRate)` now requests 1280×720 on all three platforms.

Use `MediaDeviceSession.ScreenAtSourceSize(receive, frameRate)` to choose source dimensions. Migrate Linux callers that previously omitted width and height to this method to keep variable-sized frames. All three platforms follow size changes within the same session. Use each frame’s own dimensions. Linux crops odd edges. Windows and macOS fit the source within 8192 pixels per side and round down to even dimensions. The Windows desktop source rebuilds its monitor layout when the layout changes. Both macOS bridges need rebuilding. ScreenCaptureKit may deliver frames at the previous size while applying an update.

Screen callbacks receive independently owned NV12 frames. With the Linux
screen portal or the macOS picker, several updates can arrive between
deliveries. The capture worker can overwrite a pending frame until it hands
that frame to the callback. If updates stop, the next eligible poll delivers
the last pending frame once.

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

## Camera frame timeouts

Built-in cameras wait up to 10 seconds for the first frame after setup and
5 seconds for the next frame after a receiver returns. A frame read at or
after the deadline is discarded even if the timer has yet to run. Identical
images count as new frames. A static display or window can remain idle after
its first frame. Host renderers passed to `MediaDeviceSession.Video` control
their own delivery schedule.

An expired wait faults the session's `Completion` with `TimeoutException`.
If a stop has already been requested when the pending read returns, the
session discards the result and completes normally.
On Windows the SDK asks Media Foundation to shut down the source to interrupt
a pending read. Native shutdown and resource release can take additional
time. The managed mixer's separate eight-second startup wait still applies
when attaching a device.

`VideoInputTrack.Read` propagates the error on the next read. In a
`VideoInputPool`, `TryRead` returns false with the error on the first
failure. Call `RetryFailed(device)` to allow the next read to reopen the
camera. See [session failures](media-device-diagnostics.md#session-failures)
for switching and cancellation.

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

A null list means all queries failed. Keep the current devices and captures.
For a partial refresh, `FailedTargets` identifies the groups that could not be
refreshed. Their previous choices are already included in the returned list.
A successful empty group clears its previous choices. Check [refresh diagnostics](media-device-diagnostics.md#screen-and-window-refresh)
for the backend and reason. Windows and X11 refresh displays and windows
independently. macOS groups the desktop, displays and windows together, with a
separate system picker. On X11, pass bound but absent windows as the optional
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
The managed mixer waits up to eight seconds for initial media when opening a
track, including picker interaction. Keep this work off the UI thread. Use a
screen session directly when the user needs more time to select a source.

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

## First screen frame

For the capture paths listed below, `MediaDeviceSession.Screen` and
`ScreenAtSourceSize` allow ten seconds for the first frame. The session's
`Completion` faults with `TimeoutException` if the source stays silent.
After the first frame a static screen can remain idle indefinitely.
The managed mixer's opening limit is separate.

- Windows Graphics Capture starts the wait with the first capture session.
  All monitors must contribute to the first image before the deadline.
  Resizing a window, retrying its capture or rebuilding the desktop layout
  does not extend the wait. The check includes GPU readback and ends before
  NV12 conversion.
- Direct macOS capture starts the wait when capture starts. Both Windows
  and direct macOS capture discard a first frame returned at or after the
  deadline. A stop requested during the read completes the session normally.
  For the [combined macOS desktop](macos-capture.md), rebuild `libhkmaccapture.dylib`
  to keep the same deadline across repeated layout changes.
- X11 desktop and monitor capture start the wait after connecting to the display.
- For XComposite windows the wait starts when the SDK launches the window
  reader. It includes connecting to X11 and validating the selected window.
  The first native frame ends the wait before conversion and delivery to
  the receiver. The existing `libhkx11.so` works without a rebuild.
- For the macOS picker and Wayland portal, selection time is excluded.
  The wait starts when ScreenCaptureKit confirms startup or PipeWire accepts
  all requested stream connections. Rebuild `libhkscreenmac.dylib` or
  `libhkscreen.so` to enable this check. Older picker bridges still work,
  but cannot signal when the wait should start.

A stalled XComposite call can outlive the timeout or cancellation. The session
stops forwarding frames and waits for any active receiver to return. Each
pending native call occupies one of eight window reader slots until it exits.
Other capture paths check elapsed time on the capture worker, so a blocking
native call can delay the error.

Run `dotnet run -c Release --project validation/screen-session -- --wgc-deadline`
to test Windows frame deadlines, resizing and cancellation with synthetic
frames and a test clock on any desktop platform.
Run `dotnet run -c Release --project validation/linux-desktop -- --frames`
on the portable target to exercise XComposite startup, cancellation and
late callbacks with synthetic frames and a test clock.

## Shared video tracks

`VideoInputTrack` owns a camera session, a screen session and the latest independently owned frame.
Changing a display label or window title keeps the current capture and its latest frame.
Switching to a different target stops the old capture and clears its frame before opening
the new one. If a cancellation callback throws during a switch or stop, `Read`
clears the selection and frame before reporting the error. Reading the same device
again starts a fresh capture. Use `Read(null)` to stop and dispose the track to release both sessions.
Serialize control calls outside capture callbacks. A custom session factory must return
independent owned sessions and can use `MediaDeviceSession.Video` for a renderer that
honors cancellation.

`VideoInputTrack` and `VideoInputPool` match a capture by device kind and case-sensitive
ID. The public `MediaDevice` record still includes `Name` in value equality.
For Windows, X11 and macOS windows, keep the original objects returned by discovery.
Sharing across refreshes requires the same registered window and owning process.
A copy made with `with` lacks that registration. An unavailable X11 window also
stays separate from a live capture. Discard a selection when its target disappears.
IDs alone cannot safely restore a window. On macOS, rebuild
[`libhkmaccapture.dylib`](macos-capture.md) to supply the owning process ID.

`VideoInputPool.Select` snapshots membership, shares one capture across duplicate
layers and releases removed inputs and inputs promoted to primary. For layers that
refer to the primary device, reuse the primary frame even if their labels differ.
Call `TryRead` only for selected additional inputs. A failed capture reports its
error once and stays failed across label changes. Use `RetryFailed` or `Reconnect`
to retry, or remove the device from the selection before adding it again.
`Reconnect` also reopens a healthy `portal` or `portal:multiple` picker.
Cleanup errors are aggregated with the original failure. Clearing or disposing the
pool attempts to release every input even if cleanup fails.

The pool does not own primary capture, scene placement, aspect fit, Android layer selection, UI errors or product configuration. Physical captures require OS permission.
The `validation/video-inputs` harness uses synthetic sessions to check label changes,
window identity, switching, single capture ownership, duplicate sharing, caller-array
mutation, primary exclusion, portal reconnect, failure caching, retry and cleanup failures.

## Capture validation

The following tests use synthetic frames and a mock Media Foundation reader. The screen-session test also lists available sources without starting capture.

```sh
dotnet run --project validation/screen-session -c Release
dotnet run --project validation/managed-inputs -c Release
dotnet run --project validation/video-inputs -c Release
dotnet run --project validation/windows-camera -c Release
dotnet run --project validation/linux-desktop -c Release -- --frames
```

Test delayed selection, refusal, missing frames, idle screens and restart
without opening a real picker. Use a temporary directory for the stub.

```sh
stub=$(mktemp -d)
dotnet build validation/linux-desktop -c Release
test_dll=validation/linux-desktop/bin/Release/net10.0/LinuxDesktop.dll
if [ "$(uname)" = Darwin ]; then
  xcrun clang -dynamiclib validation/linux-desktop/portal-stub.c -o "$stub/libpicker.dylib"
  dotnet "$test_dll" --picker-stub "$stub/libpicker.dylib"
else
  cc -fPIC -shared validation/linux-desktop/portal-stub.c -o "$stub/libhkscreen.so"
  LD_LIBRARY_PATH="$stub" dotnet "$test_dll" --picker-stub "$stub/libhkscreen.so"
fi
```

To check an actual resize, run `dotnet run --project validation/screen-session -c Release -- --window` on Windows (also try `--window-low-fps`) or `bash validation/macos-capture/run.sh --window` on macOS with existing Screen Recording permission. These opt-in tests create synthetic windows, resize and restore the selected window, check source and fixed sizes, and save no images.

On Windows, `dotnet run --project validation/windows-camera -c Release -- --device 0 1280 720 30` opens camera index 0, reports the delivered dimensions and observed rate over 30 intervals, then releases it. The measured rate includes processing time. No images are saved. On Linux X11 or macOS with the updated screen bridge installed and screen access granted, `dotnet run --project validation/screen-session -c Release -- --desktop` checks for a 320×180 NV12 frame. On macOS this also opens the combined desktop at source size.

On a desktop with existing screen capture permission, use `dotnet run --project validation/screen-session -c Release -- --display` to open the first individual display and validate a 320×180 NV12 frame. No image is saved.
