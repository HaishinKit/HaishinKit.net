# Desktop SDK support

This inventory covers HaishinKit for .NET and its optional [screen object packages](nuget-packages.md#choose-screen-objects). It describes the interfaces a host can call and the backends it must supply. A feature can be available in the SDK even when an application omits its native dependencies or hides its controls.

Windows uses `net10.0-windows`. Linux and macOS share `net10.0`. The [project file](../HaishinKit.csharp.csproj) determines which public types exist. Device enumeration, codec selection, OS checks and native libraries determine what works on a particular machine. “Shared” means the same SDK contract is available in all three builds. It carries no guarantee about installed drivers, hardware or camera permissions.

## Streaming and sessions

Enable the [streaming providers](streaming-packages.md) you use on each platform.
With the all-in-one `HaishinKit.Streaming` package, call `StreamingProtocols.RegisterAll()`
before the factory examples below.

| SDK feature | Windows | Linux | macOS |
| --- | --- | --- | --- |
| Encoded publication, connection attempts, reconnect, cancellation, endpoint and lifecycle events | Shared | Shared | Shared |
| Manual playback and automatic delivery to registered outputs including `MediaOutputScreenObject` | Shared | Shared | Shared |
| Per-input SDR video registry for RTMP, SRT and WHEP | Shared | Shared | Shared |
| Persistent RTMP loopback and SRT listeners with bind notification | Shared | Shared | Shared |
| Custom schemes through `StreamSessionRegistry`, observer callbacks and statistics | Shared | Shared | Shared |
| RTMP(S) play/publish, local RTMP ingest, Enhanced RTMP and per-input video registry | Shared | Shared | Shared |
| SRT play/publish, listener, relay and statistics | Native SRT | Native SRT | Native SRT |
| Decoded playback timing and file PCM buffering | Shared | Shared | Shared |
| WHIP publisher and WHEP receiver | libdatachannel | libdatachannel | libdatachannel |
| Host-driven `MediaMixer` → `MediaMixerOutput` → `StreamSession` publishing | Shared | Shared | Shared |
| Session diagnostic recorder, archive, retention, timeline, Kotlin exchange | JSON and winsqlite3 | JSON and sqlite3 | JSON and sqlite3 |
| MCP tool dispatch | Shared | Shared | Shared |

`HaishinKit.Streaming.StreamSessionFactory` provides `CreatePublishingSession`, `CreatePlaybackSession` and `CreateManagedPlaybackSession`. Each connection attempt gets a fresh transport. The publishing session takes already encoded samples. Automatic playback drives registered outputs while connected. For example, a host can bind a receiver to a screen like this.

```csharp
using HaishinKit.Mixer.Screens;
using HaishinKit.Streaming;

using var layer = new MediaOutputScreenObject();
await using var session = StreamSessionFactory.CreateManagedPlaybackSession(sourceUrl);
session.RegisterPlaybackOutput(layer);
await session.ConnectAsync(cancellation);
// Keep the session alive while the host renders layer.GetFrame(frameIndex).
await renderUntilStopped(layer, cancellation);
await session.CloseAsync();
```

Here `sourceUrl`, `cancellation` and the render loop come from the host. For manual playback, use `CreatePlaybackSession` with `new MediaOutputScreenObject(session)` and advance the audio clock from the host. Use one delivery mode per consumer. The [session validation](../validation/platform-sessions/Program.cs) exercises both modes across reconnect.

Use `MediaMixerOutput.StartPublishing(mixer, destination, encoding)` for RTMP(S), SRT or WHIP. The host drives the mixer. For [WHIP with explicit H.264 hardware encoding](sdk-guide.md#whip-and-whep), the SDK obtains SPS and PPS before connecting, opening a separate encoder when needed. The output connects one session, exposes it through `output.Session` and releases it on disposal. Preview, recording and other outputs can continue. See the [migration guide](sdk-guide.md#migrating-mixer-publishers).

`KotlinCompatibilityProfile.AacEncoderSettings` provides 44.1 kHz mono AAC-LC settings on all targets. Use `KotlinCompatibilityProfile.AacEncoding` with `AacMixerFormat` for the same settings through `MediaMixerEncoding` on every target. The playback and history helpers in that profile work on all targets. The public mixer statistics records now live in `HaishinKit.Mixer`. See the [namespace migration table](sdk-guide.md#migrating-shared-media-foundation-types) and rebuild consumers of the moved types.

Native SRT counters require libsrt 1.5.6 or 1.5.7 with the 496-byte statistics layout. All targets support `GetStatisticsSnapshot(resetInterval: true, includeUnavailableSrt: true)` for SRT counter gaps and `StreamSessionArchive.StartKotlinSqliteRecording` for publisher logs with an immediate recording ID and automatic completion at the payload limit.

## Playback timing

Live video decoders estimate frame duration from consecutive output presentation
timestamps (PTS), including pictures released by `Drain()`. A positive interval
up to 250 ms is valid. The first picture, repeated or decreasing PTS and larger
gaps normally use 1/30 second. `Reset()` clears the previous PTS. Host and GPU
output share one history per decoder.

Media Foundation host decoders use this estimate for SDR and HLG. DXGI prefers
a positive sample duration when available, including on host readback.
VideoToolbox uses its native duration when the PTS interval is unavailable or
invalid. The separate [VideoToolbox file decoder](file-media-audio.md) reports
zero duration because the file player schedules pictures from the container.

For Media Foundation, VideoToolbox (live and file), VA-API, NVDEC, Vulkan AV1,
Linux OpenH264, libaom (AV1 SDR and HLG), libvpx (VP8 and VP9) and Linux libde265
video decoders, `Drain()` ends input once per stream, even before the first picture.
The first call reports any drain error. Repeated calls have no effect, even after
an error. Further `Push()` calls throw `InvalidOperationException` until `Reset()` succeeds.
After `Dispose()`, `Push()`, `Drain()` and `Reset()` throw `ObjectDisposedException`.

With a direct `VulkanAv1Decoder`, cancellation before draining starts leaves
the session open. Once draining starts, even cancellation ends input and
subsequent drains return no frames. Create a new session to call `Decode()`
again. The factory adapter provides `Reset()` for this purpose.

To reuse a software decoder after `Drain()`, call `Reset()` before sending
the next stream. Start AV1, VP8 and VP9 with a keyframe and any required
configuration. H.264 retains the parameter sets and waits for an IDR after reset.

RTMP, SRT and WHEP use the mixer sample position when PCM is being read and a monotonic clock for video preview. Initial playback and decoder resets normally require 300 ms of overlapping audio and video. If all 24 video slots fill before reaching 300 ms, the scheduler still requires 300 ms of queued audio and at least 40 ms of overlap (or the full video duration if shorter). It uses only the surplus overlap to advance by up to 40 ms, preserving the required interval for the wait until the next mixer tick and the first PCM block.

Live receivers share the same [decoded audio queue limits](stream-playback-cursor.md#audio-arriving-ahead-of-video).
[Stream cursor catch-up](stream-playback-cursor.md) depends on the source and can be overridden. [File players](file-media-player.md) keep up to eight seconds of PCM and reset the monotonic audio cursor for each loop.

## Mixer, sources and devices

See [camera and audio discovery](media-device-diagnostics.md) for provider errors and partial device lists.
For asynchronous consumers, check [GPU frame ownership](gpu-frame-lifetime.md) and
[runtime statistics](gpu-video-statistics.md).

| SDK feature | Windows | Linux | macOS |
| --- | --- | --- | --- |
| NV12 composition, clipping, opacity, rounded corners, PCM mixing, input tracks and output registration | Shared CPU path | Shared CPU path | Shared CPU path |
| Automatic NV12 and P010 composition with CPU fallback | Shared | Shared | Shared |
| Vulkan compute composition, P010 and effects | Included | Build option | Build option and compatible loader/driver |
| [Startup GPU selection](video-surfaces.md#choosing-a-gpu-at-startup) | D3D11, CUDA and Vulkan | VA-API, CUDA and Vulkan | Metal, VideoToolbox and KosmicKrisp |
| Automatic SDR playback (H.264, HEVC, AV1) | Media Foundation DXGI, NVDEC, Vulkan Video (AV1), then host | VA-API, NVDEC, Vulkan Video (AV1), then host | VideoToolbox hardware first, then platform fallback |
| Automatic Enhanced RTMP HLG playback (HEVC, AV1) | Media Foundation, NVDEC, Vulkan Video (AV1), then host | VA-API, NVDEC, Vulkan Video (AV1), then host | VideoToolbox hardware first, then VideoToolbox HEVC or libaom AV1 |
| [Native GPU images](video-surfaces.md) | D3D11 NV12/P010 and Media Foundation | Selectable VA-API render node and DMA-BUF (one or two objects for NV12 and P010) | IOSurface, Metal and VideoToolbox |
| Native multi-layer NV12 composition in Auto | D3D11, same device, up to 128 | VA-API VPP, up to 128 with the updated bridge (16 on older VPP bridges) | Metal, up to 128 |
| BT.709/full-range SDR playback normalization | D3D11 or CPU | Verified VA-API VPP or CPU | Metal or CPU |
| Unmodified native P010 handoff | HEVC or AV1 via DXGI | HEVC or AV1 via VA-API | HEVC or AV1 via IOSurface, HEVC encoding |
| Native corner and alpha masks | D3D11 | OpenCL VA sharing or Vulkan DMA-BUF, then packed fallback | Metal |
| Native P010 scenes | D3D11, mixed SDR/HLG | OpenCL VA sharing or Vulkan DMA-BUF for mixed SDR/HLG, verified VPP for opaque P010 including clipping and driver-tested scaling | Metal, mixed SDR/HLG |
| GPU startup diagnostics | Shared `GpuVideoDiagnostic` | Shared | Shared |
| [HLG scene diagnostics](gpu-video-statistics.md#why-an-hlg-scene-used-packed-input) | Shared `HlgVideoOutput.LastGpuCompositionDiagnostic` | Shared | Shared |
| [GPU readback reasons](gpu-video-statistics.md#why-one-output-requested-packed-input) | Shared `LastGpuReadbackDiagnostic` on `MediaMixerOutput` and `MediaSendQueue` | Shared | Shared |
| [Per-track GPU decisions](gpu-video-statistics.md#gpu-decisions-by-video-track) | `MediaMixerOutput.GetVideoTrackDiagnostics` for encoder selection and rendition readbacks | Shared | Shared |
| GPU route and layer checks | Shared `GpuVideoCapabilities` | Shared | Shared |
| GPU image transfer between trusted processes | NT handle and keyed mutex | Unix SCM_RIGHTS | Mach send right |
| Mapped NV12/P010 preview | Shared | Shared | Shared |
| Screen graph, scene exchange, test signal, video and playback sources | Shared | Shared | Shared |
| Text and image rasterization | ScreenObjects.All / Skia | ScreenObjects.All / Skia | ScreenObjects.All / Skia |
| Browser | WebView2 | Playwright Chromium | WebKit |
| Browser capture interval | 16–10,000 ms | 16–10,000 ms | 16–10,000 ms with the updated bridge |
| Opt-in persistent browser profiles | Custom data root | Custom data root | WebKit-managed storage on macOS 14+ |
| Lottie (ScreenObjects.Lottie) | Skottie | Skottie | Skottie |
| PAG animation (ScreenObjects.Pag) | libpag | libpag | libpag |
| File assets, audio and playback cursor | Decoder registry | Decoder registry | Decoder registry with VideoToolbox file fallback for H.264 |
| `ManagedMediaMixer` camera, display, window and microphone tracks via `MediaMixerInputs` | Shared | Shared | Shared |
| Camera and microphone | Media Foundation | V4L2 and PipeWire/PulseAudio | AVFoundation and CoreAudio |
| Camera mode request (width, height and frame rate) | Media Foundation native modes | V4L2 | AVFoundation |
| [Camera frame timeouts](video-inputs.md#camera-frame-timeouts) | 10 s for the first frame, then 5 s | Shared | Shared |
| [Microphone timeouts](audio-monitor-microphones.md#device-failures) | 10 s for the first PCM block, then 5 s | Shared | Shared |
| Screen and window capture (1280×720 by default, fixed size or follow source size changes) | Windows Graphics Capture | X11/XComposite or Wayland portal | ScreenCaptureKit |
| [First screen frame](video-inputs.md#first-screen-frame) | 10 s | 10 s for Wayland, X11 desktop, displays and XComposite windows | 10 s for direct capture and the system picker |
| Individual display selection | Direct | X11 with RandR 1.5 and optional xcb-randr support, or Wayland portal | Direct or system picker |
| Combined desktop | All monitors | X11 root desktop or multiple monitors via a supported Wayland portal | All non-mirrored displays via ScreenCaptureKit |
| [Screen refresh diagnostics](media-device-diagnostics.md#screen-and-window-refresh) via `MediaDevices.RefreshScreensAsync` | Independent display and window queries after a shared capability check | Independent X11 desktop, RandR and XComposite queries, or a Wayland portal query | One query for the picker and one for the desktop, displays and windows |
| Source size with a configurable output limit | Shared | Shared | Shared |
| Android USB screen and device audio | ADB and scrcpy | ADB and scrcpy | ADB and scrcpy |
| Speaker monitoring | Default or selected WASAPI endpoint | Default or selected PipeWire/PulseAudio endpoint | Default or selected CoreAudio endpoint |
| [Audio device failures](audio-monitor-microphones.md#device-failures) | `LastError` on microphone tracks and speaker monitors | Shared | Shared |
| RNNoise | Native bridge | Native bridge | Native bridge |
| Virtual camera via `VirtualCameraOutput` | Named pipe and host registration | V4L2 connector and v4l2loopback | Native connector and host camera extension |
| Queued MPEG-TS, standard MP4 and fragmented MP4 recording | Shared | Shared | Shared |
| Recording options and preflight | Shared | Shared | Shared |
| Optional `MediaRecordingContainer.NativeMp4` | Media Foundation MP4 | — | AVAssetWriter bridge on macOS 27.2+, requires video |

`MediaDevices.GetDefaultSpeaker(snapshot)` offers a system output that the backend resolves when the monitor opens. On macOS, rebuild the [CoreAudio bridge](macos-audio-io.md) for default output lookup. If the default UID cannot be matched to a speaker, playback fails. Select a concrete device ID to pin the output. Existing streams do not automatically migrate when the system default changes.

See [video inputs](video-inputs.md), [logical tracks](logical-video-tracks.md), [file playback](file-media-player.md), [recording](queued-media-recording.md) and [virtual camera ownership](virtual-camera-output.md) for host responsibilities.

## Codecs and GPU

See [automatic video codec selection](automatic-video-codecs.md) for candidate order, playback notifications and publishing diagnostics.
See [native bridge probes](native-bridges.md) for library compatibility and application resolvers.

| SDK feature | Windows | Linux | macOS |
| --- | --- | --- | --- |
| Automatic publishing, compatible routes in order before platform fallback | Hardware Media Foundation, NVENC, Vulkan Video | VA-API, NVENC, Vulkan Video | Hardware VideoToolbox |
| H.264 / HEVC | Media Foundation, installed codecs | OpenH264 / GPU HEVC encoding and optional libde265 playback | VideoToolbox |
| VP8 / VP9 SDR | hkvpx | hkvpx | hkvpx |
| AV1 SDR | Media Foundation, NVDEC or Vulkan Video decode with hkaom fallback | VA-API, NVDEC or Vulkan Video decode with hkvideo_av1 fallback | VideoToolbox hardware decode with hkvideo / libaom fallback, optional libaom encode |
| AAC-LC encode | Media Foundation at 44.1/48 kHz, optional FDK-AAC for other indexed rates | FDK-AAC | AudioConverter to 48 kHz, optional FDK-AAC to 96 kHz |
| Standard H.264 encoding profiles | Baseline, Main, High | Baseline, Main, High (updated OpenH264 bridge, 1–60 fps) | Baseline, Main, High |
| Explicit H.264 level including 3.2 | Media Foundation, NVENC | OpenH264, NVENC, VA-API | VideoToolbox |
| B-frame control for SDR RTMP/SRT publishing | Media Foundation H.264 and HEVC including DXGI (up to 16), NVENC H.264 and HEVC (up to 4) | NVENC H.264 and HEVC (up to 4), VA-API H.264 and HEVC (up to 16) | VideoToolbox H.264 and HEVC |
| Raw AAC via `AudioCodec.CreateAacDecoder` | Media Foundation to 48 kHz, optional FDK-AAC to 96 kHz | FDK-AAC, 8–96 kHz | AVAudioConverter, 8–96 kHz |
| [AAC-LC playback configuration](file-media-audio.md#aac-lc-playback) | Indexed rates from 7,350 to 48,000 Hz | 8–48 kHz | 8–48 kHz |
| Opus | libopus | libopus | libopus |
| RTMP HLG input | HEVC and AV1 with suitable decoders | HEVC Main10 and AV1 with suitable bridges | HEVC Main10 via VideoToolbox and AV1 Main10 via VideoToolbox with hkaom fallback |
| Explicit RTMP HLG decoder | Media Foundation or NVDEC for HEVC/AV1, Vulkan Video for AV1 | NVDEC or VA-API for HEVC/AV1, Vulkan Video for AV1 | VideoToolbox for HEVC/AV1 on supported hardware |
| HEVC Main10 HLG output | Media Foundation, NVENC, Vulkan Video | VA-API, NVENC, Vulkan Video | VideoToolbox |
| AV1 Main10 HLG output | NVENC then hkaom | VA-API, NVENC then hkaom | hkaom encoder |
| Packed P010 HLG composition | CPU or Vulkan | CPU or optional Vulkan | CPU or optional Vulkan |
| [HLG to SDR preview](hlg-sdr-conversion.md) | D3D11, Vulkan or CPU | Vulkan with DMA-BUF or VkBuffer, CPU fallback | Metal IOSurface, Vulkan or CPU |
| Native H.264/HEVC NVENC input | DXGI, including SDR B-frames and HEVC HLG | EGL/CUDA import of DMA-BUF with the same formats | — |
| NVDEC playback | DXGI on a shared D3D11 device | Writable VA surface via EGL/CUDA | — |
| Vulkan AV1 playback buffer | Vulkan compute on the decoder device | Same with Vulkan composition enabled | — |
| Vulkan Video H.264/HEVC SDR and HEVC Main10 HLG encoder input | Shared Vulkan buffer via Win32 handle | Shared Vulkan buffer via opaque fd | — |
| Native AV1 encoder input (SDR and HLG) | DXGI to NVENC | DMA-BUF to VA-API or optional EGL/CUDA to NVENC | — |
| Explicit SDR hardware encoding | NVENC (H.264 / HEVC / AV1) and Vulkan Video | NVENC (H.264 / HEVC / AV1), VA-API (H.264 / HEVC / AV1) and Vulkan Video | VideoToolbox |
| Explicit SDR hardware decoding | H.264 / HEVC / AV1 via NVDEC or synchronous Media Foundation DXGI, AV1 via Vulkan Video | H.264 / HEVC / AV1 via NVDEC or VA-API, AV1 via Vulkan Video | H.264 / HEVC / AV1 via VideoToolbox on supported hardware |

The libaom SDR decoders on all three platforms round odd AV1 dimensions up to
even NV12 dimensions. They repeat the last luma column or row and keep every
4:2:0 chroma sample. For example, a 159×95 picture produces a 160×96 frame.
Linux and macOS accept source dimensions from 2 through 8192 pixels per side.

Linux VA-API decoding, HEVC/AV1 encoding and H.264 overrides require the [optional hkvaapi bridge](linux-media.md#va-api). Vulkan Video H.264 uses High profile with a driver-selected level.

Windows x64 NVDEC and NVENC for AV1, HEVC HLG or reordered H.264/HEVC require the [optional NVIDIA bridge](sdk-guide.md#nvidia-on-windows-x64). Use `ProbeVideoProviders` and `ProbeAudioProviders` to display hardware, software and automatic routes with independent results for each direction.

Use `CodecCapabilities.GetVideoEncoderOptions` to check which SDR controls the SDK accepts for a codec and backend. The provider table exposes these limits through `VideoOptions`. A driver can impose stricter limits. Test the actual settings before starting a stream.

Use `CodecCapabilities.AacEncoders` to list built-in AAC-LC rates and channels. `ProbeBitrates` opens the specified provider for each candidate bitrate. `GetHlgVideoEncoderOptions` exposes GOP, reordering and live control limits, and `ProbeHlgVideoProviders` checks default Main10 encoders and the explicit routes listed in `HlgEncoders`. Both HEVC and AV1 HLG accept keyframe requests and live bitrate changes. Rebuild hkaom for AV1 HLG on all three platforms and for keyframe requests with the default Windows SDR AV1 encoder. Drivers and native libraries can reject individual requests.

Automatic selection runs before the connection starts. Only candidates compatible with the chosen format and controls are tried. Use `MediaMixerEncoding.PreferHardware = false` for the standard route. Explicit selections are strict. On Windows use `media-foundation` for hardware H.264 and HEVC SDR or HEVC HLG. B-frame settings require a dedicated SDR factory. Recording keeps the registry selection.

Use [CodecCapabilities](sdk-guide.md#checking-codecs-and-hardware) on a worker thread (MTA on Windows) to check audio, SDR video and explicit GPU encoders. Use `HlgVideoOutput.ProbeEncoder` for Main10 output and `RtmpInput.ProbeHlgHevcDecoder` or `ProbeHlgAv1Decoder` for HLG reception. Sample data can still fail due to profile, format or size. Per-input `VideoCodecRegistry` overrides participate in Enhanced RTMP capability advertisement and SDR decoding. For explicit RTMP HLG reception, pass `CodecCapabilities.CreateHlgDecoderRegistry(backend, codec)` with `rtmpHlgPlayback: true`. Probe the selected route with `ProbeHlgDecoder(codec, backend)`, or use `ProbeHlgDecoderProviders()` for every declared hardware decoder. The SDR registry and HLG selection are independent. See [HLG examples](sdk-guide.md#av1-and-hevc-main10-hlg).

Build with `-p:HaishinKitEnableVulkan=true` on the portable target for the compositor, shaders and `VulkanVideoEncodeCapabilities.Query()`. Query reports driver profiles. Use `Query(includeMain10: true)` to include 10-bit HEVC and `HlgVideoOutput.ProbeEncoder` to test actual HLG output. A compute device can provide zero video profiles. A working video encoder also needs a supported OS and native bridge. The SDK does not install a Vulkan driver.

See [Linux modules](linux-media.md), [macOS video codecs](macos-video-codecs.md), [macOS network validation](macos-network.md) and the [SDK README](../README.md) for dependencies.

## Verification and remaining work

Run from the repository root with .NET 10. The default codec capability and session checks run without native media libraries. The SQLite test uses the OS library. The \`--srt\` check requires libsrt and tests an idle publisher after its peer disconnects. The native test needs H.264 and Opus encoding and decoding plus AAC decoding. It uses local RTMP connections for mixed audio/video and a registered VP8 test decoder.

```sh
dotnet run --project validation/codec-capabilities -c Release
dotnet run --project validation/codec-capabilities -c Release -- --native
dotnet run --project validation/platform-sessions -c Release
dotnet run --project validation/platform-sessions -c Release -- --sqlite
dotnet run --project validation/platform-sessions -c Release -- --srt
dotnet run --project validation/platform-sessions -c Release -- --native
dotnet run --project validation/managed-inputs -c Release
dotnet run --project validation/mixer-output -c Release
dotnet run --project validation/virtual-camera-output -c Release
dotnet run --project validation/scene -c Release
dotnet run --project validation/playback-cursor -c Release
dotnet run --project validation/playback-startup -c Release
dotnet run --project validation/rtmp-playback -c Release -- --video-cancellation
dotnet run --project validation/rtmp-playback -c Release -- --whep-vpx-reuse
dotnet run --project validation/desktop-codecs -c Release -f net10.0 -- --hardware-drain
dotnet run --project validation/desktop-codecs -c Release -f net10.0-windows -- --hardware-drain
dotnet run --project validation/desktop-codecs -c Release -f net10.0 -- --hardware-timing
dotnet run --project validation/desktop-codecs -c Release -f net10.0-windows -- --hardware-timing
dotnet run --project validation/windows-surfaces -c Release
dotnet run --project validation/file-media-audio -c Release
dotnet run --project validation/file-media-player -c Release
dotnet run --project validation/video-compositor -c Release
dotnet run --project validation/hlg-output -c Release
dotnet run --project validation/video-compositor -c Release -p:HaishinKitEnableVulkan=true -- --expect-vulkan
dotnet run --project validation/linux-vulkan -c Release -p:HaishinKitEnableVulkan=true
```

Run these checks locally on each target OS. CI is disabled for this private repository. Native codec, GPU and device tests need suitable hosts. A cross-build only checks compilation.

The `--video-cancellation` check exercises RTMP, SRT and WHEP with synchronous
test decoders. The WHEP cases feed AVC, VP8 and VP9 frames directly into the
decode loop without a native peer. The `--hardware-drain` check exercises
encoder state transitions without opening a GPU. Both run without a network
connection.

The `--whep-vpx-reuse` check requires the native `hkvpx` bridge. It feeds
VP8 and VP9 keyframes into WHEP and Enhanced RTMP without a peer and measures
managed allocations after warm-up. It checks VP8 color from RTMP `vpcC`,
VP9 color from the bitstream, size changes and retained frames.

The built-in libvpx, libaom and libde265 SDR decoders can reuse released
NV12 buffers when delivering directly to the SDK playback queue. The same
applies to P010 output from libaom and libde265 in Enhanced RTMP HLG
playback. The receiver checks the BT.2020 HLG format, even dimensions and
packed length before queueing a picture.

The queue keeps at most 24 spare arrays totaling at most 48 MiB, separate
from active pictures. A change in packed byte length clears the spares.
Frames returned to callers and pictures sent to custom callbacks keep
their own pixels. Packing and color conversion still run on the CPU.

When NVDEC, VA-API, VideoToolbox or Vulkan AV1 falls back to a host
picture through the GPU playback adapter, the decoder can also reuse
queue storage. This saves managed allocations. It does not remove GPU
readback or change the retention limits for GPU surfaces.
`dotnet run --project validation/gpu-handoff -c Release` simulates mixed
GPU and host delivery, including cancellation and retained callbacks.

On macOS, simulate native drain and reset failures for VideoToolbox live and
file playback and Vulkan AV1 without a GPU. The check covers input rejection,
reset retries, cancellation and disposal. Keep the test libraries separate
from the real codec bridges.

```sh
stub=$(mktemp -d)
cc -dynamiclib validation/desktop-codecs/decoder-drain-stub.c -o "$stub/libhkvt.dylib"
ln -s libhkvt.dylib "$stub/libhkvtfile.dylib"
ln -s libhkvt.dylib "$stub/libhkvulkanav1.dylib"
DYLD_LIBRARY_PATH="$stub" dotnet run --project validation/desktop-codecs -c Release -f net10.0 -- --decoder-drain
```

`--hardware-timing` checks PTS boundaries, duration precedence and mixed Vulkan
host/GPU delivery without native libraries. The default `windows-surfaces` checks
use a simulated Media Foundation transform for delayed SDR and HLG pictures,
DXGI readback, repeated and failed drains, and reset or disposal during output
callbacks.

With the platform AV1 SDR bridge on the library path, run
`dotnet run --project validation/desktop-codecs -c Release -f net10.0 -- --av1-sdr`
to check odd and even picture edges, chroma, color conversion, timestamps and
playback buffer reuse. On Linux, run
`dotnet run --project validation/linux-video -c Release` to check the same
ownership and allocation limits for libde265 HEVC.
Use `net10.0-windows` on Windows. On Linux or macOS, add `--compare-hkaom`
to test the Windows SDR adapter with the same frames. This requires a separate
`hkaom` build that exports `hkaom_decoder_next_frame` (omit `HK_AOM_HLG_ONLY`).

Run `dotnet run --project validation/desktop-codecs -c Release -f net10.0 -- --av1-timing`
with the AV1 SDR bridge and `hkaom` on the library path for AV1 SDR and HLG.
Use `--vpx-timing` with `hkvpx` for VP8 and VP9. Both checks cover frame durations,
packets without output, timestamp discontinuities, repeated drains before and
after input, and drain, reset or disposal during output. Use `net10.0-windows`
on Windows.

With the AV1 SDR bridge and `hkaom`, run
`dotnet run --project validation/mixer-output -c Release -- --av1` to check
initial and updated libaom targets for SDR and HLG, including additional SDR
tracks, repeated requests and rejected changes.

With the current `hkvpx` bridge on the library path, run
`dotnet run --project validation/rtmp-playback -c Release -- --vp9-colors`.
It compares the same VP9 keyframe across direct decoding, WHEP and Enhanced RTMP
with different matrix and range flags. On Windows or Linux, run `--vp9-legacy`
instead with an older bridge lacking `hkvpx_decoder_next_frame` to verify direct
and WHEP playback with the original limited-range BT.601 assumption.

Run `dotnet run --project validation/audio-block-converter -c Release` to check per-output PCM conversion without native dependencies.
Run `dotnet run --project validation/mixer-output -c Release -- --aac-settings` with the platform AAC encoder.
On Windows, also run `dotnet run --project validation/windows-aac-decoder -c Release` and
`dotnet run --project validation/windows-speakers -c Release -- --play-silence` on a machine with active outputs.

The codec capability test's `--native` mode needs H.264, HEVC, AAC and Opus.
On Windows and Linux, run it separately with `--unavailable` to simulate missing
GPU libraries and, on Windows, a Media Foundation access failure.
Use `--gpu nvenc H264AnnexB` or another supported backend/codec pair to check
a physical GPU. For HLG, run `validation/hlg-output` with `--encode output.obu`
for AV1 or `--hevc output.hevc` for HEVC on Windows and macOS.
On Linux, use `--vulkan output.hevc` with a compatible GPU.
Supply fresh output paths.
For HEVC/AV1 HLG encoding and reordered H.264/HEVC, see the
[Windows NVIDIA commands](sdk-guide.md#nvidia-on-windows-x64) or the
[Linux NVENC and VA-API commands](linux-media.md#hevc-main10-hlg).

Run `dotnet run --project validation/hlg-registry -c Release -- --bindings`
to check automatic and explicit HLG selection, shared probes and per-input
budgets without opening a GPU. This also checks P010 sample alignment, UV
order, padded strides and odd AV1 edges. The portable build checks HEVC
layout validation, DMA-BUF and IOSurface configurations. The Windows build
checks DXGI device selection.
Use `--software-reuse` with the native libaom bridge to measure managed
allocations for AV1 HLG in Enhanced RTMP playback after warm-up. Linux
also checks HEVC HLG with the libde265 bridge.
With Opus available, use `--loopback` for local RTMP and substitute video
decoders. Use `--auto-hevc` or `--auto-av1` to decode Main10 samples and
report the actual frame storage, including host fallback.

On Windows x64 or Linux, put the rebuilt NVIDIA bridge on the library path
and run the first hardware test below. The other two target Linux VA-API.
Pass only the routes supported by the test machine. Every named decoder must
produce a P010 frame from a tagged Main10 sample, preserve crop and timestamp,
support reset and drain, and reject PQ. The `--missing` option checks failure
with the bridges disabled.

```sh
dotnet run --project validation/hlg-hardware-decode -c Release -- nvdec/HevcAnnexB nvdec/Av1
dotnet run --project validation/hlg-hardware-decode -c Release -- vaapi/HevcAnnexB vaapi/Av1
dotnet run --project validation/linux-vaapi-encoding -c Release -- --hevc-b --av1 --av1-hlg
```

Native HDR and hardware codecs still require validation on each supported driver and device.
