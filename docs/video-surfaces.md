# Video surface lifetime

See [GPU frame ownership](gpu-frame-lifetime.md) for asynchronous handoff and
[GPU video statistics](gpu-video-statistics.md) for measuring transfers and fallback.

Use `MediaMixer.MixVideoSurface` for a synchronous NV12 consumer. Registered mixer outputs receive the frame at the supplied presentation time before the callback runs. Allocate the fallback once at the exact packed size. This example sends to a separate queue that is not registered as an output.

```csharp
using var compositor = new VideoCompositor(VideoCompositorMode.Auto);
var mixer = new MediaMixer(width, height, compositor);
var fallback = new byte[mixer.VideoFrameBytes];

// In the render loop, with a running MediaSendQueue and a TimeSpan timestamp
mixer.MixVideoSurface(layers, fallback, timestamp, (queue, timestamp),
    static (state, frame) => state.queue.Video(state.timestamp, frame.Pixels));
```

Read the result from the callback. On the Vulkan path the fallback array can still contain an earlier frame. `VideoSurface` is a borrowed ref struct. Its storage belongs to the producer and is valid only during the callback. An asynchronous consumer needs its own copy. The send queue makes this copy for NV12. For queued HLG scenes keep source images and alpha masks immutable until the worker has finished composing them.

| Storage | Read access | Synchronization |
| --- | --- | --- |
| `Cpu` | Packed NV12 or P010 in the supplied scratch storage | CPU rendering has finished. |
| `VulkanMapped` | Host-readable packed Vulkan output, without an additional staging copy | The dispatch fence has completed. Reuse waits for callback return. |
| `DxgiTexture` | Opaque NV12 texture on Windows | The Vulkan and D3D11 adapter identities must match. The interop layer uses a keyed mutex. |

`VideoCompositor.ComposeSurface` and `HlgVideoOutput.ComposeSurface` also support direct consumption. `MediaSendQueue.SendHlg` uses the latter on the destination worker when the scene needs packed composition. Auto mode can render the same frame on the CPU after a Vulkan failure. Required Vulkan surfaces an error. The compositor rejects another render while a surface is borrowed, defers disposal and propagates consumer exceptions without replaying the callback.

`HlgVideoOutput` checks the frame dimensions at construction. Its first call to
`Compose` or `ComposeSurface` allocates a reusable packed P010 buffer of
`width × height × 3` bytes. A session that only submits native images directly
avoids this allocation. Consume or copy the array returned by `Compose` before
the next composition on that output. A `ComposeSurface` borrow ends when its
callback returns.

## Choosing a GPU at startup

Use `GpuVideoDevices.Enumerate(out var failure)` to list names and opaque device IDs without
locking the preference. An empty list includes a diagnostic. Revalidate saved IDs on each
launch. Enumeration alone does not establish codec support or device access.

Run the following on a worker before other GPU users start. Pass the saved ID or null for
automatic selection. The call is synchronous. It selects and locks the preference in one
step, releases the selection lock, then opens temporary resources for the NV12 probe.

```csharp
using HaishinKit.Mixer.Graphics;

static GpuVideoCapabilities StartVideo(string? savedId, int width, int height)
{
    var caps = GpuVideoDevices.SelectAndProbe(savedId, width, height, out var diagnostics);
    foreach (var d in diagnostics)
        Console.Error.WriteLine($"{d.Stage} ({d.Reason}) {d.Message}");
    return caps;
}
```

If you own a D3D11 device or need separate startup steps, call
`GpuVideoDevices.TrySelect(savedId, out var failure)` **before** constructing the device.
Check its return value before calling `GpuVideoCapabilities.Probe(width, height, out var diagnostics)`.
On Windows, use `Probe(device, width, height, out var diagnostics)` with your shared device.
The caller keeps ownership. The overloads without diagnostic parameters remain available.

- **Selection** — Null or empty restores automatic selection, including the Linux VA-API environment override. `SelectedId` reports only the explicit preference. An unknown ID or rejected change leaves the previous preference intact. `SelectAndProbe` stops there without probing another GPU. Invalid canvas dimensions also leave the preference unchanged.
- **Initialization** — The first device initialization attempt locks the process preference, even if initialization fails. Repeating the same preference succeeds. A different ID reports `SelectionLocked` and requires a fresh process. A codec or Vulkan compositor can bind first.
- **Diagnostics** — Each call reports its own failures. Branch on `Stage` and `Reason`. `Error` preserves an exception and native error code when supplied. `LibraryMissing` includes missing symbols and incompatible binaries. `AccessDenied` requires a reported permission failure. A driver that rejects a request without details, including some VA-API pool failures, may report only `Unsupported`. `VaapiDevice.LastFailure` remains a process-wide history and can reflect a different worker.
- **Fallback** — Null `Storage` means native handoff is unavailable for this request. Rectangular and masked submissions are checked independently. A failure in either can coexist with usable GPU images. For automatic packed Vulkan composition, `VideoCompositor.FallbackDiagnostic` explains a CPU fallback on that instance. Explicit CPU mode leaves it null. Use `CodecCapabilities` for individual encoder or decoder sessions.

Windows matches D3D11, CUDA (NVENC and NVDEC), Vulkan composition and Vulkan Video by
adapter LUID. Linux uses the VA-API render node for Vulkan, its PCI address for CUDA
and the corresponding CUDA device for EGL. Automatic CUDA selection defaults to device zero.
Rebuild hkvideo_hw, hkvulkanvideo and hkvulkanav1 for explicit selection. A missing
identity or an unsupported codec on that GPU makes the requested backend unavailable.
Automatic composition can still fall back to CPU.

On macOS, Metal and KosmicKrisp use the selected Metal registry ID. The current
libhkvt passes the ID to VideoToolbox as a preference for both encoding and decoding.
The system decides which hardware runs each session. Leave the selection automatic
for a Vulkan driver that does not expose a matching identity.

To validate, run each command in a fresh process with the platform libraries on the loader path.
Use the desired device index in place of 0. The race check requires working automatic and explicit routes.

```sh
dotnet run --project validation/gpu-devices -c Release -- --default
dotnet run --project validation/gpu-devices -c Release -- --select-and-probe 0
dotnet run --project validation/gpu-devices -c Release -- --race
```

Use `--codec-first` on macOS or Windows to check binding through VideoToolbox or NVENC.
On macOS, run `--missing-bridge` without libhkvt. On Linux, `--invalid-node` exercises an
invalid VA-API override inside the test process and requires no GPU.

## Owned GPU images

`GpuVideoFrame` represents one completed, immutable native image. A decoder lends its reference to `GpuVideoDecoderOutput` until return. Call `Retain()` to own a separate reference and dispose every owned reference exactly once. Do not race disposal of one reference with its use. The producer may recycle the underlying storage after the last reference and any pending native work finish.

```csharp
var scratch = new byte[mixer.VideoFrameBytes];
using var decoder = VideoCodec.CreateGpuDecoder(VideoStreamCodec.H264AnnexB,
    (frame, pts, duration) =>
    {
        // Use the same worker for the decoder, mixer and synchronous outputs.
        mixer.MixGpuVideo([new(frame, 0, 0, mixer.Width, mixer.Height)], scratch, pts);
    });
```

Use `new GpuVideoLayer(frame, layer)` to copy placement, opacity, the source alpha plane, corner radius, aspect-fill viewport and color information from a `VideoLayer`. The alpha plane has one byte per source pixel. Keep it immutable through composition. `Format` distinguishes NV12 BT.601, BT.709 and sRGB during HLG conversion. It cannot change NV12 storage to P010 or vice versa.

For equal-size opaque unmasked NV12 BT.601 input, `MediaMixer.MixGpuVideo` passes the image directly to compatible outputs. Multiple host consumers share one readback. For multiple images, automatic mode can use D3D11, VA-API video processing or Metal. Pass a long-lived `VideoCompositor` to the mixer to reuse the Linux processing context. A mixer without an explicit compositor creates a temporary context per Linux composition. Unsupported layouts use the configured host-readable compositor. A callback error is propagated without submitting the same frame twice. Use `MediaSendQueue.VideoGpu` for a separate encoder thread. The queue retains its own reference and drops it on consumption, failure or stop. Equal-size P010 input requires `SendHlg`. An encoder can reject an incompatible device or format before submission. A native error after submission ends that attempt.

For per-input playback, register a `GpuPlaybackDecoderFactory` on a dedicated `VideoCodecRegistry`. Use `GpuPlaybackDecoderFactory.Retain(layer)` to obtain the original image while available. The adapter follows presentation timestamps over the 300 ms playback startup interval plus 40 ms of margin. For a frame duration above 40 ms, it allows 12 frame intervals up to one second to accommodate reordered bursts. For SDR it keeps at most 20 pictures within a default 144 MiB packed-size budget per decoder, always allowing the newest picture. Set `MaximumRetainedBytes` on the factory to adjust that budget. This does not change the audio or presentation clocks. For evenly spaced pictures this allows 20 at 1080p60 and 11 at UHD 30 fps. At UHD 60 fps the default byte budget allows only 12. A larger budget such as 256 MiB can accommodate 20 UHD frames. Actual GPU memory use also includes padding, device pools and external references. It reads pixels on host access or eviction to honor the lifetime of an existing `ScreenFrame`. Use the direct decoder callback above when retaining host-readable frames is unnecessary.

For H.264 and HEVC, the registered adapter checks eligibility before Enhanced
RTMP negotiation and decoder selection. On macOS it checks the decoder and
IOSurface exports and queries VideoToolbox hardware support without starting
Metal. With a retention budget, a hardware decoder that lacks surface exports
can still deliver host frames. On Linux the adapter checks the preferred render
node and the VA-API readback exports. Older bridges can still return host
frames on `renderD128`. Until the render node is bound, driver access and
profile support remain unverified. Registration checks leave device selection
open. An unavailable registration lets the registry try the next decoder.
During RTMP negotiation, probing an automatic VA-API or NVDEC decoder can
still lock the device when initialization starts, even if the driver fails.
Errors when creating a selected registration
still propagate, as do failures of explicitly required hardware decoders.

Automatic H.264, HEVC and AV1 SDR playback starts with Media Foundation DXGI on
Windows or VA-API on Linux. NVDEC is next, followed by Vulkan Video for AV1.
Enhanced RTMP HLG uses the same order for HEVC Main10 and AV1 Main10. On macOS
the first choice is hardware VideoToolbox. When a decoder cannot start, the
registry tries the next candidate and then the standard platform decoder.
The startup replay window holds at most 16 inputs and 16 MiB. After the first
picture the stream stays on that decoder until reset. Registered factories and
explicit selections take precedence. macOS H.264 file playback retains its own
reordering window.

Set `VideoCodecRegistry.SdrMaximumRetainedBytes` to
`GpuPlaybackDecoderFactory.DefaultMaximumRetainedBytes` to retain native frames.
HLG has a separate `HlgMaximumRetainedBytes` budget. Windows hosts can supply
a shared D3D11 device via `SdrPlaybackDevice` and `HlgPlaybackDevice`. Keep the
device alive until playback stops. `Av1MaximumRetainedBytes` and, on Windows,
`Av1PlaybackDevice` override the SDR defaults for AV1 only. With no budget,
automatic SDR playback requests host frames, except that DXGI retains the
latest picture.

To require a backend, use
`CodecCapabilities.CreateHardwareDecoderRegistry(backend, codec, budget)`.
Omitting the budget keeps that backend's defaults, including the 144 MiB
window for explicit DXGI playback. On Windows, use
`CreateDxgiPlaybackRegistry(device, codec)` for shared-device Media Foundation
or `CreateNvdecPlaybackRegistry(device, codec, hlg: false, maximumRetainedBytes: budget)`
for native NVDEC retention. Without a shared device, Windows NVDEC delivers
host frames even when given a budget.

With the default mixer or an Auto SDR compositor, `TryMixAttachedGpuVideo`
can return an opaque, canvas-sized BT.601 NV12 decoder image directly even
when a host layer sits behind it. The mixer still resolves each attached
source once. Keep the fallback buffer separate from all source planes.
Dispose the returned preview after use. An output requiring packed pixels
can still cause a readback.

For a host copy, call `GpuPlaybackDecoderFactory.CopyPixels(layer, destination)` with reusable storage.
The CPU NV12 and HLG compositors and Vulkan layer uploads also borrow playback pixels
for the duration of their work. CPU and Vulkan composition validate every layer, then skip those behind
the last opaque image that covers the canvas at its original size without
a mask or rounded corners. Vulkan also excludes the hidden layers when
selecting a decoder image and arranging uploads. Visible layers may still
require readback or upload.

Each decoder can cache up to 20 evicted readback arrays or 48 MiB, separate from
its native image budget. The built-in playback queue and synchronous
`PlaybackVideoReader` instances can release their references as they advance.
Use one reader per consumer and finish composition before reading the next frame.
With the default `PreviewOnly = false`, you can keep a `ScreenFrame` returned by
`GetVideo()` or delivered to your `VideoDecoderOutput` across reset or disposal.
Reuse of its private readback array waits until the owner is collected. A public
span or pin permanently removes the array from reuse.

During automatic playback, `IStreamPlaybackOutput.OnVideo` borrows the frame
only for the call. Copy the pixels and any alpha plane before returning if you
need them later.

When Media Foundation supplies a host sample, the decoder copies the visible
NV12 or P010 rows into the output buffer while the sample is locked. This skips
row padding and any coded rows outside the AVC display aperture. The decoder
unlocks the sample before invoking the consumer. A custom `VideoDecoderOutput`
receives an independent picture it can retain.

If D3D11 cannot convert a BT.709 or full-range NV12 picture, automatic
playback reads it into a playback buffer and converts it in place. The
built-in queue can reuse that buffer after its last reader releases it.
A failed readback produces limited-range black without another conversion.
Strict DXGI decoding rejects these color modes before delivery.

## Composing and forwarding Main10 HLG

Native HLG playback uses the same 340 ms window and 20-picture limit with a separate default budget of 264 MiB per decoder. This covers 11 UHD P010 pictures at 30 fps or 20 at 1080p60. At UHD 60 fps the byte limit still permits only 11 pictures.
For automatic playback on all three platforms, set `VideoCodecRegistry.HlgMaximumRetainedBytes`.
For an explicit backend, pass `maximumRetainedBytes` alongside `preferGpuFrames: true`
to `CodecCapabilities.CreateHlgDecoderRegistry`. The newest picture always remains
eligible. Driver pools, external references and CPU copies consume additional memory.

On Windows, keep a shared `DxgiVideoDevice` alive until both the receiver and
encoder stop. For DXGI output use `VideoCodec.CreateGpuDecoder(device, VideoStreamCodec.HevcAnnexB, callback, hlg: true)`.
For automatic Enhanced RTMP playback, `HlgPlaybackDevice` supplies this device
to Media Foundation and NVDEC. Vulkan AV1 uses its own buffer path.

```csharp
var registry = new VideoCodecRegistry { HlgPlaybackDevice = device };
await using var input = StreamSessionFactory.CreatePlaybackSession(url,
    videoCodecs: registry, rtmpHlgPlayback: true);
// On the encoder worker, use output.Registry for MediaMixerOutput.
using var output = new HlgVideoOutput(width, height, VideoCompositorMode.Auto, device)
    { PreferGpuFrames = true };
```

For explicit Windows HEVC or AV1 Main10 HLG reception use
`CodecCapabilities.CreateDxgiHlgPlaybackRegistry(device, codec, GpuPlaybackDecoderFactory.DefaultHlgMaximumRetainedBytes)`.
Without a shared device, select `"media-foundation"` through `CreateHlgDecoderRegistry`.
Both require a synchronous D3D11-capable Media Foundation transform with P010 support.
An explicit Media Foundation request never switches to NVDEC. A failed texture export can still
deliver the same picture in host memory. For explicit NVDEC with native pictures use
`CodecCapabilities.CreateNvdecPlaybackRegistry(device, codec, hlg: true, maximumRetainedBytes: budget)`.
It uses [CUDA to copy into DXGI](#nvdec-and-vulkan-av1-playback) when available.
Without a shared D3D11 device, Windows NVDEC delivers host pictures.
Validate on Windows with
`dotnet run --project validation/windows-surfaces -c Release -- --hevc-hlg`.

On Linux or macOS, use `CodecCapabilities.CreateHlgDecoderRegistry(backend, codec, preferGpuFrames: true)` with VA-API (HEVC or AV1) or VideoToolbox (HEVC or AV1). The selected backend remains mandatory. Set `PreferGpuFrames = true` on the matching `HlgVideoOutput` and use `MediaSendQueue.VideoHlg` with `SendHlg`.

The native surface path accepts up to 128 input layers. It validates the entire
scene, then skips layers behind the frontmost opaque image that covers the
canvas at its original size and position, without a mask or rounded corners.
If only a native P010 picture remains, the worker can retain it directly.
In Auto mode, the worker can also composite the remaining layers into native
P010. The 256 MiB per-frame upload budget covers their packed pixels and host
alpha masks. Retained decoder images count only their host masks. The Vulkan
Video encoder has a separate input path.

Use the shared-device constructor on Windows for host layers. With no Vulkan loader, Auto with `enableVulkan: false` keeps native composition and CPU fallback. Unsupported scenes and requests for readback use normal P010 composition. When an encoder requests readback for a native composite, its output uses packed composition for one second before retrying. Unchanged decoder images remain eligible throughout. Output errors after submission are never retried. Preview tone mapping remains separate. Use `SupportsHlgEncoderRoute` for routing and `IGpuVideoEncoder.CanEncode` for compatibility with a specific image.

For queued HLG scenes, inspect
[`HlgVideoOutput.LastGpuCompositionDiagnostic`](gpu-video-statistics.md#why-an-hlg-scene-used-packed-input)
for the composition decision and `MediaSendQueue.LastGpuReadbackDiagnostic`
for a subsequent request from the output.

### HLG configuration changes during playback

After a changed `hvc1` or `av01` header, Enhanced RTMP HLG playback waits for the next
keyframe containing a picture. On a continuous timeline the receiver drains
and releases the old decoder before starting its replacement. If the picture
DTS moves backwards, it discards delayed pictures and restarts buffering.
See [Video configuration changes](rtmp-client.md#video-configuration-changes)
for timestamp wrap and audio handling. Windows automatic and Media Foundation
HEVC playback require Main10 4:2:0. A switch to another codec requires `SequenceEnd`.

To check delayed frames across this change, install the platform HEVC Main10
decoder and Opus and run the local loopback with `--rtmp`. It checks the first
five presentation times (0, 33, 66, 100 and 133 ms) across two HEVC sequences.

- Windows — `dotnet run --project validation/windows-hevc-hlg -c Release -- --rtmp`
- Linux and macOS — `dotnet run --project validation/linux-hevc-hlg -c Release -- --rtmp`

## Finishing video encoding

Keep the borrowed device alive until the encoder has been drained and disposed.
Call `IVideoEncoder.Drain()` on the encoding thread after the last frame and
forward every returned packet, including delayed B-frames, before closing the muxer.
Media Foundation video encoders, VideoToolbox and VA-API return an empty list
on subsequent drains. They reject further input and report `CanEncode` as false
for GPU frames. Start a new encoder to resume. If a Media Foundation drain
fails, dispose the encoder. Retrying cannot recover packets already consumed.

## Checking direct handoff

Call `GpuVideoCapabilities.Probe(width, height)` once on a worker for each canvas and selected device. Windows hosts sharing a D3D11 device should pass it as the first argument and keep it alive. The probe uploads a synthetic NV12 image and tries two overlapping rectangles, then an overlay with both rounded corners and partial alpha. The temporary host image uses 1.5 bytes per pixel (about 12 MiB at 3840×2160). A Linux Vulkan driver check may also read back a test pattern. Keep these startup checks outside the render loop.

- A null `Storage` means the probe could not establish native handoff. If upload succeeds but both composition attempts fail, `MaximumLayers` is 1 and the image can still pass through to compatible outputs.
- `MaximumLayers` is the backend ceiling for compatible scenes. The probe tests two layers. `SupportsMasks` reports whether the masked SDR submission succeeded on this canvas. Neither value establishes P010 support or throughput.
- `SupportsDecoderRoute`, `SupportsEncoderRoute` and `SupportsHlgEncoderRoute` describe native surface compatibility. DMA-BUF supports the default SDR decoder but needs an explicit `vaapi` or `nvenc` encoder selector for these checks. NVDEC uses the platform surface. Vulkan Video uses a separate buffer path.
- Use `CodecCapabilities` to enumerate and probe codec providers, then check `IGpuVideoEncoder.CanEncode` for the actual image. Automatic SDR H.264, HEVC and AV1 decoding is available across all three targets. Native frame retention uses the registry budget above.

Use `GpuVideoCapabilities.CanCompose(width, height, layers)` for SDR or `CanComposeHlg` for a compositor created with `VideoCompositor.CreateHlg()` to check geometry and ownership before submitting layers. In Auto mode, `VideoCompositor.TryComposeGpu` returns an owned frame, or null when the caller needs to use the normal compositor. An encoder can still decline an image on another device. `MediaMixer.MixGpuVideo` handles fallback automatically and counts only outputs that accepted GPU input.

| Target | Direct path | Limits |
| --- | --- | --- |
| Windows | Vulkan DXGI compositor, `DxgiNv12Frame`, Media Foundation H.264/HEVC | Same D3D11 device for encoding. Use `MediaFoundationDxgiEncoderFactory` with the compositor device and the matching `VideoCodec.CreateGpuDecoder` overload. The original encoder constructor defaults to 1280×720. The settings overload accepts other sizes. For reordered SDR output register the device-bound factory and set `MediaMixerEncoding.VideoEncoderIdentifier` to `MediaFoundationDxgiEncoderFactory.FactoryIdentifier`. Set `MaxBFrames` to 1–16 for H.264 Main/High or HEVC on a compatible MFT and transport. HLG requires zero. D3D11 blends up to 128 layers with clipping, opacity and scaling. D3D11 accepts even widths such as 854, rounded corners and per-pixel alpha. Vulkan-to-DXGI pads each packed row internally for any even width. P010 output supports mixed SDR and HLG layers with compatible plane views. Strict DXGI decoding needs limited BT.601 NV12. SDR playback first tries D3D11 compute for BT.709 and full-range pictures, then CPU conversion of the same image. HEVC and explicit Media Foundation AV1 Main10 HLG use DxgiP010Frame. With an updated hkvideo_hw.dll, Windows can use NVENC directly on the compositor device for 1–4 B-frames or Main10 HLG. Each in-flight frame has a private GPU copy. When no compatible HEVC MFT is available, NVDEC can return P010 via host memory for upload to the playback device. This fallback is not zero-copy. Playback and output can use a host MFT if shared device setup fails. |
| Linux | `DmaBufFrame`, VA-API decode, upload and encoder import | Rebuild hkvaapi. Rebuild hkvideo_hw too for device selection. Set `HAISHINKIT_VAAPI_DEVICE` to a render node such as `/dev/dri/renderD129` before startup (default `/dev/dri/renderD128`). See `VaapiDevice.RenderNode`, `EnumerateRenderNodes()` and `LastFailure`. Use `LinuxHardwareVideoEncoderFactory("vaapi").CreateGpu` for mandatory DMA-BUF support. The updated bridge composites up to 128 rectangles in passes of at most 16 inputs on black. A failed batch with more than two inputs is retried with fewer inputs while retaining the last completed image. Earlier VPP bridges allow 16 layers. For even destination rectangles, an odd or fractional source crop triggers GPU scaling before clipping. Global alpha needs both a driver capability and a successful pixel test. NV12 and P010 support one shared DMA-BUF object or independent Y and UV objects. SDR playback can try a VPP copy when direct export fails. P010 VPP requires verified 10-bit precision and opaque P010 rectangles. The updated bridge clips over limited-range black and tests scaling separately before resizing. OpenCL VA sharing or [Vulkan DMA-BUF import](linux-media.md#va-api) adds masks, mixed SDR/HLG layers, scaling and opacity. Check `DmaBufVideoCompositor.SupportsCompute` for the chosen output format. Unsupported scenes use packed composition. Playback probes a synthetic swatch once per resolution and color mode before trusting VPP for BT.709 or full-range conversion. An unsupported conversion or export uses the same picture on the host. Strict GPU decoding still rejects unsupported color or export layouts. |
| macOS | `AppleVideoFrame`, VideoToolbox H.264/HEVC and AV1 decoding, Metal composition | Rebuild libhkvt. SDR playback uses the same decoded picture on the host if IOSurface export or Metal color conversion fails. Metal supports scaling, clipping, opacity, rounded corners and per-pixel alpha for NV12 and mixed SDR/HLG to P010. Older bridges retain rectangular NV12 and unmodified P010 handoff. |

The SDR playback adapter replaces an unreadable GPU image with limited-range NV12 black for that frame. Other inputs and outputs continue. Strict Linux GPU decoders reserve 16 additional pictures. Updated SDR and HLG playback decoders reserve 24, including four slots for downstream consumers. Older playback bridges retain up to 12 of 16 slots. Budget for encoder references as well. At capacity the playback adapter downloads the current picture and retries export on later pictures. Strict GPU decoding reports an unsupported export instead.

## Asynchronous preview without host pixels

Register a `VideoPreviewOutput` only when a view is attached. It retains one
pending GPU reference. A newer picture replaces it. Use a separate instance
per stream. For playback, pass it to `StreamSession.RegisterPlaybackOutput`
instead of a callback that calls `Pixels.ToArray()`. An audio-only output
can remain registered. For a mixer call `mixer.RegisterOutput(preview)` and
feed the existing `MixGpuVideo` or `DeliverGpuVideo` path. An additional CPU
consumer can still request a readback. Unregister before disposal and call
`Clear()` on disconnect after callbacks stop.

On the CPU path, the preview copies borrowed mixer or playback pixels. It can
reuse one matching buffer from a picture replaced before `TryTake`. In callback
mode, `MediaOutputScreenObject` can overwrite its last copy until the first
`GetFrame` for that picture. Both keep the pixels and optional alpha of returned
frames readable across later submissions, `Clear()` and disposal. Taking every
distinct picture still requires an independent copy for each.

```csharp
// Called by the consumer when it has a free display slot.
if (preview.TryTake(out var image, out var packed, out var pts))
{
    using (image)
    {
        if (image is DxgiVideoFrame dx)
        {
            nint handle = slot.Render(dx);
            // Pass handle, slot.Width, slot.Height and slot.AdapterLuid to the host.
        }
        // A packed ScreenFrame is the CPU path. Only mixer delivery has a PTS.
    }
}
```

When a session sends video exclusively to `VideoPreviewOutput`, register
a `GpuPlaybackDecoderFactory` with `PreviewOnly = true` on its private codec
registry to skip readback of presented or expired frames. When the native
pool fills before the playback clock reaches an unseen picture, eviction
can keep a CPU copy within the one-second preview window. At a sequence change,
a successful drain preserves queued, unseen pictures across decoder reset or
disposal. On publisher stop or EOF, `RtmpInput` drains and discards its queue
before decoder disposal to avoid copying pictures it will never show. Audio-only sinks
may remain attached. The decoder still enforces the picture and byte limits
and allows up to one second of presentation jitter. An expired picture is
dropped. Never retain or inspect the underlying `ScreenFrame.Pixels` in this
mode. References acquired through `TryTake` remain valid until disposed.
Leave the option off for general playback and multi-output use.

On Windows, keep a `DxgiBgraPreview` per in-flight display slot. The returned
legacy shared handle opens with D3D11 `OpenSharedResource` on the same adapter.
It refers to BGRA8, has no keyed mutex, and must never be closed by the caller.
Wait for consumer completion before slot reuse, resize or disposal. A host
must skip rendering if no slot is free. The producer waits for GPU completion
before returning a handle. Run this on a render worker, outside media callbacks.

To sample NV12 or HLG P010 directly, create a
`new DxgiVideoDevice { PreferShaderResourceTextures = true }` and use it for
the decoder, mixer sources and encoder. Check encoder and driver compatibility
when opting in. Ordinary encoder bindings remain the default. If the image
lacks shader bindings, `UsedGpuCopy` reports the extra GPU-local copy.
The shader writes a separate BGRA texture and tone maps HLG for SDR.
This avoids host pixels during preview. Decoding, composition and the host
renderer can still perform their own GPU copies. On incompatible hardware
or a device error, retire the slot after consumer completion and use
`TryCopyTo` on the acquired image or the existing software path.

On Linux, consume the acquired `DmaBufFrame` directly. Read `Layout` and
`UVObject`. Use `Export(0)` and optionally `Export(1)` when UV has a separate
object. Preserve plane offsets, pitch, modifiers, format and padded dimensions.
Dispose each exported descriptor after import and retain the frame until GPU
sampling completes. EGL import and texture registration belong to the host.

### Local checks for preview consumers

Run `dotnet run -c Release --project validation/gpu-handoff` on either platform.
On Linux with the VA-API bridge and a compatible render node, run
`validation/linux-surfaces` with `--vaapi` and `--p010`.
On Windows x64, from the repository root:

```powershell
dotnet run -c Release --project validation/dxgi-preview -- --encode --require-direct
dotnet publish validation/dart-preview -r win-x64 -c Release -o validation/dart-preview/bin/native
$dll = "$PWD\validation\dart-preview\bin\native\DartPreview.dll"
dart validation/dart-preview/probe.dart $dll
dart compile exe validation/dart-preview/probe.dart -o validation/dart-preview/bin/probe.exe
& .\validation\dart-preview\bin\probe.exe $dll
```

The first test measures repeated rendering of a synthetic frame, including
producer synchronization. Omit `--require-direct` to allow a staging copy.
The Dart fixture passes only handles and scalar test results across the ABI.
A second D3D11 device reads back the image solely to check every pixel.
The input upload and this verification step are outside the preview path.
Use `-p:PreviewPackageVersion=VERSION -p:RestoreAdditionalProjectSources=FEED`
when publishing the fixture against a locally packed HaishinKit build.

## Process boundaries

Use a trusted peer and negotiate dimensions, format and device compatibility before handing off frames. The host manages endpoints and acknowledgements. Retain the producer image until the consumer has finished all native work and acknowledged its sequence. Bound outstanding frames and skip preview updates under backpressure. Do not transmit raw pointers, process-local file descriptors or Mach port numbers as portable handles.

- Windows uses `DxgiVideoFrame.Export` to snapshot NV12 or P010 to a shared texture. Duplicate its NT handle into the peer and use `DxgiVideoDevice.ImportNv12` or `ImportP010` with the originating adapter LUID, dimensions and a bounded mutex wait.
- Linux uses `DmaBufFrame.Send` and `Receive` on a dedicated connected Unix sequenced-packet socket. SCM_RIGHTS sends one descriptor or, for a separate NV12 or P010 UV object, two descriptors with the plane layout. Update both peers for two-object messages. Check `Layout.IsValidFor(frame.UVObject)` and use `Export(1)` for a separate UV plane. A duplicate descriptor alone does not reserve a decoder pool slot.
- macOS uses `AppleSurfaceChannel.TrySend` and `TryReceive` with host-provided Mach endpoints. The send right for the IOSurface travels with a sequence number. Endpoint creation and peer authorization belong to the host.

For host-readable previews use `SharedVideoPreview.Create` and `Open` with the same private path, dimensions and pixel format. Use a fresh path in a user-private directory. Publish packed NV12 or P010 from a single producer. A reader starts with sequence zero and uses pixels and timestamp only if `TryRead` succeeds. The writer alternates two slots and never waits for readers. Reopen on a canvas change. Disposal removes the producer file. A crashed producer may leave a stale file. No background process is launched by the SDK.

## Local checks

Run `dotnet run -c Release --project validation/gpu-handoff` for cross-process mapped preview,
native lifetime, CPU composition with simulated GPU pictures and queue failures.
Use `dotnet run -c Release --project validation/windows-surfaces -- --mf-host-1080p`
to exercise padded 1080p host samples with a simulated Media Foundation transform.
On a Vulkan device, `dotnet run -c Release --project validation/video-compositor -p:HaishinKitEnableVulkan=true -- --expect-vulkan`
also checks overlay pixels, allocation and transfer counts.

Run the following on matching hardware with rebuilt bridges.

```sh
dotnet run -c Release --project validation/gpu-devices -- --default
dotnet run -c Release --project validation/gpu-devices -- 0
dotnet run -c Release --project validation/macos-videotoolbox -- --av1-gpu
dotnet run -c Release --project validation/linux-hardware-decode -- --av1-gpu
dotnet run -c Release --project validation/windows-surfaces -- --av1
dotnet run -c Release --project validation/windows-surfaces -- --composition
dotnet run -c Release --project validation/windows-surfaces -- --hardware
dotnet run -c Release --project validation/windows-surfaces -- --avc-b-frames
dotnet run -c Release --project validation/windows-surfaces -- --hevc-b-frames
dotnet run -c Release --project validation/windows-surfaces -- --p010
dotnet run -c Release --project validation/windows-surfaces -- --hlg
dotnet run -c Release --project validation/windows-surfaces -- --hlg-composition
dotnet run -c Release --project validation/linux-surfaces -- --p010
# Use a VPP-only bridge or device. Reject OpenCL substitution and unsupported scaling.
dotnet run -c Release --project validation/linux-surfaces -- --p010 --require-vpp-scaling
# Require VA sharing instead of skipping its checks on VPP-only systems
dotnet run -c Release --project validation/linux-surfaces -- --vpp --require-compute
dotnet run -c Release --project validation/linux-surfaces -- --p010 --require-compute
dotnet run -c Release --project validation/mac-surfaces -- --scenes
dotnet run -c Release --project validation/linux-surfaces -- --color
dotnet run -c Release --project validation/linux-surfaces -- --vpp
# Require split NV12 input and output on a Vulkan-capable driver without OpenCL sharing
dotnet run -c Release --project validation/linux-surfaces -p:HaishinKitEnableVulkan=true -- --vpp --require-vulkan-split
dotnet run -c Release --project validation/mac-surfaces -- --buffer
dotnet run -c Release --project validation/linux-surfaces -- --vaapi
dotnet run -c Release --project validation/mac-surfaces
dotnet run -c Release --project validation/mac-surfaces -- --mach-process
```

The macOS process test uses a Darwin-specific spawn function only in the test executable. Run `validation/video-compositor` for the original CPU and Vulkan paths.

## NVDEC and Vulkan AV1 playback

For Windows NVDEC call `CodecCapabilities.CreateNvdecPlaybackRegistry(device, codec, hlg, maximumRetainedBytes)`
with the mixer's D3D11 device. For Linux NVDEC or Windows/Linux Vulkan AV1 use
`CreateHardwareDecoderRegistry(backend, codec, maximumRetainedBytes)` for SDR or
`CreateHlgDecoderRegistry(backend, codec, true, maximumRetainedBytes)` for HLG.
NVDEC supports H.264, HEVC and AV1 SDR and HEVC/AV1 Main10 HLG. Windows copies into
a DXGI texture. Linux requires a writable VA surface, updated hkvaapi and CUDA/EGL
interop. Failed transfers use the same decoded picture in host memory.

Build the portable SDK with `-p:HaishinKitEnableVulkan=true` for Vulkan AV1 handoff.
Even-sized limited-range BT.2020 HLG Main10 and 8-bit SDR with BT.601 or unspecified
matrix (width divisible by four) can use a fenced GPU copy to a host-visible Vulkan
buffer. Other supported inputs use the packed color and size conversion.
Pass original layers to `VideoCompositor`. It can bind one compatible decoder buffer
directly, or copy it on the GPU into a word-aligned scene with overlays.
`UsedVulkanDecoderBuffer` identifies successful dispatch on the decoder device.
Other decoder devices, incompatible overlays and CPU consumers may need host pixels.
A Vulkan playback buffer cannot be passed directly to a DXGI or DMA-BUF encoder.
Host access and eviction still materialize pixels for ScreenFrame compatibility.

## GPU renditions

With SDR `VideoRenditions`, submit the original canvas once through
`MediaSendQueue.VideoGpu` or `MediaMixerOutput.SubmitGpuVideo`. If the primary
encoder accepts it, the output derives each smaller frame from the preceding
level. A compatible encoder reads its own level directly. Each level allocates
a reusable NV12 array only when it needs host pixels. A host encoder can
read back just its level. If the next scaling step fails, the output reuses
those pixels from the same frame or reads back the last usable picture once,
then generates the remaining levels on the CPU.
When the primary encoder declines the source, the usual packed path applies.
Inspect [per-track decisions](gpu-video-statistics.md#gpu-decisions-by-video-track)
to distinguish a shared scaling fallback from an individual encoder rejection.

For custom outputs, keep a `GpuVideoScaler` per worker. Call
`TryScale(source, width, height)` with each dimension halved and rounded down
to even. A null result requests CPU fallback. Dispose each successful result
independently. The source remains borrowed. DXGI, DMA-BUF and IOSurface use
their native compositor and sampling filter, so pixels may differ from CPU
scaling. Linux reuses a VA processing context per output size.

Vulkan compute uses the same integer 2×2 box filter as the CPU. Retained
references to the same input share the generated levels across output queues.
The final source lease releases its cached result. The Vulkan compositor
keeps up to one spare allocation per size, at most 12 spares, with a separate
128 MiB budget covering active and spare rendition buffers.

The default mixer validation exercises CPU fallback. On a Vulkan device the
optional test checks exact NV12 values, retained buffer reuse and mixed encoder
routes. It reports mean wall time for two half-size passes and a second
consumer of the same picture. The Metal test needs the macOS `hkvt` bridge
and directly encodes both resized IOSurfaces with VideoToolbox. The Vulkan
Video test requires the Windows or Linux encoder bridge and a device capable
of three simultaneous H.264 sessions.

On macOS with `hkvt`, run each track selection test in a fresh process.
`--automatic-tracks` selects a Metal device. `--fallback-tracks` injects
a missing library on the primary encoder's first lookup. Both verify the
rendition and independent input still select VideoToolbox, and check GPU
submissions and SDK frame readbacks for the primary and resized images.

```sh
dotnet run -c Release --project validation/mixer-output
dotnet run -c Release --project validation/mixer-output -p:HaishinKitEnableVulkan=true -- --vulkan-renditions
dotnet run -c Release --project validation/mixer-output -- --metal-renditions
dotnet run -c Release --project validation/mixer-output -- --automatic-tracks
dotnet run -c Release --project validation/mixer-output -- --fallback-tracks
dotnet run -c Release --project validation/mixer-output -p:HaishinKitEnableVulkan=true -- --vulkan-video-renditions
```

## Vulkan Video encoder input

For SDR H.264 and HEVC on Windows and Linux, use the `"vulkan"` hardware registry
or `VulkanVideoEncoderFactory(inputBt601: true)`. Rebuild hkvulkanvideo and, for
AV1 input, hkvulkanav1. Enable Vulkan in the portable build. The encoder exports one
device-local allocation per session. Import requires matching device and driver UUIDs,
compatible opaque Win32 or fd external memory and a Vulkan 1.1+ compute device.
The compute pass converts BT.601 to limited-range BT.709 and extends the padded edges.
Queue-family ownership barriers and completed submissions protect cross-device reuse.

Call `VideoCompositor.TryComposeVulkanFrame(width, height, layers)` for a retained SDR
buffer. Dispose the result after passing it to `MediaSendQueue.VideoGpu`. The queue
holds its own reference. With a compatible AV1 layer the composition runs on the
decoder device. Other sources and host preview can still require CPU transfers.
Each compositor retains at most four outstanding output pictures, bounded by
128 MiB of packed data. On a null result use normal packed composition. If a destination
cannot import a frame, the send queue reads it back for that encoder. A submission
failure is never retried as a second frame.

For HEVC Main10 HLG on Windows and Linux, use
`new HlgVideoOutput(width, height, VideoStreamCodec.HevcAnnexB, VideoCompositorMode.Auto, "vulkan") { PreferGpuFrames = true }`.
Pass its registry to the output and use `MediaSendQueue.SendHlg`. The HLG compositor's
`TryComposeVulkanFrame` returns P010. The GPU extends edge samples without changing
the BT.2020 HLG values. If sharing fails before submission, the same encoder can
consume packed P010. A missing encoder fails the explicit request. The rebuilt
hkvulkanvideo bridge uses PyroEnc Main10 with HLG signaling. Each keyframe must
contain a limited-range BT.2020 HLG Main10 SPS. The pinned PyroEnc version has no
AV1 encoder. Vulkan AV1 decoding remains independent.

Run these local tests on the target GPU with the new bridges. The direct encoder tests
require the driver to support the requested profile and shared input.

```sh
dotnet run --project validation/video-compositor -p:HaishinKitEnableVulkan=true -- --vulkan-encode h264
dotnet run --project validation/video-compositor -p:HaishinKitEnableVulkan=true -- --vulkan-encode hevc
dotnet run --project validation/video-compositor -p:HaishinKitEnableVulkan=true -- --vulkan-encode hevc-hlg
dotnet run --project validation/hlg-output -p:HaishinKitEnableVulkan=true -- --vulkan output.hevc
dotnet run --project validation/hlg-hardware-decode -p:HaishinKitEnableVulkan=true -- --vulkan-gpu
```

## NVENC input and preview

On Windows, `MediaFoundationNvencEncoderFactory(device)` continues to register AV1 only.
Use `MediaFoundationNvencEncoderFactory(device, includeH264AndHevc: true)` for SDR
H.264, HEVC and AV1. For Main10 HLG select HEVC or AV1 in
`new HlgVideoOutput(width, height, codec, VideoCompositorMode.Auto, "nvenc", device)`
with `PreferGpuFrames = true`. Rebuild `hkvideo_hw`.
On Linux select `nvenc` with the corresponding format. Build with ffnvcodec and EGL
headers. EGL loads at runtime. The driver must import both DMA-BUF planes with
their modifiers and expose EGL/CUDA interop. NVENC uses a private GPU copy per
in-flight input. H.264 Main/High and HEVC SDR support up to four B-frames where
available. Unsupported import falls back to packed pixels with the same encoder.
Check actual input acceptance separately from encoder availability.

`HlgSdrConversionWorker` tries Vulkan for P010 preview, then converts the same frame
on the CPU if Vulkan fails. Pass `preferGpu: false` to force CPU. Check `IsUsingGpu`
and `GpuFallbackReason` after conversion. Preview still uploads P010 and reads back NV12.
`HlgSdrConverter.Convert` stays synchronous on CPU.

Run these locally with the matching drivers and native libraries.

```sh
dotnet run --project validation/windows-surfaces -- --av1-hlg
dotnet run --project validation/hlg-hardware-decode -p:HaishinKitEnableVulkan=true -- --vulkan-gpu
dotnet run --project validation/hlg-hardware-decode -- --nvdec-gpu nvdec/H264AnnexB nvdec/HevcAnnexB nvdec/Av1
dotnet run --project validation/hlg-hardware-decode -- --nvdec-host nvdec/HevcAnnexB
dotnet run --project validation/windows-surfaces -- --nvenc-inputs
dotnet run --project validation/windows-surfaces -- --nvenc-av1
dotnet run --project validation/windows-surfaces -- --hardware
dotnet run --project validation/linux-surfaces -- --p010
dotnet run --project validation/linux-surfaces -- --nvenc-inputs
dotnet run --project validation/linux-surfaces -- --nvenc-av1
dotnet run --project validation/hlg-sdr -p:HaishinKitEnableVulkan=true -- --expect-vulkan
```
