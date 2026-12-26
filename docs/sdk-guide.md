# HaishinKit.net SDK guide

[Overview](../README.md) · [Platform support](desktop-platform-support.md) · [Native dependencies](nuget-native.md)

Run the commands below from the repository root unless a section specifies another directory.

- [Packages](#packages), [desktop examples](#desktop-examples) and [building from source](#building-from-source)
- [Camera and audio devices](#camera-and-audio-devices), [desktop capture](#desktop-and-window-video) and [Android over USB](#android-screen-and-device-audio-over-usb)
- [RTMP and RTMPS](#rtmp-and-rtmps), [SRT](#srt-on-windows) and [WHIP and WHEP](#whip-and-whep)
- [Codecs and hardware](#checking-codecs-and-hardware), [encoding](#audio-and-video-encoding) and [mixing](#audio-and-video-mixing)
- [Scene files](#portable-scene-files), [text and images](#text-image-and-asset-layers), [WebView and Lottie](#webview-and-lottie-layers) and [PAG](#pag-animation-layers)
- [Session lifecycle and mixer inputs](#session-lifecycle-and-mixer-inputs)
- [Generate the API reference locally](#generate-the-api-reference-locally)

## Packages

See [GitHub Releases](https://github.com/HaishinKit/HaishinKit.net/releases) for versions and
[the release guide](releasing.md) for the NuGet publishing process.

Choose [streaming protocols](streaming-packages.md) and [software codecs](codec-packages.md) independently.
Install `HaishinKit.Streaming` and call `StreamingProtocols.RegisterAll()` at startup for all transports,
or install only the providers you use. The base `HaishinKit` package keeps mixing, recording and session contracts.

### Screen objects

A `ScreenObject` is a layer placed in a scene. Call `CreateScreenObject` on a source to
position it. Install the animation packages individually or use `HaishinKit.ScreenObjects.All`
to get all the visual renderers together.

| API | NuGet package |
| --- | --- |
| `ScreenObject`, `ScreenPlacement`, `ScreenFrame` | [HaishinKit](packages/HaishinKit.md) |
| `PagScreenObject`, `PagDecoder`, `PagFrameSource` | [HaishinKit.ScreenObjects.Pag](packages/HaishinKit.ScreenObjects.Pag.md) with host-provided libpag |
| `LottieScreenObject`, `LottieAsset`, `SkottieSource` | [HaishinKit.ScreenObjects.Lottie](packages/HaishinKit.ScreenObjects.Lottie.md) for browser-free playback |
| `TextScreenObject.Render`, `ImageScreenObject.Load`, `WebViewScreenObject.Open` and both animation packages | [HaishinKit.ScreenObjects.All](../Mixer/Screens/All/PACKAGE.md) |

The published `0.1.0-preview.2` release predates these packages. To upgrade, replace
`HaishinKit.VisualSources` with `HaishinKit.ScreenObjects.All`. If you used PAG or Lottie
from the core SDK alone, add the matching package. Rebuild the app with matching
SDK versions. Type names and namespaces stay the same.

See the [base package quick start](packages/HaishinKit.md), [native setup by platform](nuget-native.md) and [local package checks](nuget-packages.md).

## Desktop examples

Windows, Linux and macOS use the same [Avalonia application](../exsample/Desktop.csproj) and MVVM views.
The [studio guide](../exsample/README.md) covers scene editing, independent publishers,
RTMP(S), SRT, WHIP/WHEP, local recording and codec diagnostics. Use .NET 10.

| Platform | Launch | Recording |
| --- | --- | --- |
| Windows | `dotnet run -c Release --project exsample` | H.264 MP4 with optional AAC |
| macOS | `bash exsample/run-macos.sh` | H.264 MP4 with optional AAC |
| Linux / WSLg | `bash exsample/run.sh` after [Linux setup](../exsample/README.md#linux-setup) | H.264 / Opus MPEG-TS |

The macOS sample uses the existing UI with [VideoToolbox H.264/HEVC encoding and decoding](macos-videotoolbox.md) and AVAudioConverter AAC-LC encoding.
Software VP8, VP9 and AV1 publishing and playback use libvpx/libaom and Enhanced RTMP.
AAC-LC encoding and decoding are available. See [macOS setup and limits](macos-platform.md).

To try RTMP without a server, select **配信 → ローカルで送受信**. The sample sends the current
scene to a loopback listener and opens **視聴** with playback muted. It uses the first
output's codec settings and keeps its original URL. **送受信を停止** ends the test.
For manual tests, start **視聴 → RTMP ローカル待ち受け** and publish to the same port.
Use RTMPS for remote publishing. URLs can contain stream keys, so avoid sharing screenshots with keys.

The [desktop sample](../exsample/README.md) also includes speaker selection and NVDEC diagnostics on Windows and Linux.
Use `--studio-smoke` for a full studio check or `--smoke` for the local RTMP test.
On Windows, add `--` before the arguments passed to the app through `dotnet run`.

## Android screen and device audio over USB

`HaishinKit.Mixer.Devices.Android.AndroidUsbCapture` supplies decoded screen frames and stereo 48 kHz PCM to the mixer on Windows and Linux. Start Android Platform-Tools' ADB server, connect and authorize a USB device, then call `ListDevicesAsync`. Read the official scrcpy-server 5.0.1 with `ReadServer`, and pass a selected authorized device and the verified server to `Start` on a new capture. Use `GetVideo` and `CreateAudio` as scene sources and dispose the capture when finished. The default decoder comes from the platform codec registry. Linux needs the SDK's OpenH264 bridge or another registered H.264 decoder.

The SDK connects to an existing local ADB server and uses the selected USB transport. Host tools and drivers are installed separately. Endpoint, session and codec behavior can be tested with the [loopback validation](../validation/android-usb/README.md).

## Requirements

| Component | Requirement |
| --- | --- |
| Platform | Windows or Linux; macOS (portable target) |
| Development | .NET 10 SDK |
| Target framework | `net10.0-windows` or `net10.0` |

Native dependencies vary by feature. See the sections below for setup.

## Building from source

### 🔧 Build

Run this command from the directory that contains `HaishinKit.csharp.csproj`.

```powershell
dotnet build HaishinKit.csharp.csproj
```

### 🔧 Example app

Use the [Avalonia sample](../exsample/README.md) for a local RTMP test with built-in test signals.

### Linux SDK build

```sh
dotnet build HaishinKit.csharp.csproj -c Release -f net10.0
dotnet build Streaming/All/HaishinKit.Streaming.csproj -c Release -f net10.0
```

The first command builds the base SDK with MPEG-TS reading, writing and recording,
CPU video/audio mixing, PAG animation bindings, playback buffers, portable scene files,
the Kotlin-compatible SQLite recording reader and RNNoise bindings.
The second builds all streaming providers, including RTMP/RTMPS, SRT and WebRTC with WHIP/WHEP.

For Linux software codecs, reference the [individual provider projects](codec-packages.md)
and call their registration methods before use. For OpenH264, FDK-AAC, Opus, VP8/VP9,
AV1 and HEVC together, reference `Codecs/All/HaishinKit.Codecs.csproj` and call
`HaishinKit.Codecs.SoftwareCodecs.RegisterAll()` at startup.

The managed build does not require native libraries. For use on Linux,
make the libraries needed by your feature available to the dynamic loader.
The imports look for `libsrt.so`, `libopus.so`, `libhkopenh264.so`, `libfdk-aac.so.2`, `libdatachannel.so`,
`libsqlite3.so`, `libhkvpx.so`, `libhkrnnoise.so`, and `libpag.so` (with the C API enabled). Distribution packages
may supply the unversioned names in development packages. SRT statistics
support the 496-byte counter layout in libsrt 1.5.6 and 1.5.7. Other versions return unavailable counters.

Build the VP8/VP9 shim with CMake and the system libvpx development files:

```sh
cmake -S Codecs/Vpx/native -B build/hkvpx
cmake --build build/hkvpx
```

The Windows target also includes Media Foundation and Windows capture APIs. Both targets support SQLite diagnostic recording and export.

### Optional Linux media modules

See [Linux media modules](linux-media.md) for screen sharing, virtual camera output,
Vulkan composition, VA-API and NVENC encoding, NVDEC and VA-API decoding, and HEVC and AV1 playback and publishing.
The default capture and H.264 paths work independently of those modules.

### Multitrack publishing and playback

[Use one session for multiple tracks](multitrack.md) with Enhanced RTMP v2, MPEG-TS over SRT or WHIP video simulcast. The default remains one video and one audio track.

### Mixer namespace migration

The mixer and playback APIs now use the top-level namespaces `HaishinKit.Mixer`
and `HaishinKit.Playback`. Remove the `Media.` segment in imports and qualified
names, including subnamespaces such as `HaishinKit.Mixer.Screens`. Update
reflection-based type names and rebuild applications and libraries that use these APIs.
The internal timestamp buffer for published samples lives in `HaishinKit.Streaming`.

### Microphone noise suppression

Import `HaishinKit.Mixer.Audio` to use `RnnoiseProcessor`. Applications using the former
`HaishinKit.Rnnoise` namespace must update their imports and rebuild. The native library
is still `hkrnnoise` and its [build files](../Mixer/Audio/Rnnoise/native) moved with the processor.

Use one processor per continuous 48 kHz PCM16 mono or stereo input. Both filtered and
bypassed audio have a 30 ms delay. Keep calling `Process` with `bypass: true` to keep
the filter ready while noise suppression is off.

### Desktop and window video

Use the Windows target on Windows and net10.0 on macOS or Linux. Discover sources on a worker and keep the selected MediaDevice instance. Window IDs are temporary. Do not reconstruct a window from a saved ID. Listing does not request screen access.

```csharp
using HaishinKit.Mixer.Devices;

var sources = await MediaDevices.ListScreensAsync();
// Present sources in the UI and pass the selected item to SwitchAsync.
await using var screen = MediaDeviceSession.Screen(frame =>
    Console.WriteLine($"{frame.Width} x {frame.Height}"), 1280, 720, 30);
if (sources.Count > 0)
{
    await screen.SwitchAsync(sources[0]); // Example only, use the user's selection.
    var worker = screen.Completion;
    await Task.WhenAny(worker, Task.Delay(TimeSpan.FromSeconds(10)));
    await screen.SwitchAsync(null);
    await worker;
}
```

Callbacks run on a worker with owned NV12 video frames. Switch or dispose outside the callback. The requested rate is a maximum. Observe Completion for capture errors, including cancellation in the macOS picker. Audio is separate.

- Windows 10 version 1903+ uses Windows Graphics Capture and Direct3D 11. The desktop source composites all monitors in their physical layout. Choose a `ScreenTargetKind.Display` device to capture one monitor. A window source captures only the selected window, even when covered. Unsupported systems list no screen sources. Protected content may be blank. A source-sized desktop follows monitor layout changes. Reconnect fixed-size desktops after layout changes and window sessions after minimizing. Frames are read back to CPU memory for scaling and NV12 conversion. Static sources may not issue another callback until their content changes.
- macOS 14+ requires a GUI host with a running main loop. Build the Swift bridge with Xcode 15+ and place libhkscreenmac.dylib beside the application. The system picker supports one active sharing session. Reopen it to change the source.
- Linux uses libhkscreen.so from Mixer/Devices/Desktop/native for Wayland (XDG portal and PipeWire) or X11 desktop capture. `ListScreensAsync()` adds individual X11 monitors with RandR 1.5 and an xcb-randr build of libhkscreen.so. The optional libhkx11.so from Desktop/X11Window/native enables XComposite window discovery. ListScreens() omits both optional scans. The explicit width and height overload returns the requested even size with the source centered and its aspect ratio preserved. The overload without dimensions now requests 1280×720 on all platforms. Use `MediaDeviceSession.ScreenAtSourceSize(receive, frameRate)` to follow source size changes on all three platforms. See [capture sizing](video-inputs.md).

```sh
xcrun swiftc -swift-version 5 -O -emit-library -module-name HKScreenMac Mixer/Devices/Desktop/macOS/Capture.swift Mixer/Devices/Desktop/macOS/ScreenSize.swift -o libhkscreenmac.dylib
dotnet run --project validation/screen-session
# Opt-in Windows checks. The window test opens two synthetic windows.
dotnet run --project validation/screen-session -- --window
dotnet run --project validation/screen-session -- --desktop
```

### Camera and audio devices

Use `HaishinKit.Mixer.Devices` to enumerate endpoints on a worker thread. The [Avalonia example](../exsample/README.md#linux-setup) switches live inputs and sends received PCM to a selected speaker. See [local Linux x64 packages](linux-package.md) for native dependencies.

```csharp
using HaishinKit.Mixer.Devices;

var devices = await Task.Run(MediaDevices.ListDevices);
var cameras = devices.Where(d => d.Kind == MediaDeviceKind.Camera).ToArray();
if (cameras.Length > 0)
{
    await using var camera = MediaDeviceSession.Camera(frame =>
        Console.WriteLine($"{frame.Width} x {frame.Height}"));
    await camera.SwitchAsync(cameras[0]);
    await Task.WhenAny(camera.Completion, Task.Delay(3000));
    var worker = camera.Completion;
    await camera.SwitchAsync(null);
    await worker; // Observe device errors.
}
```

- Switch to another listed device of the same kind from outside the callback. Switching waits for the previous worker to stop. The new worker opens asynchronously. Observe its `Completion` for failures.
- Camera callbacks receive owned NV12 frames. On Linux the V4L2 bridge supports single-planar MMAP capture in NV12, YUYV, UYVY and optionally MJPEG via libjpeg. The driver may negotiate a different size or rate.
- `MediaDeviceSession.Microphone` delivers owned stereo PCM16 arrays at 48 kHz. `MediaDeviceSession.Speaker` requests the same format on Linux. A blocking provider must observe the supplied cancellation token. PipeWire uses the optional `libhkaudio.so` bridge to libpipewire, with PulseAudio filling in missing input or output devices independently. Use `MediaDevices.GetDefaultSpeaker(devices)` to select the system output at playback start.
- The Windows target uses Media Foundation for camera and microphone input. Use the host renderer for Windows audio output.

### Publishing mixed media on Linux

Use the portable `HaishinKit.Mixer.MediaMixerOutput` to publish NV12 and PCM16
over RTMP(S), SRT or WHIP. On Ubuntu 24.04 the H.264 path needs the system OpenH264
development files and the SDK shim. Choose `libopus-dev` for Opus or
`libfdk-aac2` for AAC-LC. SRT also needs `libsrt.so`. Neither the codec
bindings nor the [Avalonia sample](../exsample/README.md#linux-setup) launch FFmpeg or GStreamer.

```sh
sudo apt install build-essential cmake pkg-config libopenh264-dev libopus-dev libfdk-aac2
cmake -S Codecs/OpenH264/native -B build/hkopenh264 -DCMAKE_BUILD_TYPE=Release
cmake --build build/hkopenh264
export LD_LIBRARY_PATH="$PWD/build/hkopenh264${LD_LIBRARY_PATH:+:$LD_LIBRARY_PATH}"
```

Create and dispose the output on the same worker thread that calls the
timestamped mixer methods. Calls apply network backpressure synchronously.
Here `frames` supplies 30 fps NV12 frames with 1,600 stereo PCM sample pairs
per frame. The mixer output buffers audio into codec-sized packets.

```csharp
using HaishinKit.Mixer;
using HaishinKit.Mixer.Audio;
using HaishinKit.Mixer.Video;
using HaishinKit.Streaming;

static void Publish(IEnumerable<(byte[] Nv12, short[] Pcm)> frames, CancellationToken token)
{
    var mixer = new MediaMixer(640, 360, null, new MixerAudioFormat(48_000, 2));
    using var output = MediaMixerOutput.StartPublishing(mixer, "rtmp://127.0.0.1:1935/live/test",
        new MediaMixerEncoding(AudioCodec: AudioStreamCodec.AacRaw), token);
    var canvas = new byte[mixer.VideoFrameBytes];
    var audio = new short[3_200];
    long index = 0;
    foreach (var frame in frames)
    {
        var pts = TimeSpan.FromTicks(index++ * TimeSpan.TicksPerSecond / 30);
        mixer.MixVideo([new VideoLayer(frame.Nv12, 640, 360, 0, 0, 640, 360)], canvas, pts);
        mixer.MixAudio([new AudioTrack(frame.Pcm, 2)], audio, pts);
    }
}
```

The default audio codec is Opus. Windows uses Media Foundation on an MTA
thread for H.264 and AAC-LC. WHIP requires Opus at 48 kHz.
See [migrating mixer publishers](#migrating-mixer-publishers) for session ownership.

For local files, [QueuedMediaRecording](queued-media-recording.md) uses the
same encoder pipeline on a dedicated worker. Choose `MediaRecordingContainer.Mp4`
for a conventional H.264/AAC MP4 on Windows, Linux or macOS. Fragmented MP4
and MPEG-TS are separate choices. The recording owns no network connection.

For direct encoding, `VideoCodec.CreateEncoder(VideoStreamCodec.H264AnnexB, settings)`
uses the Linux `openh264` fallback after registered factories. It accepts tightly
packed, even-sized NV12 at 1–60 fps. Set `H264Profile` on `VideoEncoderSettings`
or `MediaMixerEncoding` to 66 (Baseline), 77 (Main) or 100 (High). The default
is Baseline with automatic level selection. Set `H264Level` to a level IDC
such as 32 for 3.2. Rebuild the OpenH264 bridge for explicit levels,
Main, High or 31–59 fps. Each emitted sample is an owned Annex B access unit with no B-frames.
Rate control can skip frames. `RequestKeyFrame()` and `SetTargetBitrate(...)`
also work during a publication.

All three targets can encode AAC-LC at 44.1 or 48 kHz in mono or stereo.
Feed 1,024 PCM16 frames per access unit. For example, on a single worker
thread (MTA on Windows):

```csharp
var settings = KotlinCompatibilityProfile.AacEncoderSettings with { Bitrate = 96_000 };
using var encoder = AudioCodec.CreateEncoder(AudioStreamCodec.AacRaw, settings);
using var decoder = AudioCodec.CreateAacDecoder(encoder.GetStreamFormat().DecoderConfiguration.Span);
```

The Kotlin preset requests 44.1 kHz mono at 64 kbps. The example explicitly
selects 96 kbps because the Windows transform can reject 64 kbps. Raw AAC-LC
decoding preserves the coded channels and returns stereo playback PCM at the
coded rate. `AudioCodec.AacSampleRates` lists the indexed rates from 8 to 96 kHz.
Windows uses Media Foundation for 44.1/48 kHz encoding and up to 48 kHz decoding.
Other Windows rates need optional FDK-AAC 2.x (`libfdk-aac-2.dll`). macOS uses
AVAudioConverter, with optional `libfdk-aac.2.dylib` for encoding above 48 kHz.
Probe the intended channels, rate and bitrate before publishing. Use `Reset()`
after a discontinuity. Live inputs retain their existing rate restrictions.

For a 48 kHz stereo program, `MixerAudioBlockConverter` converts consecutive
20 ms PCM16 blocks to any indexed AAC rate and channel count. Use one instance per
destination. Consume the returned span before converting the next block.
Use the same format when constructing the destination mixer.

On Linux, `AudioCodec.CreateEncoder(AudioStreamCodec.AacRaw, settings)` uses
`fdk-aac` by default. Feed 1,024 interleaved PCM16 samples per channel and pass
`GetStreamFormat().DecoderConfiguration.Span` to `AudioCodec.CreateAacDecoder`.
The direct AAC-LC codec supports standard indexed rates from 8 to 96 kHz,
mono or stereo. Playback over RTMP or SRT accepts 8 to 48 kHz and produces
48 kHz stereo. The FDK library is loaded from the system and is not bundled.

### Linux SRT playback

The portable target's `SrtListener` uses the existing native SRT connection and
managed MPEG-TS demuxer. Linux supports Annex B H.264
using limited-range BT.601 with Opus or ADTS AAC-LC in a single MPEG-TS program. The prototype
uses one active SPS/PPS pair and does not interpret other H.264 color metadata. `IStreamPlayback.GetVideo()` returns NV12
at the decoded dimensions. `GetAudio(firstSample, samplesPerChannel)` returns
48 kHz interleaved stereo PCM16. The application supplies its renderer and
audio output.

The `VideoCodec` and `AudioCodec` decoding sessions own their codec backends.
SRT passes H.264 access units and Opus packets to these sessions and handles
MPEG-TS timestamps and Opus packet trimming at the transport layer.
`AudioCodecRegistry.Shared` selects the Opus decoder for SRT, with libopus
as the default. An SRT Opus decoder must output 48 kHz stereo PCM.

SRT H.264 playback selects a decoder through `VideoCodecRegistry.Shared` (or
an isolated registry passed to the listener constructor). Register an
`IVideoDecoderFactory` before playback to override the platform decoder.
The first available registration for H.264 Annex B wins, with Media Foundation
on Windows and OpenH264 on Linux as the defaults. Transport codec support is
independent of registration.

Build the OpenH264 binding against your system's OpenH264 headers and library:

```sh
cmake -S Codecs/OpenH264/native -B build/hkopenh264
cmake --build build/hkopenh264
```

Make `libhkopenh264.so`, `libopenh264`, `libsrt.so`, and `libopus.so` available
to the loader. The SDK does not bundle any of these libraries. Consult
[OpenH264's BSD license](https://github.com/cisco/openh264/blob/master/LICENSE)
and the [terms for Cisco's binary](https://www.openh264.org/BINARY_LICENSE.txt)
when choosing a distribution strategy.

### Linux RTMP playback

On Linux, `HaishinKit.Streaming.Rtmp.RtmpInput` receives AVC H.264 with
AAC-LC or Enhanced RTMP Opus. Use `Play` for RTMP(S) or `Listen` for a local publisher.
H.264 uses `VideoCodecRegistry.Shared` by default, with OpenH264 as its
platform fallback. Pass a registry to the input constructor to select from
application registrations. Opus uses libopus. The OpenH264 shim and its system
dependency are the same as for SRT playback above. The [optional Linux video module](linux-media.md) adds SDR HEVC to RTMP
and SRT, and AV1 to Enhanced RTMP.

For SDR VP8 and VP9, install the libvpx shim above or register a decoder for each
required codec. The receiver advertises available codecs individually. HLG mode
excludes both VP codecs. With libopus and the shim installed, test both codecs
and color range conversion over a local Enhanced RTMP connection.

```sh
LD_LIBRARY_PATH="$(realpath build/hkvpx)${LD_LIBRARY_PATH:+:$LD_LIBRARY_PATH}" \
    dotnet run --project validation/linux-video -c Release -- --vpx-rtmp
```

To run the RTMP loopback with the SDK and a built OpenH264 shim:

```sh
fixture=$(mktemp -d)
export LD_LIBRARY_PATH="$(realpath build/hkopenh264)${LD_LIBRARY_PATH:+:$LD_LIBRARY_PATH}"
dotnet run --project validation/linux-fixture -c Release -- "$fixture" 30
dotnet run --project validation/rtmp-playback/RtmpPlaybackValidation.csproj -c Release -- "$fixture"
```

To test `Play`, start a local Enhanced RTMP relay such as MediaMTX and pass
its stream URL as the second argument after the fixture directory. The
validator publishes to the relay and plays back the same stream. Use a
fixture of at least five seconds for the relay test. To verify 120 fps,
generate the fixture at 120 fps and set `HK_RTMP_TEST_FPS=120`.

### Codec namespaces

Shared types such as `AudioCodec` and `VideoCodec` live directly in `Codecs/`.
Each optional software provider has its own project under `Codecs/<Provider>/`.
See [codec registration and local NuGet packages](codec-packages.md) before migrating.
The public namespaces include

- `HaishinKit.Codecs.Aom` contains the libaom AV1 encoder and decoder bindings.
- `HaishinKit.Codecs.Vpx` contains the VP8/VP9 encoders and decoder bindings.
- `HaishinKit.Codecs.Opus` contains the Opus encoder and decoder bindings.
- `HaishinKit.Codecs.VulkanVideo` contains the Vulkan Video encoders, AV1
  decoder, and capability queries.

Replace `HaishinKit.Vpx.Vp9Encoder` and `HaishinKit.Opus.OpusEncoder` with
`HaishinKit.Codecs.Vpx.Vp9Encoder` and `HaishinKit.Codecs.Opus.OpusEncoder`.
Use `HaishinKit.Codecs.NvdecVideoDecoderFactory` in place of
`LinuxHardwareVideoDecoderFactory` on Linux. The same factory supports Windows.
The compatibility wrappers have been removed. Rebuild applications after migrating.
If you used `VulkanVideoEncoder`, `VulkanAv1Decoder`, or
`VulkanVideoEncodeCapabilities` from `HaishinKit.MediaFoundation`, switch those
references to `HaishinKit.Codecs.VulkanVideo` and rebuild.

### Migrating shared Media Foundation types

The `HaishinKit.MediaFoundation` namespace has been removed. Windows-specific types still require the Windows target.
Update imports and fully qualified names, then rebuild dependent assemblies.
The move changes type identity and breaks binary compatibility. For the encoder API changes, see [audio and video encoding](#audio-and-video-encoding).

| Types | New namespace |
| --- | --- |
| `MixerEncodingStatistics`, `MixerOutputStatistics` | `HaishinKit.Mixer` |
| `EncodedSample` | `HaishinKit.Codecs` |
| `VulkanAv1Frame`, `VulkanVideoEncodeProfile` | `HaishinKit.Codecs.VulkanVideo` |
| `MediaFoundationRuntime` | `HaishinKit.Interop.MediaFoundation` |
| `MediaFoundationDxgiVideoCodec` | `HaishinKit.Codecs.MediaFoundation` |
| `DxgiVideoDevice`, `DxgiNv12Frame` | `HaishinKit.Mixer.Graphics` |

`MacMp4Recording` also moved from `HaishinKit.Mixer` to `HaishinKit.Mixer.Recording`.

The Windows mixer adapters have been removed. These replacements are available
on all desktop targets. Rebuild callers after migrating.

| Removed API | Replacement |
| --- | --- |
| `MediaFoundationMixerInputs` and its `CaptureDevice` arguments | `MediaMixerInputs` in `HaishinKit.Mixer.Devices` with `MediaDevice` from `MediaDevices.ListDevices()` |
| `MediaFoundationMixerEncoding` | `MediaMixerEncoding` in `HaishinKit.Mixer`. Specify `AudioStreamCodec.AacRaw` to retain AAC. The default is Opus. |
| `MediaFoundationH264Profile` | Set `H264Profile` to 66 (Baseline), 77 (Main) or 100 (High). Set `GopSize` in frames. |
| `MediaFoundationMixerOutput.StartPublishing` | `MediaMixerOutput.StartPublishing` in `HaishinKit.Mixer` |
| `MediaFoundationMixerOutput.StartRecording` | `QueuedMediaRecording.Start` with `MediaRecordingContainer.MpegTransportStream` |
| `MediaFoundationMixerOutput.StartMp4Recording` | `QueuedMediaRecording.Start` with `MediaRecordingContainer.NativeMp4` for Media Foundation or `Mp4` for the portable muxer |
| `Mp4RecordingTracks` | `MediaRecordingTracks` in `HaishinKit.Mixer.Recording` |

The host feeds selected tracks to [QueuedMediaRecording](queued-media-recording.md).
Wait for `AcceptingInput`, pass timestamps to `Video` and `Audio` in the render loop,
then await `StopAsync` and check `LastError`. The recorder owns its encoder worker.

For AV1 HLG encoding, switch the former `HaishinKit.MediaFoundation.Av1HlgVideoEncoder`
reference to `HaishinKit.Codecs.Aom.Av1HlgVideoEncoder` and rebuild.

Native codec builds use `Codecs/Vpx/native` for CMake,
`Codecs/VulkanVideo/Build-VulkanVideo.ps1` for Vulkan Video, and
`Codecs/VulkanVideo/Av1/Build-VulkanAv1.ps1` for Vulkan AV1.
Build scripts that referenced the former SDK-root paths should use these paths.
Use a fresh CMake build directory when switching an existing VPx build to the
new source path.

### Streaming namespaces

Use `HaishinKit.Streaming` for the session interfaces and factory. Encoded-media
publishers are available in `HaishinKit.Streaming.Srt`, `HaishinKit.Streaming.Rtmp`,
and `HaishinKit.Streaming.WebRtc`. These namespaces also expose protocol-specific
playback. The lifecycle factories are shared across Windows, Linux and macOS.
Each protocol still needs its native dependencies.

```csharp
using HaishinKit.Streaming;

StreamingProtocols.RegisterAll();
using IStreamSession session = StreamSessionFactory.CreatePublisher(destination);
await session.PublishAsync(format, cancellationToken);
```

This is a breaking change. Replace `HaishinKit.Streams` with
`HaishinKit.Streaming`, including media formats, statistics and observers.
Move `HaishinKit.Rtmp`, `HaishinKit.Srt` and `HaishinKit.WebRtc` imports under
`HaishinKit.Streaming`. Rebuild all callers. Pass the same `StreamSession` directly
to diagnostics and recording APIs and remove calls to `AsLegacySession()`.

A custom publishing scheme can use the mixer's actual format. Register the
transport factory on the registry before starting the output. On the render
thread, use the following with an existing mixer and registry.

```csharp
using var output = MediaMixerOutput.StartPublishing(mixer,
    format => registry.CreatePublishingSession(destination, format));
var session = output.Session;
```

For RTMP(S), SRT and WHEP, pass a per-input `VideoCodecRegistry` as
`videoCodecs` to `CreatePlaybackSession` or `CreateManagedPlaybackSession`.
WHEP still negotiates the selected `whepVideoCodec`. For RTMP HLG, enable
`rtmpHlgPlayback` and use the [HLG decoder registry](#av1-and-hevc-main10-hlg)
to select a P010 provider independently of SDR playback.

Use `CreateRtmpListenerSession(port)` for loopback ingest or
`CreateSrtListenerSession(address, port, options, passphrase, keyLength)`
for a selected IPv4 address. Both accept `videoCodecs`. For example, to
bind a free local port before starting the publisher, use the following.

```csharp
await using var listener = StreamSessionFactory.CreateRtmpListenerSession(0, videoCodecs: codecs);
await listener.ConnectAsync(cancellationToken);
var port = listener.LocalEndpoint!.Port;
using var video = new MediaOutputScreenObject(listener);
```

These listeners complete `ConnectAsync` after binding and keep accepting
publishers until closed. Check `PlaybackState` to distinguish listening,
buffering and active playback. `IsConnected` describes the session lifetime.
For a single peer, `CreatePlaybackSession` with an SRT listener URL still
waits for acceptance. Call `WaitForLocalEndpointAsync` after starting the
connection to learn its port while waiting.

### Portable scene files

`HaishinKit.Mixer.Screens.Scene.SceneFile` reads portable `.scene` archives and writes version `0.2.0`. Its `ScreenObjectSnapshot` describes the scene hierarchy and `Resources` exposes bundled bytes by filename.

```csharp
using HaishinKit.Mixer.Screens.Scene;

SceneFile scene = SceneFile.Read("input.scene");
using var destination = File.Create("output.scene");
scene.Write(destination);
```

Use `SceneCollection` to preserve multiple scenes and their selection in one file.

```csharp
var collection = new SceneCollection([firstScene, secondScene], selectedIndex: 1);
using var destination = File.Create("collection.scene");
collection.Write(destination, includeCredits: true);
```

Read multi-scene files with `SceneCollection.Read`. `SceneFile.Write` uses the same format with one entry,
and `SceneFile.Read` requires exactly one scene. Both readers accept legacy integer-version and manifestless
ZIPs, older 0.2.0 archives with a root ledger, and standalone snapshots.

The reader accepts ZIP STORE and DEFLATE, including streamed ZIP data descriptors. It also reads standalone snapshot JSON that needs no bundled media. ZIP output uses stored entries. Image and asset references use `media/<filename>`, with inline PNG and other image data URLs also available to image nodes. Keep unrecognized nodes and their resource bytes when passing a scene between renderers.

To build renderer objects, register the snapshot types your application supports in a `ScreenObjectFactory<T>`.
Each creator receives the node, its already materialized children, and the source `SceneFile` with its
bundled resources. Nodes without a renderer object retain their original snapshots and children.

```csharp
var factory = new ScreenObjectFactory<string>();
factory.Register("text", (node, _, _) => node.Elements.GetValueOrDefault("value"));
MaterializedScreenObject<string> hierarchy = factory.Create(scene);
```

The Android-generated test fixture is from [HaishinKit.swift](https://github.com/HaishinKit/HaishinKit.swift/blob/f35e87e2741daeba3a9747a9ddfaefb78a20b3b9/HaishinKit/Tests/Asset/android_scene_deflate.scene). To run the fixture and archive validation program, use `dotnet run --project validation/scene/SceneValidation.csproj`.

### Asset rights and scene capture

New archives use manifest version `0.2.0` and include a `rights` ledger in every scene entry.
The reader accepts legacy integer version 1, manifestless ZIPs, and standalone
snapshots that need no bundled media. Unknown rights fields, permission values,
duplicate JSON members, and unsupported archive versions produce an error.
Both `SceneFile.Read` and `JsonSerializer.Deserialize<SceneRights>` validate the
ledger shape.

Use `SceneRights.Scene` to credit the composition and `SceneRights.Assets` to
declare rights for individual assets. Composition terms leave asset terms
intact. Permissions are declarations for applications and people to assess.
Missing permissions are unknown and app bundling is an independent permission.
Keep credentials and private evidence outside the archive.

`SceneFile.Write()` preserves the supplied snapshot, rights and bundled bytes.
Use `Write(includeCredits: true)` for an optional `CREDITS.txt`, generated from
the same ledger as `SceneRights.FormatCredits()`. The ledger is authoritative.
ZIP CRC checks detect corruption; they do not authenticate a file.

A host can implement `ISceneCaptureNode` on a live tree and
`ISceneResourceProvider` on nodes with prepared material. Call
`SceneFile.Capture(root, baseResources, baseRights)` on the owning thread.
Providers execute synchronously. Capture does not fetch remote URLs or use
reflection. Identical declarations and bytes deduplicate, and conflicting
entries fail. To recapture a scene after reading it, pass the entire original
`Resources` and `Rights` so opaque layers and unreferenced files survive.
Capture also accepts the tree produced by `ScreenObjectFactory<T>`. The JSON
and CREDITS limits are checked on write.

See the [validation fixtures](../validation/scene/rights-fixtures/README.md) for a
custom timer example with two objects sharing one PNG and asset declaration.

## Streaming

`HaishinKit.Streaming.IStreamSession` separates publishing lifecycle and encoded samples from transport packetization. The included `RtmpStreamSession` accepts AVC Annex B and raw AAC. Additional transports can implement the same session boundary using their own codec validation, packetization and timestamps.

### Live publishing allocations

Use [borrowed video surfaces](video-surfaces.md) to consume the completed Vulkan mapping directly during a synchronous call. The NV12 send queue still takes its own copy.

The internal Media Foundation path reuses compressed output buffers. RTMP and SRT copy deferred B-frame data into reusable storage. Each reorder window limits pending payloads to 8 MiB and 1,024 samples, with up to 8 MiB of idle buffer capacity retained separately. Built-in MP4 and fragmented MP4 recorders reuse packet storage. Flat MP4 adds index pages as tracks grow (4,096 entries per page). External recording destinations still receive independent data. Run `validation/mp4-recording` and `validation/windows-hevc-hlg` locally in Release for the isolated recording and HEVC adapter checks. These measurements exclude native allocations and do not guarantee a GC-free application.

For steady live publishing, keep one `MediaSendQueue` and encoder worker per destination. The queue copies NV12 and PCM into reusable storage. For HLG it copies the layer descriptors only. Keep the backing image and alpha data immutable until consumption. Queue depth is bounded. Each regular SDR worker warms up to 16 frames within a 24 MiB reservation budget. The queue also prepares up to 26 PCM buffers of 2,048 samples and 16 sets of 16 layer descriptors. A new high-water mark, larger packets or a format change may grow storage. Public encoder results stay independently owned. The internal mixer path can borrow encoded buffers until the built-in transport finishes consuming them.

Run the following locally in Release from the SDK root.

```sh
dotnet run -c Release --project validation/send-queue
dotnet run -c Release --project validation/transport-allocations
dotnet run -c Release --project validation/live-allocations -- --max-bytes-per-second 65536
dotnet run -c Release --project validation/live-allocations -- --buffered
dotnet run -c Release --project validation/live-allocations -- --automatic
dotnet run -c Release --project validation/live-allocations -- --preview
dotnet run -c Release --project validation/live-allocations -- --gpu-preview
dotnet run -c Release --project validation/live-allocations -- --screen
```

The first two checks require zero managed bytes after warm-up in the isolated queue and synchronous packet generation tests. The WHIP check covers H.264 parameter scanning only. The live tests need H.264 and AAC encoding and decoding. They run an RTMP receiver in a separate process and measure 30 seconds of CPU composition after five seconds of warm-up at 1280×720, 30 fps, 3 Mbps H.264 and 128 kbps stereo AAC from 48 kHz PCM. The optional threshold applies only to the sender.

`senderAlloc` and `receiverAlloc` count managed bytes across each process. The mix and enqueue counters cover only the producer calls. Receiver measurement starts five seconds after the first displayed picture and ends on disconnect. Compare `GetVideo()` (default), `PlaybackVideoReader` (`--buffered`) and automatic delivery to a counting output (`--automatic`). `decodedV` counts decoder output, `observedV` counts distinct pictures pulled, and `videoCallbacks` includes repeated pictures. Collection counts and total GC pause time cover each reported interval. The checks exclude native and GPU memory and leave the GC mode unchanged.

To include output storage, use `--preview` for `VideoPreviewOutput` or `--screen` for
`MediaOutputScreenObject`. Both use automatic delivery and poll the output every
20 ms without drawing a UI. `pollsCPU` and `pollsGPU` count successful reads,
including repeats. Both checks use a dedicated `PlaybackVideoReader` for
synchronous CPU reads. Compare with `--retained-preview` and `--retained-screen`
for callers that need independent snapshots. The preview check disposes each
acquired GPU reference.

Use `--gpu-preview` to test H.264 handoff through `GpuPlaybackDecoderFactory`
with `PreviewOnly` enabled. The preview is the sole video output, so `videoPolls`
counts successful 20 ms polls. The check fails if GPU playback is unavailable,
no GPU frame arrives during measurement, a live poll falls back to CPU, or a
readback fails. After the decoder drains, unpresented pictures may survive
teardown as CPU snapshots. These polls are reported separately as `drainCPU`.
Both preview modes report the last native storage type (or
`Cpu` if none), successful SDK `frameReadbacks` and `readbackFailures`.
Eviction can cause readbacks even with GPU-only polls. `frameUploads` includes
identified `playbackReuploads`. `gpuCopies` counts explicit D3D11 and Vulkan
copies. These counters exclude copies inside drivers and codecs.

### RTMP and RTMPS

Connect to the application, then open a named stream. See the
[RTMP client guide](rtmp-client.md) for mixer publishing, playback,
events, automatic codec selection, ModEx timestamps and HDR metadata.

```csharp
using HaishinKit.Streaming.Rtmp;

await using var connection = new RtmpConnection();
await connection.ConnectAsync(new Uri("rtmps://example.com/live"), cancellationToken);

await using var stream = new RtmpStream(connection);
stream.StatusChanged += (_, e) => Console.WriteLine(e.Code);
await stream.PlayAsync("camera", cancellationToken);
// Read decoded media until the server stops or the host calls CloseAsync.
await stream.Completion.WaitAsync(cancellationToken);
```

`connection.CreateStream()` remains available. Await `stream.CloseAsync()` before
reusing the stream on a connection that the server keeps open. Use separate
streams for simultaneous playback and publication. Some servers require
separate connections. For encoded input use `PublishAsync(name, format, token)`.
For mixed input call `mixer.AddOutput(stream)`, then `PublishAsync(name, token)`.
For synchronous playback, keep one `HaishinKit.Playback.PlaybackVideoReader` per
consumer and call `reader.Read(session)`. Finish using the pixels before the
next read. Built-in RTMP, SRT and WHEP (H.264) playback can recycle packed host
buffers from Media Foundation, OpenH264, VideoToolbox, VA-API and NVDEC when
the decoder transfers exclusive ownership. Each reader copies reusable pixels
into its own buffer. Automatic playback uses a reader for the duration of its
loop. Copy callback data before returning if you need to keep it. Stride
conversion and display cropping can still allocate separate frames.
For these reader snapshots, compare frame objects by reference to detect
repeats. Different pictures can share the same pixel array. Custom sources
can update a frame in place.
For retained or asynchronous frames, continue to use `GetVideo()`.
Read audio with `GetAudio()`. Observe each stream's
`Completion` for server stops and playback or publication errors. Disposing a
stream leaves the application connection open. If a send is cancelled after
packetization begins, await stream closure before starting a new publication.

`HaishinKit.Streaming.Rtmp` publishes encoded messages over plain RTMP to an IPv4 loopback endpoint. `AvcRtmpPacketizer` converts Annex B H.264 to the AVC payload for RTMP. `FlvPublishBridge` can forward FLV tags from a local encoder through the same transport.

When publishing externally encoded AV1 over Enhanced RTMP, pass a `VideoStreamFormat` with `VideoStreamCodec.Av1` and the payload of the encoder's version 1 `av1C` configuration box. Send one encoded AV1 temporal unit in low-overhead OBU format per `StreamSample`, set `IsKeyFrame` on keyframes, and use equal presentation and decode timestamps. Configure raw AAC separately. The RTMP session sends the sequence header and waits for a keyframe before forwarding video.

For mixer-driven AV1 publishing, set `MediaMixerEncoding.VideoCodec` to
`VideoStreamCodec.Av1` and use an Enhanced RTMP(S) receiver. The session
derives the AV1 configuration from the first keyframe when the encoder
supplies it in-band. Install an AV1 encoder such as the libaom bridge.

For AV1 playback through MediaMTX, use a release with the Enhanced RTMP frame-type fix, verified with [MediaMTX v1.21.4](https://github.com/bluenviron/mediamtx/releases/tag/v1.21.4). MediaMTX v1.15.0 can relay AV1 pictures with a reserved frame type, which prevents the RTMP receiver from finding the first keyframe.

#### Linux Vulkan Video and HLG

Run the optional builds from the SDK root. Copy the resulting shared libraries and license notices beside the executable.

```sh
bash Codecs/VulkanVideo/build-vulkan-video.sh build/vulkan-encode
bash Codecs/VulkanVideo/Av1/build-linux.sh build/vulkan-av1
cmake -S Codecs/Aom/native -B build/hlg -DCMAKE_BUILD_TYPE=Release
cmake --build build/hlg
cmake -S Codecs/Portable/native -B build/portable -DCMAKE_BUILD_TYPE=Release
cmake --build build/portable
```

The Vulkan builds fetch pinned sources with Git. Use a C++17 compiler for encoding and Rust stable, Cargo and Python 3 for AV1 decoding. The driver must support the requested Vulkan Video codec. Register a `VulkanVideoEncoderFactory(inputBt601: true)` for mixer NV12 input and select `vulkan` for H.264 or HEVC. Check the factory with the actual video settings. For AV1, check `VulkanAv1Decoder.IsSupported()` before setting `RtmpInput.UseVulkanAv1Decoder`. This checks device initialization. The first picture determines the required profile, dimensions and bit depth. Decoding also requires coincident DPB and output images. Select the encoder by its factory identifier to prevent fallback to software.

The Aom build needs pkg-config and libaom development headers. It produces `libhkaom.so` for AV1 Main10 encoding and decoding. The Portable build produces separate AV1 (`libhkvideo_av1.so`) and HEVC playback (`libhkde265.so`) bridges using libaom and libde265 respectively. With the libraries on the loader search path, run `dotnet run --project validation/linux-hevc-hlg -- --rtmp` to check P010 and local RTMP playback with Opus.

#### Checking codecs and hardware

Use `HaishinKit.Codecs.CodecCapabilities` on a worker thread (MTA on Windows).
`ProbeEncoder` accepts a video or audio codec and its settings. `ProbeDecoder` checks
SDR video or audio playback initialization. Read `Available`, `Status` and `Error`
on the returned `CodecProbeResult`. A probe releases its own session and does not
reserve a device. The stream profile or concurrent use can still affect playback.

```csharp
var settings = new VideoEncoderSettings(1280, 720, 30, 1_800_000);
foreach (var (backend, codec) in CodecCapabilities.HardwareEncoders)
{
    var result = CodecCapabilities.ProbeEncoder(codec, settings, backend);
    Console.WriteLine($"{backend} {codec} {result.Status}");
}
```

For a provider table, use `CodecCapabilities.ProbeVideoProviders(settings)`
and `CodecCapabilities.ProbeAudioProviders(new())`. Each row contains `Codec`,
`Provider`, `Mode` (Auto, Software or Hardware), and independent `Encoder`
and `Decoder` results. A null result means that direction was not checked
for this provider. Auto includes application registrations and may change
implementation after initialization. `Backend` identifies an explicit GPU
selector. The results describe initialization, not a running stream.

For AAC-LC, `CodecCapabilities.AacEncoders` lists built-in providers and
`GetAacEncoderOptions(sampleRate)` selects the route for an indexed rate in Hz.
The built-in encoder row exposes the same information in `AacOptions`.
`SampleRates`, `ChannelCounts` and `Supports(settings)` describe registry selection.
Media Foundation accepts requests for 96, 128, 160 and 192 kbps plus 64 kbps
for mono. The installed transform can still reject a request. AVAudioConverter
and FDK-AAC validate bitrates at initialization. Probe the exact candidates
on a worker thread, using bits per second.

```csharp
var route = CodecCapabilities.GetAacEncoderOptions(48_000);
if (route != null)
{
    foreach (var (bitrate, result) in route.ProbeBitrates(48_000, 2, [96_000, 128_000]))
        Console.WriteLine($"{route.Provider} {bitrate} bps {result.Status}");
}
```

`IsFallback` identifies optional FDK-AAC for sample rates outside the primary
Windows or macOS encoder. Linux uses FDK-AAC as its primary encoder. A failed
initialization does not trigger a retry on a different backend. These probes
select the exact `FactoryIdentifier` even if a custom encoder is registered.
Use `ProbeEncoder` to check the shared registry including custom providers.

For built-in SDR encoders, `CodecCapabilities.GetVideoEncoderOptions(codec, backend)`
returns the SDK controls without opening a device. Omit the backend for the standard
encoder. Unsupported pairs return null. Provider rows expose the same limits in
`VideoOptions`, which is null for custom registrations, decoder-only rows and audio.
Use `SupportsOverrides(settings)` to check AVC profile and level requests, B-frame
limits and GOP restrictions before probing. VP8 and VP9 have a fixed two-second GOP.
`SupportsLiveBitrate` and `SupportsKeyFrameRequest` describe support for bitrate
changes and forcing the next keyframe. Rebuild `hkaom.dll` from
`Codecs/Aom/native` for Windows AV1 SDR keyframe requests. Older bridges
can still encode periodic keyframes but reject `RequestKeyFrame()`. Always check
the driver and native libraries with the intended settings.

`HardwareEncoders` contains explicit hardware choices for this target. Probing one of them
encodes a black NV12 picture. Pass `CodecCapabilities.CreateHardwareRegistry(backend, codec)`
as the video registry to `MediaMixerOutput.StartPublishing` for the same codec.
If that device cannot open, creation fails. On Windows, `"media-foundation"`
requires a D3D11-aware hardware MFT for H.264 or HEVC. An overload accepts
a borrowed `DxgiVideoDevice`. Keep it alive until the output is disposed.

By default, `MediaMixerOutput.StartPublishing` tries compatible hardware before
opening the transport. Windows tries Media Foundation, NVENC and Vulkan Video.
Linux tries VA-API, NVENC and Vulkan Video. macOS tries hardware VideoToolbox.
Only compatible codecs and settings participate. Each candidate must encode a
test picture in a disposable session and open a fresh live encoder. Exhausting
the candidates returns to the platform's standard route, which can still require
a codec library or hardware. Startup never changes the requested codec, color
format or bit depth. A running stream keeps its encoder.

Use `CodecCapabilities.GetPublishingEncoderOptions(codec, hlg)` to check automatic
publishing controls, including GPU-only HEVC on Linux. Use `GetPublishingHardware(codec, settings, hlg)` for candidate
order and `ProbePublishingEncoder(codec, settings, hlg, out var hardware)` on a
worker thread to test availability. Check `output.SelectedVideoHardware` for the
actual automatic choice. Null means standard, registered or explicit selection.
Set `MediaMixerEncoding.PreferHardware = false` for the previous registry behavior.
An explicit identifier, a registered encoder for the codec, B-frame selection
and local recording keep their existing routes. The default `HlgVideoOutput`
registry opts into automatic P010 selection.

On macOS with libhkvt, run `dotnet run --project validation/mixer-output -- --automatic`.
Repeat with `--fallback` to inject a startup failure or `--standard` to bypass
hardware preference. These tests use an in-memory transport.

For SDR playback, enumerate `CodecCapabilities.HardwareDecoders` and check
`CodecCapabilities.ProbeDecoder(codec, backend)`. Use
`new RtmpInput(CodecCapabilities.CreateHardwareDecoderRegistry(backend, codec))`
to require that backend for this codec only. The same registry works with
`SrtListener` for supported stream formats. Explicit choices are `vulkan` for
AV1 on Windows/Linux, `nvdec` for H.264/HEVC/AV1 on Windows x64 and Linux,
`media-foundation` for H.264/HEVC/AV1 on Windows, `vaapi` for H.264/HEVC/AV1 on Linux,
and `video-toolbox` for H.264/HEVC/AV1 on macOS. An explicit VideoToolbox request requires
hardware, including for H.264/HEVC encoding. For automatic SDR H.264/HEVC/AV1 and Enhanced RTMP HLG HEVC/AV1,
Windows tries Media Foundation and Linux tries VA-API, then NVDEC and, for AV1,
Vulkan Video. A [startup fallback](video-surfaces.md) can replay buffered
input on the next decoder until the first picture is delivered. Probe results cannot guarantee support for each incoming
sequence header. HLG input uses the dedicated probes below.

#### NVIDIA on Windows x64

Use `nvenc` for SDR AV1, reordered SDR H.264/HEVC and HEVC/AV1 Main10 HLG
publishing. Use `nvdec` for progressive 8-bit SDR H.264/HEVC/AV1 or
10-bit HLG HEVC/AV1 playback in 4:2:0.
These routes require a compatible NVIDIA driver and GPU. CUDA defaults to
device zero. See [GPU selection and frame handoff](video-surfaces.md#choosing-a-gpu-at-startup). Build the optional bridge with PowerShell, Visual Studio
2022 C++ Build Tools and CMake. The script downloads and verifies
nv-codec-headers n12.2.72.0, or accepts the same tarball via `-HeaderArchive`.

```powershell
$build = Join-Path $env:TEMP 'hk-nvidia'
./scripts/Build-WindowsNvidia.ps1 -BuildRoot $build
# Add --require-av1 to fail when AV1 decoding is unavailable.
dotnet run --project validation/windows-nvdec -c Release -- --native "$build/Release/hkvideo_hw.dll"
dotnet run --project validation/windows-nvenc-av1 -c Release -- --native "$build/Release/hkvideo_hw.dll"
dotnet run --project validation/windows-nvenc-av1 -c Release -- --avc-b-frames "$build/Release/hkvideo_hw.dll"
dotnet run --project validation/windows-nvenc-av1 -c Release -- --hevc-b-frames "$build/Release/hkvideo_hw.dll"
dotnet run --project validation/windows-nvenc-av1 -c Release -- --hevc-hlg "$build/Release/hkvideo_hw.dll"
dotnet run --project validation/windows-nvenc-av1 -c Release -- --av1-hlg "$build/Release/hkvideo_hw.dll"
```

Run the matching test on supported hardware. Copy `hkvideo_hw.dll` and
`nv-codec-headers.LICENSE` from Release to your app or local Windows native
package input. Driver DLLs remain on the host. NVENC SDR H.264 and HEVC
with `MaxBFrames = 0` still use Media Foundation. Requesting one to four
B-frames requires the current bridge and fails if the device cannot honor it.
The default registry remains available independently.

#### AV1 and HEVC Main10 HLG

For each Enhanced RTMP output, use `HlgVideoOutput` in `HaishinKit.Mixer.Graphics`.
Select `VideoStreamCodec.Av1` or `VideoStreamCodec.HevcAnnexB`. Automatic
publishing tries compatible Main10 hardware first. The standard AV1 route
uses hkaom. The standard HEVC route uses NVENC or a Main10-capable MFT on
Windows and VideoToolbox on macOS. Linux requires VA-API, NVENC or Vulkan Video for HEVC.
On Windows, `"media-foundation"` explicitly requires a hardware MFT for HEVC HLG.

Enumerate `CodecCapabilities.HlgEncoders` for explicit alternatives and pass the
backend as the fifth argument to `HlgVideoOutput`. For HEVC and AV1, choose
`"nvenc"` on Windows x64 and Linux, or [`"vaapi"` on Linux](linux-media.md#hevc-main10-hlg).
For HEVC on macOS, `"video-toolbox"` requires [hardware encoding](macos-video-codecs.md#hevc-main10-hlg).
On Linux, leave hardware preference enabled or select a compatible GPU.
Explicit selection fails if the requested
encoder is unavailable. All routes read tightly packed P010 from host memory.

Both codecs accept a custom GOP, keyframe requests and live bitrate changes.
Leave AVC overrides unset and `MaxBFrames` at zero. Rebuild the hkaom encoder
bridge for the default AV1 HLG route on all three platforms. `Av1HlgVideoEncoder.RequestKeyFrame()`
forces the next input to be a keyframe. `SetTargetBitrate` takes bits per second
and returns the applied target rounded down to whole kbit/s.

Use `CodecCapabilities.GetHlgVideoEncoderOptions(codec, hardware)` to inspect
controls and `HlgVideoOutput.ProbeEncoder(codec, settings, hardware)` to test
a black P010 keyframe without a transport or compositor. Omit `hardware`
for the platform default. `CodecCapabilities.ProbeHlgVideoProviders(settings)`
checks built-in encoders and reports each provider, mode and `VideoOptions`.
Use `ProbeHlgVideoProviders(settings, includeDecoders: true)` to include the default
RTMP playback routes and explicit HLG decoders in the same table.
Run probes on a worker thread. Test actual bitstreams and live controls separately.
See [queued output](queued-media-recording.md#publishing-or-other-custom-outputs)
for the output lifetime and frame format.

Publish externally encoded Main10 AV1 with the same Enhanced RTMP AV1 format and supported audio format.
The sequence and frame data must signal limited-range BT.2020 HLG. For host-provided
P010 frames, use `HaishinKit.Codecs.Aom.Av1HlgVideoEncoder` with `hkaom.dll` on Windows,
`libhkaom.so` on Linux or `libhkaom.dylib` on macOS.
Encode the first frame, call `GetRtmpVideoFormat` on the resulting keyframe, then publish that same
keyframe and subsequent frames with their timestamps and keyframe flags.

Set `new RtmpInput { HlgPlayback = true }` before `Play` or `Listen` to receive AV1 or
HEVC HLG as packed P010 (`VideoLayerFormat.P010HlgBt2020`). The AV1 path validates
the decoded 10-bit 4:2:0 stream and its HLG signaling. Compose those frames with a
HLG-capable compositor, such as `VulkanVideoCompositor.CreateHlg()`. The standard
NV12 mixer publishing path remains SDR.

Check `RtmpInput.ProbeHlgHevcDecoder()` and `RtmpInput.ProbeHlgAv1Decoder()` on a
worker thread. To select one decoder, enumerate `CodecCapabilities.HlgHardwareDecoders`
or check all declared GPU routes with `CodecCapabilities.ProbeHlgDecoderProviders()`.
For example, on Windows x64 or Linux with an updated NVIDIA bridge:

```csharp
var codec = VideoStreamCodec.HevcAnnexB;
var probe = CodecCapabilities.ProbeHlgDecoder(codec, "nvdec");
if (!probe.Available) throw new NotSupportedException("NVDEC Main10 unavailable.", probe.Error);
var registry = CodecCapabilities.CreateHlgDecoderRegistry("nvdec", codec);
await using var input = StreamSessionFactory.CreatePlaybackSession(url,
    rtmpHlgPlayback: true, videoCodecs: registry);
await input.ConnectAsync();
```

The registry requires the selected decoder at startup for that codec.
Other HLG codecs keep their default decoders and can still be advertised. The first picture still needs to pass the decoder's format,
size and color checks. On Windows, `"media-foundation"` requires a synchronous
HEVC or AV1 decoder with D3D11 P010 output. NVDEC and Linux VA-API
(`"vaapi"`) accept progressive HEVC or AV1 Main10, limited-range 4:2:0 with
BT.2020 primaries, HLG transfer and a BT.2020 non-constant luminance matrix.
For AV1, `"vulkan"` is available on Windows/Linux. On supported Macs,
`"video-toolbox"` requires hardware for HEVC or AV1. Leave `useVulkanAv1Decoder` unset when selecting AV1 through
the registry. The registry's SDR factories are independent of this choice.

Windows and Linux also support `"vulkan"` for HEVC Main10 HLG encoding.
Rebuild the native bridge and check the [P010 input requirements](video-surfaces.md#vulkan-video-encoder-input).
Use `VulkanVideoEncodeCapabilities.Query(includeMain10: true)` to list driver profiles
and `HlgVideoOutput.ProbeEncoder(VideoStreamCodec.HevcAnnexB, settings, "vulkan")`
to check an actual keyframe.

With automatic selection, macOS accepts
[HEVC via VideoToolbox](macos-video-codecs.md#hevc-main10-hlg) and
[AV1 via VideoToolbox or libaom](macos-video-codecs.md#av1-hardware-decoding-and-main10-hlg) independently.
On macOS, AV1 SDR and HLG prefer hardware decoding and fall back to libaom if
the hardware is unsupported or cannot start decoding the stream.
`P010HlgCompositor.Compose` handles HDR and SDR layers on the CPU on all three desktop targets.

#### Opus publishing

Use `MediaMixerEncoding(AudioCodec: AudioStreamCodec.Opus)` for Enhanced RTMP(S)
with 48 kHz mono or stereo PCM. Windows requires `libopus.dll`.
For encoded input, pass `AudioStreamCodec.Opus`, a mono or stereo mapping-family-zero
`OpusHead`, and one raw Opus packet per audio sample. `OpusEncoder.GetStreamFormat()`
provides the required configuration for the bundled encoder. The receiver and any
intermediate server must support Enhanced RTMP Opus.

#### Playback and local ingest

Use `HaishinKit.Streaming.Rtmp.RtmpInput.Play(url)` to pull from an RTMP server or
`Listen(port)` to accept one publisher on IPv4 loopback. On Windows, H.264, HEVC and mono or stereo AAC-LC at the standard indexed rates from 7.35 through 48 kHz use Media Foundation. HEVC requires an installed, synchronous HEVC decoder. VP8 and VP9 require hkvpx.dll and libvpx.dll, the AV1 software fallback requires hkaom.dll, and mono or stereo Opus requires libopus.dll. Place the matching native libraries beside the application. For Opus, `OnDecoderAudioBuffer` reports the packet's coded mono or stereo layout at 48 kHz before pre-skip and gain. Playback PCM remains stereo. By default playback outputs 8-bit 4:2:0 video. The bundled VP and AV1 decoders convert BT.601 and BT.709 video to limited-range BT.601 for scene composition. Use `State` to distinguish
waiting/connected/buffering from decoded playback and consume it via
`GetVideo()` and `GetAudio(firstSample, count)`. Dispose the input to stop
it.

#### RTMPS

Use `rtmps://host/app/stream` with `RtmpStreamSession` (publish) or
`RtmpInput.Play` (playback). The default TLS port is 443. The client uses
the platform certificate trust store and validates the URL hostname before
exchanging RTMP messages. The local `RtmpInput.Listen` API accepts plain RTMP.

### WebSocket signaling

`RtcWebSocket` provides one client connection for application signaling. Use
`ConnectAsync`, `SendTextAsync`, `ReceiveAsync`, and `CloseAsync`. Each receive
returns a complete text or binary message, including from fragmented frames.
`Options` exposes .NET headers and TLS configuration before connecting.

### WHIP and WHEP

`HaishinKit.Streaming.WebRtc.WhipStreamSession` implements `IStreamSession`. Pass one H.264
Annex B access unit or one raw 48 kHz Opus packet per sample. Call the session
methods serially and give both tracks presentation times on the same timeline.
Supply H.264 SPS and PPS in Annex B form through the publish format or in-band.
When using in-band SPS only, use constrained baseline at level 3.1 or below. Supply
an Annex B SPS in the publish format to advertise a different profile or level.
Configure periodic IDR frames for WHIP so viewers can join or recover after packet loss.

For mixer-driven WHIP with an explicit H.264 hardware encoder, pass
`CodecCapabilities.CreateHardwareRegistry(backend, VideoStreamCodec.H264AnnexB)`
to `MediaMixerOutput.StartPublishing` and keep `MaxBFrames` at zero. If the
encoder header lacks SPS or PPS, the SDK temporarily opens a second encoder
with the same settings to obtain both before connecting. The SDP offer uses
the measured `profile-level-id`. Missing parameter sets or an incompatible
configuration fail the request. The encoder reads NV12 from host memory.

To test an explicit GPU route without opening a network connection, call
`CodecCapabilities.ProbeWhipH264Encoder(settings, backend)` or run
`dotnet run --project validation/codec-capabilities -- --whip nvenc`
with the selected backend. For a custom publishing pipeline, call
`WhipStreamSession.ReadH264Configuration(settings, registry, factoryIdentifier)`
to obtain Annex B SPS and PPS. This uses a disposable encoder and keeps any
probe picture out of the published stream.

`HaishinKit.Streaming.WebRtc.WhepPlayback.ConnectAsync` returns a receiver for H.264, VP8, or VP9 with
Opus. Read decoded NV12 through `GetVideo()` and stereo 48 kHz PCM16 through
`GetAudio(firstSample, samplesPerChannel)`. Await `Completion` to monitor the
session, and dispose it asynchronously to close the peer and HTTP resource.
With a playback observer, WHEP reports decoded PCM at 48 kHz in the Opus packet's
mono or stereo layout through `OnDecoderAudioBuffer`. `OnAudioBuffer` reports
the stereo playback PCM. A WHEP `StreamSession` retains the mono decoder's state
while its observer is detached, so attaching during playback starts with
the ongoing decode state.

Both clients accept a Bearer token and an optional list of ICE server URLs.
Bearer authentication requires HTTPS for remote endpoints. Local loopback testing may use HTTP.
They send a complete ICE offer in the initial POST and accept an SDP answer
in HTTP 201. The answer must retain the offered video and Opus payload mappings.
WHEP also requires a distinct SDP SSRC on each media track. The application supplies libdatachannel 0.25.0 with media support
and the C calling convention. WHEP uses registered video decoders and libopus.
The default H.264 backend is Media Foundation on Windows and OpenH264 on Linux.
VP8 and VP9 use the libvpx shim on both platforms. The Linux VP8/VP9 encoders
are also available through `VideoCodec.CreateEncoder`.

#### Bidirectional audio and text

Create a `RtcDuplexSession` for an audio-only WebRTC call with an ordered, reliable UTF-8 data channel. Pass an application's SDP exchange callback to `RunAsync`. It receives a complete ICE offer and returns a complete answer accepting the offered sendrecv Opus audio track and SCTP data channel. The caller owns the signaling transport.

After `Connected` completes, use `SendAudio` with 20 ms blocks of 48 kHz PCM16 in the configured mono or stereo channel layout. Use `ReadAudioAsync` for incoming stereo PCM16 and route it to playback independently of capture. Use `SendText` and `ReadTextAsync` for text. When `SendText` returns false, retry the message after the channel has had time to drain. Consume the incoming audio and text streams during the call. The SDK does not provide echo cancellation or a playback jitter buffer for this session. Cancel and await `RunAsync` to end the call. This API uses the Windows libdatachannel media build and libopus DLL.

### SRT on Windows

`HaishinKit.Streaming.Srt.SrtListener` receives one MPEG-TS program on a selected IPv4 address
and UDP port. Set the address to `IPAddress.Loopback` for local testing, or pass an
address assigned to a LAN interface. The listener exposes decoded NV12 frames and
48 kHz stereo PCM blocks for use with MediaMixer. The playback clock schedules both
tracks on the decoded timestamps. Playback normally waits for 300 ms of shared
media. At high frame rates a full 24-frame queue can hold less, so playback
can start with a shorter [overlap](desktop-platform-support.md#playback-timing)
and 300 ms of queued audio. Call
`GetAudio(firstSample, samplesPerChannel)` to drive playback from the mixer timeline.
With video-only reads, playback uses a monotonic clock. Reconnection starts a fresh
decoder and discards stale samples. `SrtStreamSession` implements `IStreamSession`
and multiplexes encoded H.264 or HEVC Main (8-bit 4:2:0) with AAC without re-encoding.
The SRT network payload remains MPEG-TS. The DXGI Media Foundation encoder
can initialize a D3D11-aware HEVC transform by passing `hevc: true`.

Call `SendVideoAsync` in encoder output (decode) order, with one access unit per
sample. For reordered video with known DTS, provide `StreamSample.DecodeTime`
and rebase both tracks to a shared, nonnegative timeline. For coded-order output
with PTS only, set `VideoStreamFormat.MaxBFrames` to the configured maximum
(1–16) and supply no DTS on either track. Provide codec configuration separately
in the publish format or in-band with a video access unit. The timing buffer
uses observed presentation times, adds common presentation headroom to video
and audio, and releases the bounded lookahead on close. For long reorder
runs at low frame rates, the timing window grows from two seconds up to four
seconds. The 8 MiB and 1024-sample limits still apply. Call these methods
serially for each session.

#### Native SRT transport

`SrtSocket` exposes live-mode Caller and Listener sockets through
libsrt, including message send/receive and bounded connect/receive waits.
C# multiplexes Annex B video and AAC-LC or Opus into MPEG-TS and sends the packets through libsrt.

Build the required SRT library from [libsrt v1.5.6](https://github.com/Haivision/srt/tree/v1.5.6):

```powershell
cmake -S . -B build -G "Visual Studio 17 2022" -A x64 -DENABLE_ENCRYPTION=OFF -DENABLE_STATIC=OFF -DENABLE_APPS=OFF
cmake --build build --config Release
```

Place the architecture-matched `srt.dll` beside the application. This build
supports unencrypted test connections only. The DLL is a separate dependency
under MPL-2.0 and is not included by the library.

For native reception, call `SrtListener.Play(url)` as Caller or
`SrtListener.Start(address, port, useNativeTransport: true)` as Listener. With
an encryption-enabled libsrt, use `passphrase` and `pbkeylen` in the Caller URL
or pass them to the Listener overload. The legacy useNativeTransport flag is accepted for compatibility. All SRT paths now use libsrt.

The native receiver demuxes single-program MPEG-TS. Media Foundation decodes
H.264 or HEVC Annex B to NV12 and mono or stereo AAC-LC at the standard indexed
rates from 7.35 through 48 kHz to 48 kHz stereo PCM16. The decoder observer reports
the actual Media Foundation PCM format before resampling. HEVC requires
a registered synchronous Media Foundation decoder with NV12 output and one HEVC
access unit per PTS-bearing PES.
With `libopus.dll` it also decodes mono or stereo Opus to stereo PCM16. Opus
requires PES timestamps that include encoder delay, as produced by the
bundled writer. The receiver applies the start
and end trim fields to that encoded sample timeline. `OnDecoderAudioBuffer`
reports each timestamped Opus packet's mono or stereo layout before trimming.
The input is intended
for live streams. On disconnect the receiver clears queued media, including
frames still pending for presentation.

## Media processing

### Migrating Windows capture

Windows now exposes the same device APIs as Linux and macOS. This is a breaking
change for applications using the old Windows capture types. Rebuild callers
with `using HaishinKit.Mixer.Devices;`.

| Former API | Shared replacement |
| --- | --- |
| `MediaFoundationCapture.ListDevices()` and `CaptureDevice` | `await Task.Run(MediaDevices.ListDevices)`. Filter `MediaDevice.Kind` for `Camera` or `Microphone`. Keep the complete opaque ID, including the `mf:` prefix. |
| `MediaFoundationCapture.ReadCamera` and `CameraFrameHandler` | `MediaDeviceSession.Camera` supplies owned NV12 `ScreenFrame` objects. Use the delivered dimensions. The former callback borrowed RGB32 memory. |
| `MediaFoundationCapture.ReadMicrophone` | `MediaDeviceSession.Microphone` supplies owned stereo PCM16 arrays at 48 kHz. For 44.1 kHz use `AttachMicrophone` on a fixed-rate mixer or `AttachMicrophoneAtSampleRate`. |

Call `SwitchAsync(device)` on a session, observe `Completion` for capture errors
and use `await using` for cleanup. Each session runs its own worker. Discover
devices on a worker thread (MTA on Windows). See [video inputs](video-inputs.md)
for managed camera, display and window tracks.

### Audio and video encoding

`HaishinKit.Codecs.Opus.OpusEncoder` encodes 20 ms blocks of mono or stereo 48 kHz PCM16 with `libopus.dll`. Place the matching Windows DLL beside the application. Pass `GetStreamFormat()` to a native `SrtStreamSession` and send its raw Opus packets as audio samples. Timestamp each packet at its input start time minus `Lookahead` samples at 48 kHz. At a clean stop after receiving PCM, append `Lookahead` zero samples per channel, then pad to a full frame if needed. Set `StreamSample.EndTrimSamples` on the last packet to the number of extra samples per channel used to fill that frame.

The Windows types `MfCodec`, `MediaFoundationAudioCodec` and
`MediaFoundationVideoCodec` are now internal. Rebuild callers using the shared
codec factories. On Windows these encoders manage their own Media Foundation
runtime. Create, use and dispose them on one MTA thread.

```csharp
using HaishinKit.Codecs;
using HaishinKit.Streaming;

using var video = VideoCodec.CreateEncoder(VideoStreamCodec.H264AnnexB,
    new VideoEncoderSettings(1280, 720, 30, 1_800_000), factoryIdentifier: "media-foundation");
using var audio = AudioCodec.CreateEncoder(AudioStreamCodec.AacRaw,
    new AudioEncoderSettings(48_000, 2, 128_000), factoryIdentifier: "media-foundation-aac");
var audioFormat = audio.GetStreamFormat();
var configuration = audioFormat.DecoderConfiguration;
```

Omit `factoryIdentifier` to use automatic backend selection across platforms.
Supply NV12 video and timestamps in 100 ns units. Drain video before disposal.
Supply `audio.SamplesPerFrame` interleaved PCM16 frames per block to
`audio.Encode`, compensate `audio.Lookahead` samples per channel in the
timeline and append silence to flush delayed audio.

B-frames are disabled by default. For RTMP and SRT mixer publishing,
select an encoder explicitly and request up to the route’s maximum number of consecutive
B-frames. Actual frame ordering depends on the encoder and the content.
The mixer rejects RTMP/SRT settings that require more than four seconds
for reordering before connecting. Allow three groups of `MaxBFrames + 1`
pictures plus 250 ms. All limits fit at 15 fps and above.

When using B-frames, keep sending audio and video on the same clock.
RTMP and SRT hold pictures until audio supplies a common time origin.
If there is no audio source, use `mixer.MixAudio([], pcm, pts)` with a
configured PCM format and a correctly sized buffer on every audio tick
to supply silence. Video alone can time out or end without sending any pictures.

```csharp
var codec = VideoStreamCodec.H264AnnexB;
var route = CodecCapabilities.GetBFrameEncoder(codec)
    ?? throw new NotSupportedException("No B-frame encoder for this codec.");
var encoding = new MediaMixerEncoding
{
    VideoCodec = codec,
    VideoEncoderIdentifier = route.FactoryIdentifier,
    MaxBFrames = 2
};
```

The built-in choices are Media Foundation on Windows and VideoToolbox on
macOS for H.264 and HEVC. For explicit SDR
H.264 or HEVC hardware encoding, pass `"nvenc"` (up to 4 on Windows x64 and Linux) or
`"vaapi"` (up to 16 on Linux) as the second argument to `GetBFrameEncoder`.
Use `CodecCapabilities.CreateHardwareRegistry(backend, codec)` for the same backend.
Windows NVENC requires the [NVIDIA bridge](#nvidia-on-windows-x64).
See [Linux hardware encoding](linux-media.md#hardware-encoding) for
the required native libraries and driver checks. Use a GOP of at least three
on these GPU routes. Choose Main or High for H.264.
Baseline and OpenH264 do not support B-frames. Leave the maximum at zero
for WHIP, HLG and recording. Use `CodecCapabilities.ProbeEncoder` to test
the selected settings on the current device.

For direct encoding, set `VideoEncoderSettings.MaxBFrames` and pass the
factory identifier to `CreateEncoder` explicitly.
Send samples in encoder output order. For RTMP, match
`VideoStreamFormat.MaxBFrames` to the encoder setting. For SRT, match it
only when sending PTS without DTS on both tracks. If you supply explicit
video DTS to SRT, leave `VideoStreamFormat.MaxBFrames` at zero and rebase
both tracks to a shared nonnegative timeline.

On Windows with a B-frame capable H.264 Media Foundation encoder, run
`dotnet run --project validation/desktop-codecs -f net10.0-windows -c Release -- --require-mf-b-frames`
to check Main profile, level 3.2, frame reordering and timestamps through drain.
Use `--require-mf-hevc-b-frames` separately on devices with a B-frame capable
Media Foundation HEVC encoder.

For the former `MediaFoundationDxgiVideoCodec.CreateNvenc` memory input,
pass `CodecCapabilities.CreateHardwareRegistry("nvenc", codec)` to
`VideoCodec.CreateEncoder`. The public `MediaFoundationDxgiVideoCodec`
constructors still accept a `DxgiVideoDevice` for D3D11 textures. In that
case keep a `MediaFoundationRuntime` alive on the same thread for the codec
lifetime. The encoder owns its MF device manager. The caller owns the D3D11 device.

### Audio and video mixing

When upgrading, replace `using HaishinKit.Capture;` with `using HaishinKit.Mixer.Devices;` and rebuild the application. Use `MediaMixerInputs` for managed camera, display, window and microphone tracks. You can still open a device session without creating a mixer.

| Namespace | Types |
| --- | --- |
| `HaishinKit.Mixer` | `MediaMixer`, `ManagedMediaMixer`, `MediaMixerOutput` |
| `HaishinKit.Mixer.Devices` | `MediaDevice`, `MediaDevices`, `MediaDeviceSession`, `MediaMixerInputs` |
| `HaishinKit.Mixer.Screens` | `Screen`, `ScreenObject`, `ScreenFrame`, `ScreenPlacement`, `TextScreenObject`, `ImageScreenObject`, `AssetScreenObject`, `MediaOutputScreenObject`, `TestSignalScreenObject`, `PagScreenObject`, `WebViewScreenObject`, `LottieScreenObject` |
| `HaishinKit.Mixer.Screens.Lottie` | `LottieAsset`, `SkottieSource` |
| `HaishinKit.Mixer.Screens.Pag` | `PagDecoder`, `PagFrameSource` |
| `HaishinKit.Mixer.Screens.Scene` | `SceneFile`, `SceneCollection`, `ScreenObjectSnapshot` |
| `HaishinKit.Mixer.Audio` | `MixerAudioFormat`, `AudioTrack` |
| `HaishinKit.Mixer.Video` | `VideoLayer`, `VideoLayerFormat`, `IVideoCompositor`, `Nv12Compositor` |
| `HaishinKit.Mixer.Graphics` | `VideoCompositor`, `VideoCompositorMode`, `HlgVideoOutput`, `VulkanVideoCompositor`, `VulkanDxgiVideoCompositor`, `VulkanVideoEffect` |

`HaishinKit.Mixer` composes ordered NV12 layers with positioning, nearest-neighbor scaling, clipping and opacity. It also mixes time-aligned PCM16 blocks at a common sample rate into stereo, with per-track gain, mute and channel routing. Callers supply frames and timing. The default compositor runs on the CPU and can be replaced using `IVideoCompositor`, whose current input/output contract is a CPU-accessible NV12 buffer.

For automatic Vulkan selection and CPU recovery, supply a `VideoCompositor` to the mixer. The caller owns it. The existing constructor without a compositor still uses CPU.

```csharp
using var canvas = new HaishinKit.Mixer.Graphics.VideoCompositor();
var mixer = new HaishinKit.Mixer.MediaMixer(1280, 720, canvas);
var frame = new byte[mixer.VideoFrameBytes];
mixer.MixVideo([], frame);
Console.WriteLine($"{canvas.ActiveMode} {canvas.DeviceName} {canvas.LastCompositionTime.TotalMilliseconds:F2} ms");
```

`VideoCompositorMode.Auto` tries Vulkan once. On initialization failure or a device or size limit it renders on CPU, including the failed frame. Check `FallbackReason` for the reason. `Cpu` skips Vulkan entirely and `Vulkan` reports failures to the caller. For P010, use `VideoCompositor.CreateHlg(mode)` and `ComposeHlg` or an AV1 [HLG output](queued-media-recording.md). Composition and encoder selection are independent.

`VulkanVideoCompositor` implements the same NV12 operation on a Vulkan 1.0 compute queue via Silk.NET.Vulkan. It uses host-visible coherent storage buffers and returns CPU-accessible NV12. See the [shared Vulkan shader and Android binding contract](../Mixer/Graphics/Vulkan/Shaders/README.md).

`DxgiVideoDevice`, `VulkanDxgiVideoCompositor` and `MediaFoundationDxgiVideoCodec` compose and encode NV12 on a single adapter without CPU image readback. The path requires a Vulkan 1.1 device that imports a D3D11 R32_UINT shared texture, D3D11.3 with NV12 plane UAVs and a D3D11-aware hardware H.264 MFT. The Vulkan DXGI compositor also exposes monochrome, sepia and mosaic derived from HaishinKit.kt.

When upgrading, change the screen and scene imports to `HaishinKit.Mixer.Screens` and `HaishinKit.Mixer.Screens.Scene` respectively. Update fully qualified type names and rebuild all consumers, including extensions. The `.scene` archive format is unchanged.

For playback, import `HaishinKit.Playback` for `MediaPlaybackClock` and `PlaybackDecoderProbe` on all three desktop platforms. Rebuild clients after updating their imports.

`Screen` evaluates ordered `ScreenObject` instances on a common video and audio timeline. Objects can supply both uncompressed NV12 frames (optional per-pixel alpha) and PCM blocks. Geometry, visibility, opacity and aspect fit control video. Gain, mute and channel routing control audio independently. Hosts provide image/text rasterization and device capture.

### Playback session video

`MediaOutputScreenObject` (type `media`) places the current decoded video from
any `IStreamPlayback` on a screen. This is the C# counterpart of Kotlin's
`MediaOutputScreenObject` and Swift's `StreamScreenObject`. It does not inspect
the URI, choose a transport, open a second decoder or read audio. The playback
owner continues driving its audio clock and connection lifecycle.

```csharp
using HaishinKit.Mixer.Screens;

// playback can be a playback StreamSession or another IStreamPlayback source.
using var remote = new MediaOutputScreenObject(playback);
var inset = remote.CreateScreenObject(Guid.NewGuid(), "Remote",
    new ScreenPlacement(920, 24, 320, 180, Fit: true), zIndex: 2);
screen.AddChild(inset);
// Render with screen.VideoAt(frameIndex). Remove the placement when finished.
screen.RemoveChild(inset.Id);
```

The pull constructor works with the available playback inputs on each target.
The shared session API also accepts an output for managed playback. Use this
callback form when the session already drives delivery. It copies borrowed
video and alpha buffers and ignores PCM.

```csharp
using var remote = new MediaOutputScreenObject();
session.RegisterPlaybackOutput(remote);
try
{
    await session.ConnectAsync();
    // Use remote.CreateScreenObject(...) while the managed session delivers frames.
    await renderUntilStopped();
}
finally
{
    session.UnregisterPlaybackOutput(remote);
    await session.CloseAsync();
}
```

Automatic playback can deliver one picture on several audio ticks.
`MediaOutputScreenObject` and `VideoPreviewOutput` can share their own
read-only copy across ticks when the SDK can identify the same picture.
The preview retains a pending GPU picture once. Dispose each GPU reference
you take from it. External outputs still receive every callback.

For synchronous rendering, keep a separate `PlaybackVideoReader` per consumer.
Use `remote.ReadFrame(reader)` or
`preview.TryTake(reader, out var native, out var packed, out var time)`.
Finish using the CPU pixels and alpha before reusing that reader, and dispose
any acquired native reference. These methods reuse full-size arrays for stable
layouts. Use `GetFrame` or the three-argument `TryTake` when another thread or
a later render needs to retain the CPU frame.

For a new connection, call `Clear()` after the old callback loop has stopped
or create a fresh output. Disposing the screen object drops its frame and
ignores late callbacks. The caller still owns the session and registration.
Only the placement belongs in a scene. Keep connection addresses and credentials
in the host.

### Rounded corners

Set `CornerRadius` per placement in composition pixels. The CPU and Vulkan
compositors apply it after scaling, combining it with source alpha and opacity.
The default is zero. Negative and non-finite values become zero. The effective
radius is capped at half the shorter side of the fitted rectangle or the
aspect-fill viewport. A shared frame can have different radii on different layers.

```csharp
var avatar = image.CreateScreenObject(Guid.NewGuid(), "Avatar", new(24, 24, 120, 120))
    with { CornerRadius = 60 };
var inset = new VideoScreenObject(1) { Placement = new(168, 24, 320, 180), CornerRadius = 12.5 };
```

`VideoScreenObject.Capture()` and `Restore()` use the portable `cornerRadius`
snapshot field shared with Swift and Kotlin. Custom compositors receive
`VideoLayer.CornerRadius` and must implement the mask when blending. For a
positive radius, center the mask of size `MaskWidth` × `MaskHeight` on the
draw rectangle, rounding the offsets down to even pixels as in `ScreenPlacement`.
This preserves the original viewport when aspect fill expands the source.

### Text, image and asset layers

The core SDK exposes `TextScreenObject`, `ImageScreenObject` and `AssetScreenObject`
with scene type identifiers `text`, `image` and `asset`. Each supplies a
`CreateScreenObject` method for use with `Screen`. Creating a placement does
not embed the local file in a scene archive.

```csharp
using HaishinKit.Mixer.Screens;

// Reference HaishinKit.ScreenObjects.All for the Render and Load extension methods.
var title = TextScreenObject.Render("Live", 320, 64, fontSize: 40, color: 0xFFFFFFFF);
var logo = ImageScreenObject.Load("logo.png");
await using var clip = new AssetScreenObject("clip.mp4", loop: true);
var screen = new Screen([
    clip.CreateScreenObject(Guid.NewGuid(), "Movie", new(0, 0, 1280, 720, Fit: true), includeAudio: true),
    logo.CreateScreenObject(Guid.NewGuid(), "Logo", new(16, 16, 128, 128, Fit: true), 1),
    title.CreateScreenObject(Guid.NewGuid(), "Title", new(32, 600, 320, 64), 2)
]);
// Keep the clip alive while the render loop uses screen.VideoAt and screen.AudioAt.
```

Text is a still image. Recreate it after editing the value, pixel size or ARGB
color. Plain text defaults to 32 px white on transparent pixels. Hosts can supply
their own font layout and decoration with `new TextScreenObject(new ScreenText("Live"), render)`.
The callback receives the text properties and returns one `ScreenFrame` on the
calling thread. The mixer retains only the finished frame and text properties.
For uncompressed images the core supports `new ImageScreenObject(frame)` and
`ImageScreenObject.FromBgra32`. The optional [ScreenObjects.All](../Mixer/Screens/All/README.md)
assembly provides C# 14 helpers for text drawing, file loading and decoding image bytes.

An asset starts a [local file player](file-media-player.md) at construction.
It plays once by default and retains its last frame at EOF. Set `Paused` to
hold video and suppress audio. Set `includeAudio: true` on one placement for
48 kHz stereo audio, or call `MixAudio` from a separate host mixer. Use one
audio consumer per asset. Audio blocks are valid until the next distinct request.
Check `Failed` and `AudioUnavailable` for decoder errors. Dispose the owner after
removing its last placement to stop the worker.

### WebView and Lottie layers

`HaishinKit.ScreenObjects.Lottie` provides `LottieScreenObject`, `LottieAsset` and
the C# 14 static extension method `LottieScreenObject.Open`. The core SDK provides
`WebViewScreenObject` and accepts a renderer such as the [macOS WebKit renderer](webkit-source.md).
For the example below, reference [HaishinKit.ScreenObjects.All](../Mixer/Screens/All/README.md)
to get both `LottieScreenObject.Open` and `WebViewScreenObject.Open`.

Each layer owns one `IScreenRenderer`. Multiple placements can sample the latest
immutable frame without advancing the browser or animation. Both layers are video-only.

```csharp
using HaishinKit.Mixer.Screens;
using HaishinKit.Mixer.Screens.Lottie;

var asset = await Task.Run(() => LottieAsset.Load("animation.json"));
await using var animation = LottieScreenObject.Open(asset);
await using var browser = WebViewScreenObject.Open(url, css, 640, 360);
var screen = new Screen([
    browser.CreateScreenObject(Guid.NewGuid(), "Browser", new ScreenPlacement(0, 0, 640, 360)),
    animation.CreateScreenObject(Guid.NewGuid(), "Title", new ScreenPlacement(16, 16, 320, 180, Fit: true), 1)
]);
// Keep both sources alive while sampling screen.VideoAt(frameIndex).
```

| Host | WebView | Lottie |
| --- | --- | --- |
| Windows (`net10.0-windows`) | WebView2 | Skottie |
| Linux (`net10.0`) | Chromium via Playwright | Skottie |
| macOS (`net10.0`) | WebKit | Skottie |

Browser capture defaults to a private session and a 200 ms interval.
[WebViewCaptureOptions](../Mixer/Screens/All/README.md#browser-settings)
controls snapshot timing, optional persistent site data and the data directory.

`LottieScreenObject.Open` uses a worker and needs no browser or UI thread.
The optional `userDataFolder` argument is retained for compatibility and ignored.
A fitted layer uses the original composition ratio even if the viewport is rounded.
Windows hosts that require the bundled lottie-web player can still
[select it explicitly](../Mixer/Screens/All/README.md#explicit-webview2-playback-on-windows).
Open WebView2 on the STA UI thread and keep the UI loop running while awaiting shutdown.

When migrating existing callers, import `HaishinKit.Mixer.Screens.Lottie`
for `LottieAsset` and pass the loaded asset to `LottieScreenObject.Open`.
The platform browser APIs now live in `HaishinKit.Mixer.Screens.WebView`
under `Windows`, `Linux` and `MacOS`.

### Test signal layers

`TestSignalScreenObject` supplies moving 720p color bars and stereo tones (440 Hz
left, 880 Hz right) on the caller's video and audio timelines. It opens no
devices. The original `HaishinKit.Mixer.TestSignal` API remains available.

```csharp
using HaishinKit.Mixer.Screens;

var signal = new TestSignalScreenObject(outputFrameRate: 60);
var layer = signal.CreateScreenObject(Guid.NewGuid(), "Test signal",
    new ScreenPlacement(40, 40, 320, 180, Fit: true), zIndex: 1);
var screen = new Screen([layer]);
var video = screen.VideoAt(0);
var audio = screen.AudioAt(0, 960);
```

Use `layer with { AudioMuted = true }` for a silent overlay. Hiding a layer
only affects its video. Consume the video before advancing to the next
pattern frame because the signal reuses its pixel buffer.

### PAG animation layers

`PagScreenObject` loads local `.pag` files and loops them on the mixer's output
timeline. It exposes a regular `ScreenObject` with an alpha plane, so the scene
can position, scale, and composite it like other visual layers.

The [HaishinKit.ScreenObjects.Pag](packages/HaishinKit.ScreenObjects.Pag.md)
package depends only on the base SDK. Supply libpag separately for playback.
The package implements PAG loading, decoding and frame caching in
[`HaishinKit.Mixer.Screens.Pag`](../Mixer/Screens/Pag).
`PagScreenObject` uses `PagFrameSource` at full resolution and maps mixer frame
indices to animation frames. For time-based previews, use `PagDecoder`.
Both APIs use the same native bindings and own separate decoder handles.

```csharp
using HaishinKit.Mixer.Screens;

using var animation = PagScreenObject.Load("overlay.pag", outputFrameRate: 30);
var layer = animation.CreateScreenObject(Guid.NewGuid(), "Overlay",
    new ScreenPlacement(40, 40, 320, 180, Fit: true), zIndex: 1);
// Add layer to the scene, then remove it before disposing animation.
```

For a preview, create the decoder once and call `Next` on its owner thread.
It accepts files up to 16 MiB with source dimensions up to 4096 px per side.
The decoded long edge is limited to 640 px. The decoder targets 12 fps and
falls back to the source rate for very short animations. The cache directory
is shared by all libpag users in the process.

```csharp
using HaishinKit.Mixer.Screens.Pag;

using var pag = new PagDecoder("clip.pag", cacheDirectory: localCacheDirectory);
var next = pag.Next(elapsedSeconds); // null when the frame index has not changed
```

The optional Windows dependency is Tencent [libpag v4.5.106](https://github.com/Tencent/libpag/tree/v4.5.106).
Follow its Windows prerequisites and dependency sync instructions (`depsync`), then build the
shared library with C exports enabled from an x64 Visual Studio Developer Command Prompt. Use a short checkout path to stay within the Windows path limits of the upstream dependency builds.

```powershell
cmake -S . -B build -G "Visual Studio 17 2022" -A x64 -DPAG_BUILD_SHARED=ON -DPAG_USE_C=ON
cmake --build build --config Release --target pag
```

Put the architecture-matched `libpag.dll` and any required runtime DLLs alongside
the application. The Windows build also accepts Studio's `pag.dll` filename.
Linux uses `libpag.so`. On macOS, `libpag.dylib` can export the original C symbols
or Studio's `hks_pag_*` aliases. libpag is Apache-2.0. If distributing the native build, include
the applicable libpag and bundled third-party license notices.
The decoder reads straight BGRA pixels back into CPU memory and converts them to
NV12 with alpha for the mixer. libpag also needs write access to its per-user cache directory. This layer supplies video only.

## Session lifecycle and mixer inputs

### Shared publishing and playback lifecycle

Both target frameworks support encoded publishing, playback, automatic playback outputs,
session statistics and archives. For mixer publishing, the host supplies the
mixer and drives its clock. Each `MediaMixerOutput` owns one publishing session.

Use `StreamSessionFactory.CreatePublishingSession(destination, format)` for an encoded
publisher or `StreamSessionFactory.CreatePlaybackSession(destination)` for an RTMP(S),
native SRT, or WHEP receiver. Connect with `ConnectAsync`, then send encoded samples
or read decoded frames. Use `CloseAsync` to close the attempt and `DisposeAsync` when done
with the session. Connecting again after close creates a fresh transport.

For native SRT publishing and playback, the destination selects the connection mode.
The default is Caller for a URL with a remote host, and an omitted port on a URL
with a host defaults to 9710. Use
`srt://:9000?mode=listener` to wait for one peer, or
`srt://peer.example:9000?mode=rendezvous&adapter=0.0.0.0&port=9000`
when both peers initiate the connection. Use the `adapter` and `port` query parameters
to bind a local address and port in any mode. For Caller, specifying an adapter
without a local port requests an OS-assigned port.

A native Listener can bind `srt://:0` to let the OS choose its port. For direct
playback with `SrtListener.Play`, read `Endpoint` after bind. For direct
publishing with `SrtStreamSession.PublishAsync`, read `LocalEndpoint` while
the task waits for its peer. `SrtListener.Start` with native transport and port
zero keeps its assigned port reserved across automatic reconnects until disposed.
`SrtSocket.Listen` exposes the bound port through
`LocalEndpoint` immediately. For a publishing or playback `StreamSession`, start `ConnectAsync` and then await
`WaitForLocalEndpointAsync` to share the assigned port with the peer before
awaiting connection. `LocalEndpoint` also gives a snapshot during the attempt.
Caller and Rendezvous report the local address once connected. A reconnect
can choose a different port. If the bound address is a wildcard, share an
address the peer can reach, together with the reported port.
Cancel a pending session connection with its cancellation token or close the session.
Reconnecting opens a fresh socket for the new attempt.

`ReadyState` and `ReadyStateChanged` report Closed, Connecting, Open, and Closing.
Subscribe to `LifecycleChanged` before connecting for ordered connection-attempt,
publish/playback-started, and session-closed notifications. Attempt numbers identify
reconnects. A failed closure can carry an exception. Event handlers run on the
lifecycle worker. Connect cancellation applies to startup. Close cancellation limits
the caller's wait while cleanup proceeds. Stopping a native SRT connection attempt
also interrupts the handshake wait. If WebRTC
resource deletion fails, retry close or disposal before reconnecting. Open means the transport is ready and
playback frames can still be buffering. Existing protocol-specific APIs remain available.

Call `GetStatistics()` on a shared publishing or playback session to sample the active
connection. It returns null before the connection opens, while it closes, or when the
transport has no statistics available. Pass `resetInterval: true` to advance the interval
baseline after sampling. Cumulative counters belong to the current connection.

Use `StreamSessionRegistry` to register custom publishing factories and playback
connectors by URI scheme. New registries start empty. Custom registrations take precedence
over the protocols enabled on the same registry. Each connection attempt calls the chosen factory again.

Subscribe to `LifecycleChanged` for live events and call `GetLifecycleHistory()` for
the last 16 events in order. `StreamSessionRecorder.RecordAsync` can optionally write
live events and periodic transport statistics as JSON lines to a caller-owned writer.
The recorder advances the shared interval baseline and stops when canceled.

For decoded-media callbacks, register an `IStreamPlaybackOutput` and call
`DeliverPlayback` once per iteration from the host playback loop. Each call reads one
audio block and the current video frame for all registered outputs. The existing
`GetAudio` and `GetVideo` methods remain available.

### Registered mixer inputs

Call `AttachAudio(track, source)` and `AttachVideo(track, source)` with a PCM or video
pull delegate. Reusing a track replaces its source, and passing null detaches it.
`AttachVideos` applies several default video registrations together. `HasAudio` and
`HasVideo` report whether a track is registered, including while stopped.

Call `StartRunning()` before the host render loop calls `TryMixAttachedAudio` and
`TryMixAttachedVideo`. These methods pull the registered inputs at the requested sample
or frame index and deliver the timed mix through the existing output registrations.
`StopRunning()` prevents new registered-input pulls and preserves the registrations for a
restart. It does not wait for an in-flight call. Dispose capture resources after stopping
and joining the host render loop.

The host owns capture, timing, buffer lifetimes, and render-loop serialization. Attachment
does not open or dispose devices. Existing direct `MixAudio` and `MixVideo` calls can be
used independently of registration and run state.

To deliver a fixed audio format, construct a `MediaMixer` or `ManagedMediaMixer` with
`new MixerAudioFormat(44_100, 1)` and call the timed `MixAudio` or
`TryMixAttachedAudio` overload without a sample-rate argument. Supply PCM16 and sample
positions at the configured rate. The mixer averages the two routed channels into
mono before clipping. Registered mono output consumers implement
`IFormattedMediaMixerOutput` to receive the channel count, sample rate, and timestamp.
Fixed stereo also works with `IMediaMixerOutput`. Call `AttachAudioAtSampleRate`
on either mixer to opt a registered PCM16 input into sample-rate conversion (8–192 kHz).
The source receives absolute frame positions at its own rate. It must support overlapping
requests and read-ahead for the filter; return null if a complete range is unavailable.
For forward-only capture sources, buffer the requested range or use a capture adapter
that already supplies the mixer's rate. `MediaMixerOutput` derives the encoder's PCM
rate and channel count from the mixer. An unspecified format defaults to 48 kHz stereo.

Use `TrySetAudioTrackMix` to change a registered track's gain and mute. Use
`AttachPrimaryVideo` for track zero with centered aspect-fill placement. `Screen`
supports adding, finding, and removing direct children by ID. In-progress rendering
can finish with its previous children.

Use `ManagedMediaMixer` to register source openers with disposable handles.
For example, to publish from the first camera and microphone to an RTMP destination,
run the following on the render thread (MTA on Windows).

```csharp
using System.Linq;
using HaishinKit.Mixer;
using HaishinKit.Mixer.Devices;
using HaishinKit.Streaming;

using var inputs = new ManagedMediaMixer(854, 480, null, KotlinCompatibilityProfile.AacMixerFormat);
var devices = MediaDevices.ListDevices();
inputs.AttachCamera(0, devices.FirstOrDefault(d => d.Kind == MediaDeviceKind.Camera),
    width: 854, height: 480, frameRate: 30);
inputs.AttachMicrophone(0, devices.FirstOrDefault(d => d.Kind == MediaDeviceKind.Microphone));
inputs.StartRunning();
using var output = MediaMixerOutput.StartPublishing(inputs.Mixer, destination,
    KotlinCompatibilityProfile.AacEncoding);
// Drive video rendering and audio pulls until publication ends.
```

To replace the camera with a display or window, call `inputs.AttachScreen(0, selectedScreen)`
on the same worker. Use `AttachScreenAtSourceSize` to request the original size.
See [screen capture sizing and lifecycle](video-inputs.md).

`StartRunning` opens configured inputs. Each device opener waits up to eight seconds
for initial media. Replacing a running input closes its previous handle on success.
Pass `null` to detach a track. `StopRunning` closes handles and keeps the configuration
for restart. Set gain and mute through the managed mixer to preserve them across restarts.
When a managed microphone becomes audible again after mute or zero gain, it discards
queued audio, partial input blocks and resampler history.
`AttachMicrophone` converts captured audio to the fixed mixer rate or 48 kHz by default.
For a mixer without a fixed format, use `AttachMicrophoneAtSampleRate` and pull audio
at the same rate. Keep output creation, mixing and disposal on the same thread.

### Optional session-managed playback and diagnostics

Register playback outputs and call `RunPlaybackAsync` after connecting to let the
session drive the audio sample timeline. The loop ends when that attempt closes.
The manual delivery and frame reads are still available for callers with their own clock.

`WatchLifecycleAsync` provides an ordered replay followed by live notifications.
`StreamSessionArchive` records to a local directory and lists, reads, exports, and
deletes completed diagnostic recordings. By default, periodic recording advances
the shared statistics interval. Set `resetInterval: false` to preserve it.

Use `MediaMixerEncoding.KotlinDefaults` with `MediaMixerEncoding.CreateKotlinDefaultMixer()`
for 854×480 at 30 fps, H.264 Baseline at 640 kbps, a 60-frame GOP and 96 kbps AAC-LC
with 48 kHz stereo PCM. This preset requests level 3.2 from
Media Foundation, VideoToolbox and OpenH264.

For 64 kbps mono AAC-LC, use `MediaMixerEncoding.KotlinAacLcDefaults` (also exposed as
`KotlinCompatibilityProfile.AacEncoding`) with `MediaMixerEncoding.CreateKotlinDefaultMixer(
audioFormat: KotlinCompatibilityProfile.AacMixerFormat)`. This sets the mixer to
44.1 kHz mono. If Media Foundation rejects 64 kbps, explicitly select
`KotlinCompatibilityProfile.AacEncoding with { AudioBitrate = 96_000 }`.

The SDK RTMP and native SRT playback paths
normalize mono or stereo AAC-LC at standard indexed rates from 7.35 through 48 kHz to 48 kHz stereo PCM.

Create playback with `StreamSessionFactory.CreateManagedPlaybackSession` to
deliver frames to registered outputs automatically on each connection.
Call `SetAutomaticPlayback()` on a closed playback session to start the playback
loop on each successful connection. Register outputs as usual and connect.
Use `SampleAtAsync` to retrieve the last recorded statistics sample at or before
an elapsed time, or `LatestSampleAsync` to retrieve the most recent sample.

`GetStatisticsSnapshot` automatically counts non-empty encoded audio and video
submitted to a publishing session. Counts restart on each connection attempt and
include samples a transport may decline to forward. Configure the optional
`StreamPublishFormat.VideoBitrate` and `AudioBitrate` to include target bitrates.
Use `SetMediaStatisticsSource` while closed to add capture metrics or provide
encoder counters directly. Forward the reset flag to upstream counters. The
existing `GetStatistics` method continues to report connection metrics alone.

By default, missing native SRT counters produce a null snapshot. For a host
that needs to distinguish this from a closed connection, call
`session.GetStatisticsSnapshot(resetInterval: true, includeUnavailableSrt: true)`.
An active SRT session without counters returns a snapshot with
`Connection.IsSrt == true` and `Connection.Srt == null`. Its attempt and
available media statistics, including the applied encoder target, are retained.
A closed or superseded attempt, or a transport without a statistics source,
returns null. Reset the interval once and share the result with all readers.

Keep one `StreamSessionArchive.RecordAsync` running across closes and reconnects
to store one recording with multiple connection attempts. Use `GetSummaryAsync`
for recording totals and per-attempt counts, duration, lifecycle observations
and sample-mean/peak send rates. Rates normally come from successive cumulative counters
within an attempt. `SampleForAttemptAtAsync` and `LatestSampleForAttemptAsync`
filter samples by attempt using the same recording-relative timeline as the
existing queries. Old JSONL remains readable; samples without attempt IDs appear
as unidentified in the summary.
Use `GetEventsAsync` for recent typed lifecycle events and `ReadSendRatePointsAsync`
for the measured send-rate series. Both can filter by a connection attempt.
For charts, `GetSendRateGraphAsync` groups nearby points per attempt and retains each peak.

Use `StreamSessionArchive.RecordWithProgressAsync` with an
`IProgress<StreamSessionRecordingState>` to observe recording start, the latest
statistics sample, retention limits, and completion or failure. Live samples
continue after the archive reaches its byte limit. Polling and interval resets
are shared with the underlying recorder, so use one recorder per session.

Use `ExportSqliteAsync(id, destinationPath)` to export a completed recording as
a standalone SQLite database at a new path. It uses winsqlite3 on Windows and sqlite3 on Linux and macOS.
The `records` table contains the original C# JSON and indexed timeline coordinates.
This is a C# export schema for SQLite tools. Kotlin's Android recorder has its
own schema and JSON fields.

For exchange with the Kotlin Android recording store, use
`ExportKotlinSqliteAsync(id, destinationPath, new KotlinRecordingMetadata("srt", "h264", "aac", 1_800_000))`.
Use the hyphenated recording UUID followed by `.sqlite` as the filename in that
store. Supply the protocol, codecs and nominal video bitrate for the recording.
The export translates lifecycle events and attempts and projects the available
connection counters into Kotlin v1 start/sample/event/end rows. Native SRT rates
retain their native accounting. Other rates use the C# media sampling window,
and unknown required counters are zero. Timestamps are reconstructed from the
recording start and monotonic elapsed time. The export preserves measured RTCP
feedback and encoder statistics when the source records their targets
and generations. Incomplete or ambiguous connection outcomes are interrupted.
Use the normal C# export for the full original payload and C#-specific
measurements. To record directly to Kotlin SQLite, call
`StreamSessionArchive.RecordKotlinSqliteAsync(session, directory, metadata, cancellation: token)`
before connecting. The UUID-named database appears as soon as initialization
commits. Each sampling interval commits the new rows and their summary together,
so a read-only consumer can query the file while recording. Cancel the token
to flush observed events and finish. If writing fails, the last committed
state remains readable as interrupted.

Applications that expose statistics from an active publisher can pass a
`Func<StreamSessionStatisticsSnapshot?>` in place of the session. Supply
interval-normalized snapshots. The callback runs at startup and at each
sampling interval. A null initial snapshot creates no file; a later null ends
the recording and records the publisher's disconnection.

Use `StreamSessionArchive.StartKotlinSqliteRecording` with a publisher callback
to obtain the recording ID at startup and automatically finalize the log at its
payload limit. Supply the latest snapshot from your sampling loop. Return null
at startup if recording cannot begin, and after startup only at disconnection.
Pass through an active SRT snapshot with missing counters to keep recording.

```csharp
var handle = StreamSessionArchive.StartKotlinSqliteRecording(
    readSnapshot, directory, metadata, cancellation: token);
if (handle is null) return;
var path = Path.Combine(directory, $"{handle.Id:D}.sqlite");
var result = await handle.Completion;
Console.WriteLine(result.Limited ? $"Storage limit reached for {path}" : path);
```

The first callback runs synchronously. A null result creates no file. The ID
identifies the intended path. Await `Completion` to observe setup and write
errors. Cancellation during recording or reaching the limit finalizes the
file and leaves the publisher running. The existing `RecordKotlinSqliteAsync`
overloads continue tracking lifecycle events after reaching their budget.

Direct recording defaults to an 8 MiB JSON payload budget. SQLite page and
index overhead is separate. At the limit, the recorder writes a limit event
and reserves room for the final row. Files are never pruned by this API.
SQLite uses write-ahead logging so a reader's open snapshot does not block
sampling. Close live readers and checkpoint the database before copying only
the .sqlite file to an Android recording store; an open reader may prevent
the final checkpoint, leaving a required -wal sidecar.
The existing C# recording APIs still use JSONL and their existing retention policy.

Use `KotlinSqliteRecording.Open(path)` to read a Kotlin v1 SQLite recording from
Android or Windows. `GetSummary()` reports the committed status and whether an
end record exists. `GetLatestSample()` and `GetSampleAt(elapsedNanos)` expose
the original Kotlin statistics object, including encoder statistics when
available. Use `GetEvents()` and `GetSendRatePoints()` for the timeline, or
`KotlinSqliteRecording.List(directory)` to discover UUID-named recordings.
Each query opens the database read-only and sees the latest committed data.
`ExportJsonLinesAsync(destination, cancellation)` streams the original UTF-8
record envelopes in timeline order from one committed snapshot. The caller
owns the destination stream. Finish or cancel a live export before
checkpointing the source database.
Use `ExportSqliteAsync(destinationPath, cancellation)` for a standalone copy
that includes the source's committed WAL rows. This reads one snapshot and
leaves the live recording untouched. The destination must be a new file path.

To opt in to Kotlin-style diagnostic storage limits, construct the archive with
`new StreamSessionArchive(directory, new StreamSessionArchiveRetention())`.
Use a dedicated directory. By default a recording keeps a complete-line prefix
within 8 MiB and the archive retains up to 20 completed recordings and 40 MiB.
The recording summary reports when its byte limit was reached. With no retention
policy, existing archives continue to record without automatic pruning.

`MediaMixerOutput.GetEncodingStatistics` and `GetStatistics` report encoder
generations and the current video target bitrate. Call `SetTargetBitrate` on
the owning render thread. It returns the applied bitrate and can throw if
the encoder rejects the change.

Set `LifecycleEventReserveBytes` (for example, 64 KiB) on the retention policy
to reserve space for lifecycle events after the last statistics sample. A
`RecordingLimit` event marks truncation when space permits. The hard byte limit
still applies, and the summary indicates if lifecycle events ran out of room.

WHIP senders can opt into `RtcVideoBitrateAdaptation.RunAsync` once per
publication. Supply a non-resetting statistics reader and an encoder control
callback that dispatches to its owner thread. The controller follows fresh
receiver estimates up to the configured target, keeps the previous target when
feedback expires or the encoder declines a change, and stops on cancellation.

### Migrating mixer publishers

The Windows-only `CreateManagedPublishingSession` and
`CreateManagedWhipPublishingSession*` factories have been removed from both
session namespaces. Use the same pattern on Windows, Linux and macOS.

```csharp
using HaishinKit.Mixer;
using HaishinKit.Streaming;

// Run on the mixer's render worker. StartPublishing connects and registers the output.
using var output = MediaMixerOutput.StartPublishing(mixer, destination,
    new MediaMixerEncoding(FrameRate: 30, VideoBitrate: 1_800_000) { GopSize = 60 }, token);
StreamSession session = output.Session;
// Keep driving the mixer's timestamped video and audio methods here.
// Check output.TransportCompletion and sample session.GetStatisticsSnapshot() as needed.
```

- Keep inputs, preview and the render clock in the host. Use `ManagedMediaMixer`
  if you want an owner for capture handles. Its `Mixer` can feed multiple outputs.
- Dispose an output on the render worker to detach it and close its session.
  Start another output on the same mixer to reconnect. Each write applies
  backpressure synchronously. Use independent workers for destinations with
  different clocks or blocking behavior, as in the [sample](../exsample/Publishing/Publisher.cs).
- Replace `TrySetVideoTargetBitrateAsync` with `output.SetTargetBitrate(bitsPerSecond)`
  on the render worker. Use `output.RequestKeyFrame()` for a keyframe. Encoder
  support varies. To follow fresh WHIP REMB estimates up to the configured
  bitrate, set `AdaptVideoBitrate = true` as in the sample. The SDK defaults to manual control.
- For a WHIP bearer token or a statistics callback, supply a session factory
  such as `format => StreamSessionFactory.CreatePublishingSession(url, format, bearerToken)`.
  It receives the actual codec configuration before connecting. For selective
  WHIP offers use a transport factory returning `HaishinKit.Streaming.WebRtc.WhipStreamSession`
  with `RequestedTracks` set. Read `session.GetActiveWhipPublishingTracks()`
  before starting inputs. The host chooses tracks explicitly. The output
  initializes both encoders and forwards accepted media only.

Hosts supplying encoded samples can keep using `CreatePublishingSession`.
Automatic playback with `CreateManagedPlaybackSession` is unchanged.

File layers with externally scheduled video can use [`FileMediaAudioBuffer` and `FileMediaAudioDecoder`](file-media-audio.md) for bounded PCM mixing and shared AAC/Opus decoding.

Reusable mixer sources: [macOS WebKit browser capture](webkit-source.md) and [MP4/MPEG-TS file playback](file-media-player.md).

Use the [SDK virtual-camera output API](virtual-camera-output.md) with the
Windows pipe, macOS native or Linux V4L2 connector. On Linux, enumerate writable
loopback nodes with `V4L2VirtualCameraConnector.ListDevices()`. The existing
`VirtualCamera.Start` synchronous API remains available.

Audio hosts can reuse [bounded monitoring and multiple-microphone mixing](audio-monitor-microphones.md) without Studio UI dependencies.
Desktop codec behavior is shared in the SDK: [Windows AAC/AVC, Linux OpenH264 profiles and frame rates and explicit Windows GPU factories](desktop-codec-corrections.md).
Optional browser and animation renderers are available in [HaishinKit.ScreenObjects.All](../Mixer/Screens/All/README.md), keeping WebView2/Playwright/Skia out of the core SDK dependency closure.
Independent encoders/files and publishing queues can use [bounded mixer transfer and portable recording](queued-media-recording.md).

- [HLG to SDR conversion and bounded preview worker](hlg-sdr-conversion.md)
- [Shared video inputs](video-inputs.md)

- [Logical video routing, device-owned sources and portable placements](logical-video-tracks.md)

## Generate the API reference locally

With the .NET 10 SDK on Windows, run these commands from the repository root.

```powershell
dotnet tool restore
dotnet tool run docfx docs/docfx.json
```

The local tool manifest pins DocFX to 2.82.0. DocFX reads the project source and
existing XML comments. NuGet access is required to restore uncached packages.
Generated API metadata is written to `docs/api/` and HTML to `docs/_site/`.
Both directories are ignored by Git. To browse the reference locally, run
`dotnet tool run docfx serve docs/_site` and open `http://localhost:8080/`.

## License

HaishinKit.net is available under the [BSD 3-Clause License](../LICENSE).
See the [redistribution inventory](nuget-licenses.md) for third-party notices and native dependencies.

The publish-side RTMP port is based on HaishinKit.swift revision 0e0ce9e4321fbe2e45ad19283936ae81081db711.
