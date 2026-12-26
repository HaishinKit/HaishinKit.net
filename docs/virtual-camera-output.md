# Host-owned virtual cameras through one SDK output API

`HaishinKit.Mixer.Outputs.VirtualCameraOutput` accepts NV12 mixer frames
through the same contract on Linux, macOS and Windows. The application still owns the
camera product: identity, display name, installed extension/Media Source DLL,
signing, registration, approval UI and activation policy.

| Responsibility | Owner |
| --- | --- |
| Latest-frame copy, bounded queue, worker, maximum rate, drops, errors, asynchronous stop | SDK `VirtualCameraOutput` |
| Native ABI handle open/write/close, exclusive producer lease | SDK `NativeVirtualCameraConnector` with host callbacks |
| Linux v4l2loopback discovery, exact NV12 negotiation and nonblocking writes | SDK `V4L2VirtualCameraConnector` |
| Windows local named-pipe NV12 transport, ACL, aspect fit, consumer reconnect, repeated frames | SDK `WindowsPipeVirtualCameraConnector` |
| Product-specific CMIO bridge/extension IDs, Windows CLSID/DLL activation, registration and UI | Host application |

The SDK does not install/register a system camera. The native connector adapts
the product's own bridge; this is deliberately not a Studio-specific CMIO API
or a universal protocol for third-party virtual-camera drivers.

```csharp
var format = new VirtualCameraVideoFormat(mixerWidth, mixerHeight, frameRate: 30);
await using var output = new VirtualCameraOutput(format, connector);
await output.Ready; // faults if opening fails
output.Write(nv12); // copies immediately, or drops when the queue is contended
// Completion/LastError report worker lifetime and permanent failures.
```

Alternatively `VirtualCameraOutput.Start(mixer, connector)` registers itself as
an `IFormattedMediaMixerOutput` and unregisters on disposal. Audio is ignored.
Input is tightly packed limited-range BT.601 NV12 with even dimensions, at most
4096 per side and at most 3840*2160 pixels. Frame rate limits are 1–60 fps.
Studio uses the canvas dimensions on Linux and keeps 720p/30fps on Windows and macOS.

Each accepted write copies the input into a pending buffer. The worker swaps
that buffer with its own when it picks up a new frame. It can repeat the
current frame while the mixer replaces the pending one. A blocked consumer
does not hold the mixer's thread. Statistics count written and dropped
frames, including drops caused by backend backpressure.
Backends consume worker-owned memory synchronously and must not retain it.
`IsConnected` means the backend is open, not proof that another application is
reading its frames. `Ready` completes after open, faults on open failure, and is
cancelled if stopped before opening. `Completion` completes after teardown;
permanent open/write/close failures are retained in `LastError` and subsequent
direct writes fail. When registered with the mixer, a failed camera skips its
callbacks so other mixer outputs continue.

`Dispose` detaches the output and signals cancellation without joining the worker.
`DisposeAsync` waits for the worker to close the connection and for the SDK to
release its wait handles, even after another caller requested the stop. If a
connector's cancellation callback throws, the caller that requested cancellation
receives an `AggregateException`. Cleanup still runs, and `DisposeAsync` reports
the exception after cleanup. A separate close failure remains in `LastError`.
Do not synchronously wait for `DisposeAsync` from the same output's cancellation
or native callbacks. Shutdown needs those callbacks to return before it can finish.

## macOS native bridge

```csharp
var connector = new NativeVirtualCameraConnector(
    format => OpenProductCamera(format.Width, format.Height),
    (handle, ownedBytes) => WriteProductFrame(handle, ownedBytes),
    handle => CloseProductCamera(handle), sharedProducerLease);
```

The host open callback returns a nonzero native handle or throws. Write returns
0 for accepted, positive for backpressure, negative for failure. Reuse a connector
or pass the same `SemaphoreSlim` to serialize rapid OFF/ON of one product endpoint.
The SDK releases that lease only after native close. Opening while waiting for
an old producer can be cancelled without touching the endpoint. Studio retains
its product-specific Swift CMIO/IOSurface bridge and OS-extension installer;
the SDK owns managed transfer, queueing and connection lifetime.

## Windows pipe Media Source

`WindowsPipeVirtualCameraConnector` is available in `net10.0-windows`. Supply a
local pipe name, the Media Source's fixed output size, and optionally a callback
that activates the application's registered source and returns an `IDisposable`
activation lease. The SDK creates the pipe before invoking activation, and closes
both on its worker. Studio's DLL/CLSID and Windows 11 x64 requirement stay in
Studio. A missing registration is reported through the same SDK error contract.

The byte stream remains raw NV12 with no new header. It scales source frames to
the configured output size with black bars, repeats the most recent frame, and
accepts a new reader after disconnect. Pipe ACLs retain the existing Studio
policy: current user full control, LocalService/System read, network SID denied.
Use a shared producer lease across successive connector instances for one pipe.

## Linux V4L2 loopback

Use `V4L2VirtualCameraConnector.ListDevices()` or filter `MediaDevices.ListDevices()`
for `MediaDeviceKind.VirtualCamera`. The [Linux mixer example](linux-media.md#virtual-camera)
uses the portable SDK and the `hkv4l2` bridge. Supply a writable v4l2loopback node.
The worker checks the driver and rejects resized, padded or non-NV12 formats.
No frame is repeated. EAGAIN and EINTR count as drops. A short write or a
permanent error ends the worker and sets `LastError`. After a failure create
a new output. Reuse the connector or pass a shared `SemaphoreSlim(1, 1)`
when switching outputs so that the next open waits for the previous close.

Existing `HaishinKit.Mixer.Devices.VirtualCamera.Start(mixer, device)` callers
use the same V4L2 connection with synchronous nonblocking writes, immediate
counters and the native limit of 8192 pixels per side. This preserves the
original API for consumers that need the result before `MixVideo` returns.

## Validation

```sh
dotnet run --project validation/virtual-camera-output/VirtualCameraOutputValidation.csproj
# On Linux with a C++ compiler and Linux headers, using a fake loopback device
dotnet run --project validation/linux-virtual-camera/LinuxVirtualCameraValidation.csproj
# On Windows without registration or driver activation
dotnet run --project validation/windows-virtual-camera-output/WindowsVirtualCameraOutputValidation.csproj
```

The Linux validation links the production native bridge to simulated system
calls, without touching a device. It checks both delivery modes, backpressure,
format rejection, write failure, cancellation and restart. On other hosts it
only tests invalid identifiers and the unsupported-platform error.

The common validation covers copied input ownership, a deliberately blocked
consumer, replacement/drops, frame-rate limit, continuous output, asynchronous
open/write failure, exclusive restart lease, pending-open cancellation,
throwing cancellation and close callbacks, and concurrent disposal.
Studio's macOS queue test exercises its actual native ABI,
renderer, IOSurface and 1800-frame memory check through the shared SDK output;
no system camera is registered and no physical input is opened. Studio's
Windows `--virtual-camera-probe` keeps its actual Media Source sample test and
now waits for SDK readiness and teardown. Windows pipe/native runtime tests need
a Windows machine; cross-compilation alone is not runtime verification.
