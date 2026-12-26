# Optional Linux media modules

The portable .NET 10 SDK uses native APIs directly. The optional [VA-API bridge](#va-api) links to system libavcodec and libavutil. The SDK does not invoke an FFmpeg or GStreamer command-line tool. Keep the CPU mixer and OpenH264 for the default path. Build only the modules you plan to use.

## Build on Ubuntu 24.04 x64

Start at the repository root. Each build places its shared library in one directory. The first command installs common build tools. The remaining packages correspond to screen capture, PipeWire audio, software codecs and VA-API.

```sh
sudo apt install build-essential cmake pkg-config linux-libc-dev
sudo apt install libportal-dev libpipewire-0.3-dev libxcb1-dev
sudo apt install libde265-dev libaom-dev
sudo apt install libva-dev
export HK_LINUX_EXTRA_NATIVE="$PWD/obj/linux-extra"
for src in Mixer/Devices/PipeWire Mixer/Devices/Desktop Codecs/Portable Codecs/Linux; do
    cmake -S "$src/native" -B "obj/linux-build/$src" -DCMAKE_BUILD_TYPE=Release \
      -DCMAKE_LIBRARY_OUTPUT_DIRECTORY="$HK_LINUX_EXTRA_NATIVE"
    cmake --build "obj/linux-build/$src" --parallel
done
export LD_LIBRARY_PATH="$HK_LINUX_EXTRA_NATIVE${LD_LIBRARY_PATH:+:$LD_LIBRARY_PATH}"
```

For NVENC supply `-DNVENC_INCLUDE_DIR=/path/to/Video_Codec_SDK/Interface` when configuring `Codecs/Linux/native`. Use the standalone NVIDIA SDK 12.1+ header. If only VA headers are available, the module supports only VA-API. The NVIDIA driver must provide CUDA and NVENC at runtime.

The local package script `scripts/pack-local-linux.sh` picks up the optional libraries from `HK_LINUX_EXTRA_NATIVE`. System libraries stay on the host. Check distribution and licensing requirements for the selected codecs before sharing binaries.

## Camera and audio input

Install `libjpeg-dev` before configuring `Mixer/Devices/V4L2/native` for MJPEG input. The bridge tries NV12, YUYV and UYVY first. It converts baseline 8-bit single-scan YCbCr MJPEG to NV12 and skips corrupt frames. The host needs the matching libjpeg ABI for MJPEG. Raw formats still work when the library is absent.

`libhkaudio.so` uses PipeWire 0.3.64 or later directly for discovery, capture and playback. The common device list prefers PipeWire separately for inputs and outputs. PulseAudio supplies each missing direction. Select `MediaDevices.GetDefaultSpeaker(devices)` to resolve the system output at playback start, or select an individual speaker to target that device. Rebuild the native bridge for default PipeWire playback. To test with an isolated loopback on Ubuntu 24.04, install `pipewire-bin wireplumber dbus-daemon` for the test server and run these commands after building the bridge.

```sh
dotnet build validation/linux-audio -c Release
bash validation/linux-audio/virtual.sh dotnet "$PWD/validation/linux-audio/bin/Release/net10.0/LinuxAudio.dll"
```

Rebuild `libhkaudio.so` for the timed `hk_audio_write` entry point. Older
bridges use the untimed transfer. Exercise a full queue and cancellation
with the PipeWire thread loop alone, without a running sound server.

```sh
mkdir -p validation/linux-audio/bin
cc -std=gnu11 -pthread validation/linux-audio/chunks.c $(pkg-config --cflags --libs libpipewire-0.3) -o validation/linux-audio/bin/chunks
timeout 5 validation/linux-audio/bin/chunks
```

Test discovery and playback without a running sound server or an audio
device. The fixture checks which PulseAudio queries run for each combination
of PipeWire inputs and outputs. It also checks partial results and diagnostics
when one query fails. On Linux it exercises both `MediaDevices.ListDevices()`
and `MediaDevices.DiscoverEndpoints()`.

The playback checks interrupt the [speaker monitor](audio-monitor-microphones.md#device-failures)
while it waits for input, both before the first block and after silent PCM.
The check distinguishes write stalls, cancellation and disconnection, and verifies that
the provider exits and the event loop is released on its owning thread.

```sh
mkdir -p validation/linux-audio/bin
cc -std=c11 -pthread -shared -fPIC validation/linux-audio/pulse-stub.c -o validation/linux-audio/bin/pulse-stub.so
dotnet run --project validation/linux-audio -c Release -- --pulse-stub "$PWD/validation/linux-audio/bin/pulse-stub.so"
```

## Desktop input

```csharp
using HaishinKit.Mixer.Devices;

var devices = await Task.Run(MediaDevices.ListDevices);
var source = devices.FirstOrDefault(d => d.Kind == MediaDeviceKind.Screen);
if (source != null)
{
    await using var screen = MediaDeviceSession.Screen(frame =>
        Console.WriteLine($"{frame.Width} x {frame.Height}"), frameRate: 30);
    await screen.SwitchAsync(source);
    var worker = screen.Completion;
    await Task.WhenAny(worker, Task.Delay(TimeSpan.FromSeconds(15)));
    await screen.SwitchAsync(null);
    await worker;
}
```

The common device list checks module availability and session environment variables. Opening the source requires `libhkscreen.so` and a working display. X11 requires a 32-bit BGRx visual. The desktop choice captures the entire root window. For individual displays, install `libxcb-randr0-dev` before building the desktop bridge and call `MediaDevices.ListScreensAsync()` on an X server supporting RandR 1.5. See [video inputs](video-inputs.md) for the selection API. On Wayland, install an XDG ScreenCast portal backend matching your compositor. PipeWire sources must provide CPU-readable BGRx or BGRA. WSLg may lack the portal backend. A declined request or a disconnect ends the worker.

Rebuild `libhkscreen.so` to enable the [first-frame wait](video-inputs.md#first-screen-frame)
after PipeWire accepts the selected streams. The user can take time to
choose sources in the portal before this ten-second wait begins.

- `portal` requests one screen or window. Older bridges keep this picker and never consume restore tokens.
- `portal:multiple` requests up to eight monitors as one NV12 frame. The portal controls which monitors can be selected. The bridge uses compositor coordinates where available, falling back to portal order in a single row for missing or overlapping positions. The combined logical source area and the canvas each have a limit of 33,177,600 pixels.
- `DesktopCapture.SupportsPortalRestore` detects the new Wayland bridge. To remember a choice with the user's consent, set `DesktopCapture.PortalRestoreStore` to a factory providing an `IPortalRestoreStore` per request. The default is null. Store tokens privately per device ID. `Take` removes a single-use token before opening the session. `Save` receives a replacement only if issued by the portal. The portal may still prompt. For fresh selection, forget the saved choice before reopening the device. A declined session does not retry automatically.

The example requests 1280×720. For another fixed output size use `MediaDeviceSession.Screen(receive, width: 640, height: 360, frameRate: 30)`. To keep the previous Linux behavior, use `MediaDeviceSession.ScreenAtSourceSize(receive, frameRate: 30)` for source-sized frames with odd edges cropped. The SDK fits the source into the requested even dimensions with black borders. Resizing an XComposite window or changing the portal source does not change those output dimensions.

Only start capture after the user selects a source. Frames are owned NV12 buffers with sRGB transfer. Preserve the frame format when creating a VideoLayer.
The rate is an upper bound. An odd last row or column is cropped.

For the X11 desktop and individual displays, the connection attempt has a
five-second timeout. One native connection attempt can remain pending until
the server responds or disconnects. For XComposite windows, the
[ten-second first-frame wait](video-inputs.md#first-screen-frame) includes
the connection attempt. A stalled window reader keeps its slot until the
native call returns, even after cancellation or timeout.

## Virtual camera

Build `Mixer/Devices/V4L2/native` as described in the package script. With a writable v4l2loopback output configured on the host, use a timed mixer and keep the output alive for the duration of rendering.

```csharp
using HaishinKit.Mixer.Outputs;

var target = V4L2VirtualCameraConnector.ListDevices().First();
var connector = new V4L2VirtualCameraConnector(target);
await using var camera = VirtualCameraOutput.Start(mixer, connector, frameRate: 60);
await camera.Ready;
mixer.MixVideo(layers, destination, TimeSpan.Zero);
```

The worker writes tightly packed NV12 at the exact mixer dimensions. It sends
only new frames, up to the requested rate. A busy device drops the current
frame. Inspect `FramesWritten`, `FramesDropped` and `LastError` after the worker
has processed the frame. See [shared virtual camera output](virtual-camera-output.md#linux-v4l2-loopback)
for restart, cancellation and the original synchronous API. Provision the kernel
module separately. The SDK never creates device nodes or installs a driver.

## HEVC and AV1

`libhkvideo_av1.so` uses libaom for AV1 SDR encoding and decoding. `libhkde265.so` uses system libde265 for HEVC SDR and Main10 HLG playback only. Include `libde265.LICENSE` when distributing the bridge. HEVC publishing requires VA-API, NVENC or Vulkan Video. HEVC uses Annex B and AV1 uses low-overhead OBUs. Sequence headers are in-band. Use HEVC over Enhanced RTMP or SRT and AV1 over Enhanced RTMP.

```csharp
var settings = new MediaMixerEncoding { VideoCodec = VideoStreamCodec.HevcAnnexB };
using var output = MediaMixerOutput.StartPublishing(mixer, destinationUrl, settings);
```

For AV1, use the URL overload to derive RTMP configuration from the first keyframe. Applications that provide a custom transport must handle in-band configuration. The Avalonia sample supports `--smoke --hevc` and `--smoke --av1`.

For HEVC B-frames, explicitly select NVENC or VA-API. Automatic GPU selection requires zero B-frames.

### HEVC Main10 HLG

For Enhanced RTMP(S), select `VideoStreamCodec.HevcAnnexB` in `HlgVideoOutput` and pass its registry to the corresponding mixer output. Supply tightly packed limited-range BT.2020 HLG P010 frames. Automatic publishing tries VA-API, NVENC and Vulkan Video. Startup fails if no compatible encoder is available. Use `CodecCapabilities.ProbePublishingEncoder` to check the automatic path.

To validate playback with a known Main10 stream, place `libhkde265.so` on the library search path and run `dotnet run --project validation/linux-hevc-hlg -c Release -- --rtmp`. The RTMP test also requires Opus.

To require HEVC or AV1 Main10 hardware encoding, select a backend explicitly. Use an
updated `libhkvideo_hw.so` for NVENC on the selected GPU (CUDA device zero by default) or
[`libhkvaapi.so`](#va-api) with `hevc_vaapi` or `av1_vaapi` on the selected render node. The GPU
and driver must support 10-bit encoding. Check the exact settings on a worker.

```csharp
var codec = VideoStreamCodec.HevcAnnexB; // or VideoStreamCodec.Av1
var settings = new VideoEncoderSettings(1280, 720, 30, 4_000_000);
var hardware = "nvenc"; // or "vaapi"
var probe = HlgVideoOutput.ProbeEncoder(codec, settings, hardware);
if (!probe.Available) throw new NotSupportedException("Main10 HLG unavailable.", probe.Error);
using var output = new HlgVideoOutput(settings.Width, settings.Height, codec,
    VideoCompositorMode.Auto, hardware);
```

Use `output.Registry` for the matching mixer output. The encoder accepts packed P010 or compatible VA-API surfaces and checks Main10 HLG signaling in keyframes. Keep `MaxBFrames`
at zero. AV1 publishing derives the RTMP configuration from a separate test
keyframe before opening the live encoder. The standard AV1 route uses hkaom. Linux HEVC encoding requires a compatible GPU. Explicit hardware selection never falls back to
software. VA-API bitrate changes temporarily require a second session.

Use `--missing` to check that an unavailable bridge fails the request. Run the
matching hardware test to check timestamps, forced keyframes, bitrate changes
and drain. The first option on each line requires HEVC, the second AV1.
Omit options for codecs unavailable on your device.

```sh
dotnet run --project validation/linux-hardware-hlg -c Release -- nvenc nvenc-av1
dotnet run --project validation/linux-hardware-hlg -c Release -- vaapi vaapi-av1
```

## Hardware encoding

Register a factory before creating the encoder. Use a dedicated registry for per-session selection, or register on `VideoCodecRegistry.Shared` to use it with the URL-based mixer output. Passing the factory identifier explicitly requires the selected backend. Omitting it permits software fallback when probing fails.

```csharp
using HaishinKit.Codecs;
using HaishinKit.Codecs.Linux;
using HaishinKit.Streaming;

var registry = new VideoCodecRegistry();
registry.RegisterEncoder(new LinuxHardwareVideoEncoderFactory("nvenc"));
using var encoder = registry.CreateEncoder(VideoStreamCodec.H264AnnexB,
    new VideoEncoderSettings(1280, 720, 30, 4000000), "nvenc");
```

`libhkvideo_hw.so` supports NVENC on the selected GPU (CUDA device zero by default) for H.264, HEVC and AV1 where available. The `vaapi` factory supports H.264 up to Level 5.2 on the selected render node. Availability depends on the driver and device. To require NVENC in validation, run `dotnet run --project validation/linux-hardware -- nvenc/H264AnnexB nvenc/HevcAnnexB --decode` with both software decoder modules available.

Rebuild `libhkvideo_hw.so` to use NVENC H.264 Baseline (66), Main (77),
High (100), an explicit level IDC, or up to four consecutive B-frames.
The default, no-override route retains the original ABI. For reordering use
Main or High and set `VideoEncoderIdentifier` on the mixer encoding to
`CodecCapabilities.GetBFrameEncoder(VideoStreamCodec.H264AnnexB, "nvenc")`'s
factory identifier. Probe the actual settings first. A device may accept
fewer B-frames. The encoder returns presentation timestamps in decode order,
leaving DTS inference to RTMP or SRT. Always consume `Drain()` at end of input.
Run `dotnet run --project validation/linux-hardware -- --nvenc-avc --decode`
to require NVENC H.264 profiles, level 3.2, B-frames and a software decode roundtrip.

For reordered SDR HEVC, request `CodecCapabilities.GetBFrameEncoder(VideoStreamCodec.HevcAnnexB, backend)`
and pass its factory identifier to the matching hardware registry. The SDK limits
NVENC to four B-frames and VA-API to 16. Use a GOP of at least three, leave AVC
profile and level unset and drain the encoder before closing. Rebuild the bridges
to enable HEVC reordering. Test the selected route with
`dotnet run --project validation/linux-hardware -c Release -- --nvenc-hevc --decode`
or replace `--nvenc-hevc` with `--vaapi-hevc`. The roundtrip requires libde265.

For VA-API, default H.264 continues to use the direct libva implementation.
HEVC Main, AV1 and H.264 with profile, level or B-frame overrides use the optional
`libhkvaapi.so` [build below](#va-api). The system libavcodec must include
`hevc_vaapi`, `av1_vaapi` or `h264_vaapi` for the chosen codec. The selected device must support the profile
and constant bitrate encoding. Use even NV12 dimensions and 1–240 fps.
Explicit H.264 levels limit the frame size, macroblock rate and target bitrate,
including live bitrate changes. The SDK uses the Main VCL bitrate limit unless
High is explicitly selected. Profile 66 requests Constrained Baseline. For H.264 reordering select Main
or High and a GOP of at least three. The SDK accepts a maximum of 16 B-frames.
Use the `vaapi` factory identifier and call
`CodecCapabilities.ProbeEncoder(codec, settings, "vaapi")` before publishing.
A short test stream checks for actual reordering on the device.
Changing bitrate opens another session before flushing the original encoder.
Drivers with limited concurrent sessions may reject the request.
Pass delayed packets from `Drain()` to the transport before disposal.

To require HEVC output run
`dotnet run --project validation/linux-hardware -- vaapi/HevcAnnexB`.
To require all three AVC profiles, level 3.2 and two B-frames for Main/High run
`dotnet run --project validation/linux-hardware -- --vaapi-avc`.
Add `--decode` to check playback with the corresponding software decoder.

Use `dotnet run --project validation/linux-vaapi-encoding -c Release -- --hevc-b --av1`
to require reordered HEVC and AV1 SDR on a VA-API device.

## Hardware decoding

To receive progressive HEVC or AV1 Main10 HLG in P010, select `"nvdec"` or
`"vaapi"` with `CodecCapabilities.CreateHlgDecoderRegistry(backend, codec)`.
Pass this registry and `rtmpHlgPlayback: true` to your RTMP playback or
listener session. Rebuild the respective bridge for `hk_nvdec_create_hlg`
or `hk_va_decoder_create_hlg`. The SDK requires limited-range BT.2020 HLG
4:2:0. Use the [hardware validation commands](desktop-platform-support.md#verification-and-remaining-work)
to check a specific driver. The following SDR examples use a separate registry.

### VA-API

The optional `libhkvaapi.so` bridge uses the system libavcodec and libavutil
libraries and libva. The default render node is `/dev/dri/renderD128`. The process needs permission to open
the render node. To choose another GPU, set `HAISHINKIT_VAAPI_DEVICE` to a path
such as `/dev/dri/renderD129` before starting the process. Rebuild both
`libhkvaapi.so` and `libhkvideo_hw.so` for non-default devices. The selection
is shared by VA-API decoding, composition, imports and encoding. See
[GPU surfaces](video-surfaces.md) for diagnostics and native HLG support.
An explicit `GpuVideoDevices.TrySelect(id)` overrides the environment setting.
For optional mixed HLG and mask composition, install the OpenCL headers
(including `CL/cl_va_api_media_sharing_intel.h`) before configuring CMake.
At runtime the optional path loads `libOpenCL.so.1` and requires GPU support for
`cl_intel_va_api_media_sharing` on the same VA display. The bridge checks the
shared plane layouts and pixel values before use. VPP and packed fallback remain available.

Rebuild `libhkvaapi.so` to use NV12 with separate Y and UV DMA-BUF objects.
The SDK opts in via `hk_va_surface_enable_split_nv12`. Older bridges can still
use single-object NV12 and their existing P010 paths. Each supported export has
one DRM layer with two planes. For two objects the offsets are relative to the
corresponding object. Check `frame.Layout.IsValidFor(frame.UVObject)` and use
`Export(0)` and `Export(1)` when `UVObject` is present. Update both peers
before sending split NV12 over a Unix sequenced-packet socket.

With `-p:HaishinKitEnableVulkan=true`, a VA scene that cannot use VPP or OpenCL can
also use Vulkan compute on the same render node. Use an hkvaapi bridge with the
VA surface writer. A masked color check must pass before use. Check
`VideoCompositor.UsedVulkanDmaBuf` after `TryComposeGpu`.

- Single-object NV12 and P010 require a two-plane Vulkan format with an
  importable explicit DRM modifier.
- Separate Y and UV objects on input or output need compatible one-plane
  DRM modifiers for R8 and RG8 (NV12) or R16 and RG16 (P010). The modifiers,
  pitches and offsets may differ. UV offset and pitch must be multiples of
  two bytes for NV12 and four for P010. Split output requires a 64-bit process
  and a DMA-BUF that reports its size via `lseek`.

Extra compression planes, incompatible modifiers or failed imports leave
packed composition available. Run `dotnet run --project validation/linux-surfaces
-p:HaishinKitEnableVulkan=true` to check import geometry without a GPU. With
an OpenCL-free VA bridge, append `-- --vpp --require-vulkan` for NV12 or
`-- --p010 --require-vulkan` for mixed HLG. On drivers exporting separate
objects, use `-- --vpp --require-vulkan-split` for NV12 or
`-- --p010 --require-vulkan-split` for P010 to require split input and
output and compare the mixed pixels with CPU composition.

Install a VA driver for the GPU. This path requires no FFmpeg
executable. Existing software and NVIDIA paths do not load this bridge.

```sh
sudo apt install build-essential cmake pkg-config libva-dev libavcodec-dev libavutil-dev
cmake -S Codecs/Linux/vaapi -B build/vaapi -DCMAKE_BUILD_TYPE=Release
cmake --build build/vaapi
export LD_LIBRARY_PATH="$PWD/build/vaapi${LD_LIBRARY_PATH:+:$LD_LIBRARY_PATH}"
```

```csharp
var codec = VideoStreamCodec.H264AnnexB;
var probe = CodecCapabilities.ProbeDecoder(codec, "vaapi");
if (!probe.Available) throw new NotSupportedException("Unavailable VA-API decoder.", probe.Error);
var registry = CodecCapabilities.CreateHardwareDecoderRegistry("vaapi", codec);
await using var input = StreamSessionFactory.CreatePlaybackSession(url, videoCodecs: registry);
await input.ConnectAsync();
```

The probe checks VA-API hardware decoding support in the codec library and opens a
VLD configuration for an 8-bit 4:2:0 profile. The selected stream still needs a
compatible profile and resolution. H.264 and HEVC take Annex B access units.
AV1 takes low-overhead OBUs and needs the native `av1` decoder with VA-API
support and AV1 Profile 0 in the driver. The selected codec requires hardware
throughout playback, including on format changes. Other codecs keep their
defaults. The SDK downloads progressive SDR frames into owned NV12 buffers
and normalizes BT.601/709 and full/limited range. The SDR route rejects
interlaced, 10-bit and HDR sources.

With software encoders installed for test input, require only the routes
supported by the test GPU. For a GPU supporting all three use
`dotnet run --project validation/linux-hardware-decode -- vaapi/H264AnnexB vaapi/HevcAnnexB vaapi/Av1`.
The validator checks timestamps, pixel layout, reset, drain and frame lifetime.
Without arguments unavailable routes are skipped.

### NVDEC

For direct NVDEC playback and NVENC input, see [GPU selection and playback](video-surfaces.md#nvdec-and-vulkan-av1-playback).
Build the NVIDIA bridge with EGL headers and rebuild hkvaapi for writable DMA-BUF surfaces.

For NVDEC, configure `Codecs/Linux/native` with `-DNVDEC_INCLUDE_DIR=/path/to/include/ffnvcodec` pointing to the standalone nv-codec-headers directory containing `dynlink_nvcuvid.h`. The driver supplies `libcuda.so.1` and `libnvcuvid.so.1`. The default SDR factory copies the decoded output to CPU-accessible NV12. An explicit GPU selection resolves the CUDA device by PCI address. It accepts progressive 8-bit SDR 4:2:0 H.264, HEVC and AV1 where supported by the GPU.

```csharp
using HaishinKit.Codecs;
using HaishinKit.Streaming;

var registry = new VideoCodecRegistry();
registry.Register(new NvdecVideoDecoderFactory());
await using var input = StreamSessionFactory.CreatePlaybackSession(url, videoCodecs: registry);
await input.ConnectAsync();
```

The registry selects software when NVDEC is unavailable during probing. A stream that fails after selection produces a decoder error. To require hardware in the validation app, build the software encoders for test input and run `dotnet run --project validation/linux-hardware-decode -- nvdec/H264AnnexB nvdec/HevcAnnexB nvdec/Av1`.

## Vulkan composition

Use `-p:HaishinKitEnableVulkan=true` when building the SDK source and referencing app. The `validation/linux-vulkan` project covers NV12 composition and HLG P010. Pass an instance of `HaishinKit.Mixer.Graphics.VulkanVideoCompositor` to the mixer and dispose it after rendering. The optional build requires Silk.NET.Vulkan and a Vulkan loader with a compute-capable driver.
