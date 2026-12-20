# Video surface lifetime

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

`VideoCompositor.ComposeSurface` and `HlgVideoOutput.ComposeSurface` also support direct consumption. `MediaSendQueue.SendHlg` uses the latter on the destination worker. Auto mode can render the same frame on the CPU after a Vulkan failure. Required Vulkan surfaces an error. The compositor rejects another render while a surface is borrowed, defers disposal and propagates consumer exceptions without replaying the callback.

## Choosing a GPU at startup

Call `GpuVideoDevices.Enumerate()` for names and opaque device IDs. Store the ID, then call
`GpuVideoDevices.TrySelect(savedId)` **before** the first device or codec probe.
A missing ID or a change after binding returns false and keeps the current preference.
Passing null selects the default, including the Linux `HAISHINKIT_VAAPI_DEVICE` override.
`SelectedId` reports the explicit preference and is null for automatic selection.
Revalidate IDs on every launch. A listing alone does not establish driver support or permissions.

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
`Av1PlaybackDevice` override the SDR defaults for AV1 only. To require a backend,
use `CodecCapabilities.CreateHardwareDecoderRegistry(backend, codec, budget)`
or `CodecCapabilities.CreateDxgiPlaybackRegistry(device, codec)` on Windows.

For a host copy, call `GpuPlaybackDecoderFactory.CopyPixels(layer, destination)` with reusable storage. The decoder can reuse private readback arrays after the runtime has collected their owners. The cache tracks up to 20 evicted arrays or 48 MiB per decoder, separate from the native image budget. Access through a public span or pin removes the array from reuse. A retained `ScreenFrame` stays readable after reset or disposal. This reduces large allocations but still depends on GC.

## Composing and forwarding Main10 HLG

Native HLG playback uses the same 340 ms window and 20-picture limit with a separate default budget of 264 MiB per decoder. This covers 11 UHD P010 pictures at 30 fps or 20 at 1080p60. At UHD 60 fps the byte limit still permits only 11 pictures. To change the packed byte budget use `VideoCodecRegistry.HlgMaximumRetainedBytes` on Windows or pass `maximumRetainedBytes` to `CreateHlgDecoderRegistry` alongside `preferGpuFrames: true` on Linux and macOS. The newest picture always remains eligible. Driver pools, external references and CPU copies consume additional memory.

On Windows, keep a shared `DxgiVideoDevice` alive for both the receiver and encoder. For DXGI output use `VideoCodec.CreateGpuDecoder(device, VideoStreamCodec.HevcAnnexB, callback, hlg: true)`. The NVDEC path copies decoded frames through host memory before uploading them to DXGI. For Enhanced RTMP, keep the normal decoder selection and opt into native pictures with the following settings.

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
deliver the same picture in host memory. Validate on Windows with
`dotnet run --project validation/windows-surfaces -c Release -- --hevc-hlg`.

On Linux or macOS, use `CodecCapabilities.CreateHlgDecoderRegistry(backend, codec, preferGpuFrames: true)` with VA-API (HEVC or AV1) or VideoToolbox (HEVC or AV1). The selected backend remains mandatory. Set `PreferGpuFrames = true` on the matching `HlgVideoOutput` and use `MediaSendQueue.VideoHlg` with `SendHlg`. The encoder worker retains an unmodified full-size P010 image directly. In Auto it can also composite a scene into native P010, retaining decoder images where available and uploading packed layers as needed. Host uploads for a native HLG scene are limited to 256 MiB per frame, including alpha masks. Retained decoder images count only their host masks. Use the shared-device constructor on Windows for host layers. With no Vulkan loader, Auto with `enableVulkan: false` keeps native composition and CPU fallback. Unsupported scenes and requests for readback use normal P010 composition. When an encoder requests readback for a native composite, its output uses packed composition for one second before retrying. Unchanged decoder images remain eligible throughout. Output errors after submission are never retried. Preview tone mapping remains separate. Use `SupportsHlgEncoderRoute` for routing and `IGpuVideoEncoder.CanEncode` for compatibility with a specific image.

## Checking direct handoff

Call `GpuVideoCapabilities.Probe(width, height)` once on a worker for each canvas. Windows hosts sharing a device should pass it as the first argument. A null `Storage` means no native route was detected. `MaximumLayers` is a ceiling for compatible layouts, not a throughput guarantee. `SupportsDecoderRoute` and `SupportsEncoderRoute` check backend policy for SDR. Use the regular codec probes for codec and profile availability. Automatic SDR H.264, HEVC and AV1 decoding is available across all three targets. Native frame retention uses the registry budget above. `SupportsMasks` reports native SDR mask support on the probed canvas. NVDEC uses the corresponding platform surface. Vulkan AV1 uses a separate compute path.

Use `GpuVideoCapabilities.CanCompose(width, height, layers)` for SDR or `CanComposeHlg` for a compositor created with `VideoCompositor.CreateHlg()` to check geometry and ownership before submitting layers. In Auto mode, `VideoCompositor.TryComposeGpu` returns an owned frame, or null when the caller needs to use the normal compositor. An encoder can still decline an image on another device. `MediaMixer.MixGpuVideo` handles fallback automatically and counts only outputs that accepted GPU input.

| Target | Direct path | Limits |
| --- | --- | --- |
| Windows | Vulkan DXGI compositor, `DxgiNv12Frame`, Media Foundation H.264/HEVC | Same D3D11 device for encoding. Use `MediaFoundationDxgiEncoderFactory` with the compositor device and the matching `VideoCodec.CreateGpuDecoder` overload. The original encoder constructor defaults to 1280×720. The settings overload accepts other sizes. For reordered SDR output register the device-bound factory and set `MediaMixerEncoding.VideoEncoderIdentifier` to `MediaFoundationDxgiEncoderFactory.FactoryIdentifier`. Set `MaxBFrames` to 1–16 for H.264 Main/High or HEVC on a compatible MFT and transport. HLG requires zero. D3D11 blends up to 128 layers with clipping, opacity and scaling. D3D11 accepts even widths such as 854, rounded corners and per-pixel alpha. Vulkan-to-DXGI pads each packed row internally for any even width. P010 output supports mixed SDR and HLG layers with compatible plane views. Strict DXGI decoding needs limited BT.601 NV12. SDR playback first tries D3D11 compute for BT.709 and full-range pictures, then CPU conversion of the same image. HEVC and explicit Media Foundation AV1 Main10 HLG use DxgiP010Frame. With an updated hkvideo_hw.dll, Windows can use NVENC directly on the compositor device for 1–4 B-frames or Main10 HLG. Each in-flight frame has a private GPU copy. When no compatible HEVC MFT is available, NVDEC can return P010 via host memory for upload to the playback device. This fallback is not zero-copy. Playback and output can use a host MFT if shared device setup fails. |
| Linux | `DmaBufFrame`, VA-API decode, upload and encoder import | Rebuild hkvaapi. Rebuild hkvideo_hw too for device selection. Set `HAISHINKIT_VAAPI_DEVICE` to a render node such as `/dev/dri/renderD129` before startup (default `/dev/dri/renderD128`). See `VaapiDevice.RenderNode`, `EnumerateRenderNodes()` and `LastFailure`. Use `LinuxHardwareVideoEncoderFactory("vaapi").CreateGpu` for mandatory DMA-BUF support. The updated bridge composites up to 128 rectangles in passes of at most 16 inputs on black. A failed batch with more than two inputs is retried with fewer inputs while retaining the last completed image. Earlier VPP bridges allow 16 layers. For even destination rectangles, an odd or fractional source crop triggers GPU scaling before clipping. Global alpha needs both a driver capability and a successful pixel test. NV12 and P010 support one shared DMA-BUF object or independent Y and UV objects. SDR playback can try a VPP copy when direct export fails. P010 VPP requires verified 10-bit precision and opaque P010 rectangles. The updated bridge clips over limited-range black and tests scaling separately before resizing. OpenCL VA sharing or [Vulkan DMA-BUF import](linux-media.md#va-api) adds masks, mixed SDR/HLG layers, scaling and opacity. Check `DmaBufVideoCompositor.SupportsCompute` for the chosen output format. Unsupported scenes use packed composition. Playback probes a synthetic swatch once per resolution and color mode before trusting VPP for BT.709 or full-range conversion. An unsupported conversion or export uses the same picture on the host. Strict GPU decoding still rejects unsupported color or export layouts. |
| macOS | `AppleVideoFrame`, VideoToolbox H.264/HEVC and AV1 decoding, Metal composition | Rebuild libhkvt. SDR playback uses the same decoded picture on the host if IOSurface export or Metal color conversion fails. Metal supports scaling, clipping, opacity, rounded corners and per-pixel alpha for NV12 and mixed SDR/HLG to P010. Older bridges retain rectangular NV12 and unmodified P010 handoff. |

The SDR playback adapter replaces an unreadable GPU image with limited-range NV12 black for that frame. Other inputs and outputs continue. Strict Linux GPU decoders reserve 16 additional pictures. Updated SDR and HLG playback decoders reserve 24, including four slots for downstream consumers. Older playback bridges retain up to 12 of 16 slots. Budget for encoder references as well. At capacity the playback adapter downloads the current picture and retries export on later pictures. Strict GPU decoding reports an unsupported export instead.

## Process boundaries

Use a trusted peer and negotiate dimensions, format and device compatibility before handing off frames. The host manages endpoints and acknowledgements. Retain the producer image until the consumer has finished all native work and acknowledged its sequence. Bound outstanding frames and skip preview updates under backpressure. Do not transmit raw pointers, process-local file descriptors or Mach port numbers as portable handles.

- Windows uses `DxgiVideoFrame.Export` to snapshot NV12 or P010 to a shared texture. Duplicate its NT handle into the peer and use `DxgiVideoDevice.ImportNv12` or `ImportP010` with the originating adapter LUID, dimensions and a bounded mutex wait.
- Linux uses `DmaBufFrame.Send` and `Receive` on a dedicated connected Unix sequenced-packet socket. SCM_RIGHTS sends one descriptor or, for a separate NV12 or P010 UV object, two descriptors with the plane layout. Update both peers for two-object messages. Check `Layout.IsValidFor(frame.UVObject)` and use `Export(1)` for a separate UV plane. A duplicate descriptor alone does not reserve a decoder pool slot.
- macOS uses `AppleSurfaceChannel.TrySend` and `TryReceive` with host-provided Mach endpoints. The send right for the IOSurface travels with a sequence number. Endpoint creation and peer authorization belong to the host.

For host-readable previews use `SharedVideoPreview.Create` and `Open` with the same private path, dimensions and pixel format. Use a fresh path in a user-private directory. Publish packed NV12 or P010 from a single producer. A reader starts with sequence zero and uses pixels and timestamp only if `TryRead` succeeds. The writer alternates two slots and never waits for readers. Reopen on a canvas change. Disposal removes the producer file. A crashed producer may leave a stale file. No background process is launched by the SDK.

## Local checks

Run `dotnet run -c Release --project validation/gpu-handoff` for cross-process mapped preview, native lifetime and queue failures. Run the following on matching hardware with rebuilt bridges.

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
level. A compatible encoder reads its own level directly. A host encoder
can read back just its level. If scaling is unavailable, the output reads
the last usable picture and generates the remaining levels on the CPU.
When the primary encoder declines the source, the usual packed path applies.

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

```sh
dotnet run -c Release --project validation/mixer-output
dotnet run -c Release --project validation/mixer-output -p:HaishinKitEnableVulkan=true -- --vulkan-renditions
dotnet run -c Release --project validation/mixer-output -- --metal-renditions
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
