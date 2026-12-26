# Media device discovery and diagnostics

## Cameras, microphones and speakers

Use `MediaDevices.DiscoverEndpoints()` on a worker thread (MTA on Windows).
The scan reads endpoint metadata without requesting consent, starting capture
or playing audio. It returns a fresh snapshot and keeps choices from other
providers when one fails.

```csharp
using HaishinKit.Mixer.Devices;

var scan = await Task.Run(MediaDevices.DiscoverEndpoints);
var microphones = scan.Devices.Where(d => d.Kind == MediaDeviceKind.Microphone);
var defaultOutput = MediaDevices.GetDefaultSpeaker(scan.Devices);
Console.WriteLine(scan.GetStatus(MediaDeviceKind.Microphone));
foreach (var problem in scan.Diagnostics)
    Console.WriteLine($"{problem.Kind} ({problem.Backend}) {problem.Reason}");
```

Pass the returned `MediaDevice` to the corresponding session. IDs have the same
prefixes and scope as in `ListDevices()`. `GetDefaultSpeaker` uses only the
supplied list. Windows always offers a system output. On macOS and Linux
the list must contain a speaker for that platform. Linux prefers PipeWire
over PulseAudio. The backend resolves the choice when playback starts.
Observe `MediaDeviceSession.Completion` for startup failures and later disconnections.

| `GetStatus(kind)` | Choices | Diagnostics for that kind |
| --- | --- | --- |
| `Found` | One or more | None |
| `Empty` | None | None |
| `Partial` | One or more | One or more |
| `Unavailable` | None | One or more |

Use `Reason` for application decisions. `Message` and `Error` may contain local
paths or device identifiers. An empty list can mean that the OS hid devices.
A listed choice can still require permission. Only an explicit refusal or
restriction yields `AccessDenied`. Missing or incompatible native modules and
exports yield `LibraryMissing`. Other reasons include `TimedOut`, `Unsupported`
and `EnumerationFailed` when a provider supplies no more specific cause.

## Provider behavior

- **Windows** uses the `net10.0-windows` build. `ListDevices()` lists synchronous
  screens first, then uses the same endpoint scan as `DiscoverEndpoints()`.
  Each call takes a fresh snapshot. Media Foundation scans cameras and microphones
  separately after shared startup. WASAPI scans active render endpoints even if
  Media Foundation fails to start. An unreadable ID skips only that device.
  A missing or unreadable display name falls back to the unprefixed ID.
  `DiscoverEndpoints()` reports explicit read errors, including failed name
  lookups. An absent or blank name alone produces no diagnostic.
- **Linux** scans `/dev/videoN` once per call. `MediaDevices.ListDevices()`
  probes capture first, then loopback output, each in ordinal path order.
  If one probe export is missing, the other direction and audio remain available.
  `MediaDevices.DiscoverEndpoints()` skips loopback probes and reports camera
  failures such as `ETIMEDOUT` (`TimedOut`) per node. Unsupported nodes are skipped.
  The bridge is loaded only if a matching node exists. Both methods prefix
  camera IDs with `v4l2:`. Virtual cameras and the standalone `V4L2Camera.ListDevices()`
  use raw paths.

  Both methods prefer PipeWire for each audio direction. If
  PipeWire lists only microphones, the SDK asks PulseAudio only for speakers,
  and vice versa. A failure in one direction preserves choices already found
  and still allows the other direction to be scanned. `DiscoverEndpoints()`
  reports provider failures even when fallback succeeds. A generic service
  failure cannot establish a permission denial.
- **macOS** uses AVFoundation for cameras and CoreAudio for microphones and
  speakers. `ListDevices()` checks the system picker, queries cameras and
  direct screen choices together, then lists audio devices. Each query runs
  once and a failed query leaves the other choices available. For example,
  a CoreAudio error leaves the picker, cameras, displays and windows intact.
  `DiscoverEndpoints()` skips screens with the current
  [capture bridge](macos-capture.md). Older bridges supply a combined list
  that the SDK filters.
  The scan checks for the string release function before calling either camera list.
  Camera and microphone checks report denied or restricted access even when
  listing devices fails, provided the bridge can load. A missing bridge produces
  one diagnostic per affected kind. Undetermined access leaves the decision until startup.

  When speakers are listed, `DiscoverEndpoints()` also checks the current
  [CoreAudio default output](macos-audio-io.md). A failed lookup or an unknown
  UID yields a `Speaker` diagnostic with `EnumerationFailed`. A missing default
  lookup export yields `LibraryMissing`. In either case the speaker status is
  `Partial`, individual speakers remain selectable and microphone diagnostics
  are unaffected. Default playback repeats the lookup and fails if the output
  is still unavailable.

## Session failures

Discovery describes one scan. A device can stop delivering media after it
opens. Save `Completion` after `SwitchAsync` to observe that particular worker
even after a later switch. A requested stop normally completes successfully.
Switch or dispose outside the device callbacks.

```csharp
await session.SwitchAsync(device);
Task worker = session.Completion;
// A control task can call SwitchAsync(null) or select another device.
await worker; // Propagates the original capture or playback error.
```

If a callback registered on the session's cancellation token throws,
`SwitchAsync` and `DisposeAsync` wait for the worker to exit before reporting
the callback failure as an `AggregateException`. The saved `Completion` still
reports the worker's own result. A failed switch leaves the session stopped
and available for retry. Disposal remains final.

| Consumer | Where to observe a failure |
| --- | --- |
| [Camera track](video-inputs.md#camera-frame-timeouts) | `VideoInputTrack.Read` propagates a worker fault, including a frame timeout. |
| Managed mixer | The next pull from the failed input throws. Replace that input without stopping the other tracks. |
| [Microphone track](audio-monitor-microphones.md#device-failures) | Check `LastError` for the cause when `Read` returns false. |
| [Speaker monitor](audio-monitor-microphones.md#device-failures) | Check `LastError` while the output is selected or await its saved `Completion`. |

## Screen and window refresh

Start with `ListScreensAsync()`. To update the list without requesting access or
opening a picker, pass the listed devices back to `RefreshScreensAsync`.

```csharp
var screens = await MediaDevices.ListScreensAsync();
// On refresh
var result = await MediaDevices.RefreshScreensAsync(screens);
if (result.Screens != null) screens = result.Screens;
foreach (var problem in result.Diagnostics)
    Console.WriteLine($"{problem.Targets} ({problem.Backend}) {problem.Reason}");
```

A successful query replaces its group, including when it returns no devices.
During a partial refresh, the SDK retains the original objects for groups in
`FailedTargets`. If every query fails, `Screens` is null and the caller keeps
the previous list. Each diagnostic identifies the affected `ScreenTargetKind`
flags and uses the same `MediaDeviceFailure` categories as endpoint discovery.
Use the flags and reason for application decisions. A failed window scan can
occur on several platforms.

| Platform | Independent queries and failure scope |
| --- | --- |
| Windows | Windows Graphics Capture must be available for all direct targets. Once available, display and window scans fail independently. The desktop choice remains available. |
| Linux, X11 | The root desktop, RandR displays and XComposite windows are independent. The two optional scans run concurrently. A timeout affects only its own group. |
| Linux, Wayland | A single bridge check covers the portal and optional multiple-display picker. Opening the portal happens later. |
| macOS | The system picker and direct capture use separate bridges. Direct capture returns the desktop, displays and windows in a single query. A failure covers all three groups. |

Rebuild `libhkx11.so` from [the XComposite bridge](../Mixer/Devices/Desktop/X11Window/native)
to detect connection loss and failed requests during window discovery. Older builds can return an
empty or incomplete list as a successful query. RandR failures include the
native error message when available.

macOS lists windows only when Screen Recording access is already granted. An
empty window list cannot distinguish hidden windows from a lack of permission.
A missing capture bridge, list export or string release function yields
`LibraryMissing`. A null list from the combined native query yields
`EnumerationFailed` because this bridge reports no finer cause.

The synchronous `TryRefreshScreens()` omits deferred X11 groups and provides no
diagnostics. `MediaDevices.ListDevices()` includes synchronous screen choices
and Linux virtual camera outputs. See [screen discovery](video-inputs.md) for
window identity and [virtual camera outputs](virtual-camera-output.md) for
output connectors.

## Local validation

```sh
dotnet run --project validation/media-devices -c Release
dotnet run --project validation/media-devices -c Release -- --unavailable
dotnet run --project validation/screen-session -c Release
```

The first command checks synthetic outcomes, local enumeration and invalid
session IDs. The synthetic V4L2 checks run on any host and cover path filtering,
ordering, card names, per-node errors and missing capture or output exports.
Append `-- --endpoints` to stop after endpoint discovery. The
second command blocks native imports in a separate process. The third checks
independent and combined refresh failures, empty scans, cancellation and screen
session handling. Run on each target OS with the corresponding native modules.
The [macOS bridge fixtures](native-bridges.md) also cover missing screen exports.
These checks do not verify live capture or playback.

### macOS endpoint fixture

Run both public APIs against [simulated bridges](../validation/media-devices/mac_endpoints.c)
with and without the camera-only and default output exports. Each process checks device order, a
failed audio list, malformed capture data, authorization diagnostics and the
number of native scans and releases. The simulated audio open records the target
UID and returns an error before playback. This checks changes to the default,
failed lookups and explicit selection without accessing hardware.
Use a clean build directory without installed HaishinKit bridges.

```sh
dotnet build validation/media-devices -c Release
out="$(mktemp -d)"
mkdir "$out/current" "$out/legacy"
cc -dynamiclib validation/media-devices/mac_endpoints.c -o "$out/current/libhkmaccapture.dylib"
cc -dynamiclib -DLEGACY validation/media-devices/mac_endpoints.c -o "$out/legacy/libhkmaccapture.dylib"
for mode in current legacy; do
  ln -s libhkmaccapture.dylib "$out/$mode/libhkmacaudio.dylib"
  ln -s libhkmaccapture.dylib "$out/$mode/libhkscreenmac.dylib"
  DYLD_LIBRARY_PATH="$out/$mode" dotnet validation/media-devices/bin/Release/net10.0/MediaDevices.dll --mac-stub
done
```

### Windows endpoint fixture

The 64-bit [COM fixture](../validation/media-devices/windows_endpoints.c) runs
both public APIs against the same simulated devices. It checks order, IDs,
labels, diagnostics and cleanup after individual read failures, failed lists
and Media Foundation startup failure. The fixture replaces only the endpoint
imports. On Windows, synchronous screen discovery still uses the host OS.

Run from an x64 Visual Studio developer shell on Windows.

```powershell
cl /std:c11 /LD validation/media-devices/windows_endpoints.c ole32.lib /Fe:windows_endpoints.dll
dotnet run --project validation/media-devices -c Release -- --windows-stub ./windows_endpoints.dll
```

On macOS, build the Windows target and run its DLL with the host runtime.

```sh
out="$(mktemp -d)"
cc -std=c11 -dynamiclib validation/media-devices/windows_endpoints.c -o "$out/endpoints.dylib"
dotnet build validation/media-devices -c Release -p:OS=Windows_NT
dotnet validation/media-devices/bin/Release/net10.0-windows/MediaDevices.dll --windows-stub "$out/endpoints.dylib"
```

### Session checks

Use the following checks for worker failures, cancellation and recovery
without opening a physical camera, microphone or speaker.

```sh
dotnet run --project validation/managed-inputs -c Release
dotnet run --project validation/video-inputs -c Release
dotnet run --project validation/audio-monitor-microphones -c Release
dotnet run --project validation/linux-camera -c Release -- --synthetic
dotnet run --project validation/windows-camera -c Release
```

Run the V4L2 fixture with the portable SDK and the Media Foundation fixture
with the Windows SDK. On macOS, [capture validation](macos-capture.md)
also tests a bridge that produces one frame and then stalls.

With the XCB and XComposite development libraries installed, test the native
window scan without an X server. This covers request errors, a dropped connection
before or after the first window, empty lists and a single window disappearing.

```sh
out="$(mktemp -d)"
c++ -std=c++17 validation/linux-desktop/window_discovery.cpp \
  Mixer/Devices/Desktop/X11Window/native/window.cpp \
  $(pkg-config --cflags --libs xcb xcb-composite) -o "$out/window_discovery"
"$out/window_discovery"
```
