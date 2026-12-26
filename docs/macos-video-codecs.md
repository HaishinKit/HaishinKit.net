# 🍎 macOS VP8 / VP9 / AV1

The full sample build requires Xcode 27.2+ with macOS SDK 27; macOS 27.2+ is the runtime target. See [macOS setup](macos-platform.md).

For H.264/HEVC encoding and decoding, see [VideoToolbox](macos-videotoolbox.md).

The portable C# library and existing Avalonia sample support software encoding and decoding
of 8-bit SDR VP8/VP9 (BT.601/BT.709 or unspecified matrix) through libvpx and AV1 through libaom. Publishing and receiving use
[Enhanced RTMP](https://veovera.org/docs/enhanced/enhanced-rtmp-v2); server support is required.
The portable VP8/VP9 RTMP receive path is shared with [Linux](sdk-guide.md#linux-rtmp-playback).
This is development validation, not release interoperability verification.

## 🔧 Build and launch

On Apple Silicon, install .NET 10 SDK, Xcode command-line tools with Swift, and Homebrew dependencies.
Run from the repository root:

```sh
brew install opus pkg-config libvpx aom cmake srt openssl@3
bash exsample/run-macos.sh
```

The script builds the Release application and native bridges. The dylibs depend on the installed
Homebrew libraries; this is not a self-contained distribution. H.264/AAC encoding remains available
through VideoToolbox/AVAudioConverter; see [AAC setup](macos-aac.md).

In **配信**, choose VP8, VP9 or AV1. Video changes preserve the selected audio; choose Opus explicitly when wanted.
Choose **ローカルで送受信** to view the stream in **視聴** using the first output's settings.
The automated tests use the same publishing and playback paths.

```sh
bash exsample/run-macos.sh --smoke --vp8 --opus
bash exsample/run-macos.sh --smoke --vp9 --opus
bash exsample/run-macos.sh --smoke --av1 --opus
```

Each test uses TCP 19358, closes the app on completion and writes its screenshot to a unique temporary folder; the path is printed.
It checks decoded video/audio, recovery after an audio gap and receiver stall, and stop controls.

## 🧪 Codec validation

```sh
dotnet build validation/macos-video -c Release -p:TargetFrameworks=net10.0
out=validation/macos-video/bin/Release/net10.0
bash Codecs/Vpx/native/build-macos.sh "$out/libhkvpx.dylib"
bash Codecs/Portable/native/build-macos.sh "$out/libhkvideo.dylib"
dotnet "$out/MacOSVideoValidation.dll" /tmp/macos-video-results
for codec in VP80 VP90 AV01; do
  ffmpeg -v error -i "/tmp/macos-video-results/$codec.ivf" -f null -
done
```

To check RTMP capability advertisement for VP8-only and VP9-only registered decoders without native bridges,
build into a separate directory that contains no `libhkvpx.dylib`. The second check verifies that delayed VP8 frames retain the old color metadata when the stream configuration changes:

```sh
dotnet build validation/macos-video -c Release -p:TargetFrameworks=net10.0 -o /tmp/haishinkit-video-capabilities
dotnet /tmp/haishinkit-video-capabilities/MacOSVideoValidation.dll --capabilities-only
dotnet /tmp/haishinkit-video-capabilities/MacOSVideoValidation.dll --drain-colors-only
```

FFmpeg is an independent validation tool, not a runtime dependency.

The harness checks 24 frames per codec at 160×96 / 30 fps, decoded pixel values and timestamps,
keyframe requests, bitrate changes, decoder reset/drain, invalid input and disposal.

## 📋 Development results

Measured on 2026-12-14 with changes based on `7a94042659f9420544a403edf9c61ab9a5cae1ab`:
macOS 27.2 ARM64, Xcode 27.2, .NET SDK 10.0.405, libvpx 1.17.0 and libaom 3.15.3.

| Codec | Codec round trip / independent FFmpeg decode | Existing sample RTMP publish + receive |
| --- | --- | --- |
| VP8 | Passed, 24 frames | Passed, 640×360, non-silent Opus PCM |
| VP9 | Passed, 24 frames | Passed, 640×360, non-silent Opus PCM |
| AV1 | Passed, 24 frames | Passed, 640×360, non-silent Opus PCM |

Release builds of the sample (`net10.0`) and library (`net10.0-windows`, cross-target compilation)
passed with zero warnings/errors. Initial monitor attempts exposed a Linux-only receive guard,
a VP8/VP9 GOP mismatch and a missing portable FourCC allowlist; these were fixed before the passing runs.

The tests use generated video/audio and an in-process loopback receiver. External servers,
Windows/Linux runtime regression tests, Intel Macs, hardware acceleration, HDR/10-bit video,
camera/microphone input, latency and A/V synchronization measurements were not verified.
AAC decoding and speaker playback were added separately; see [macOS platform support](macos-platform.md). H.264/HEVC decoding was added separately; see the VideoToolbox guide above.
VP8/VP9/AV1 publishing in this sample uses RTMP; SRT and WHIP codec support is unchanged.

## AV1 hardware decoding and Main10 HLG

On macOS, the default AV1 decoder tries VideoToolbox after checking for a
registered custom decoder. The portable SDK exposes
`HaishinKit.Codecs.VideoToolbox.VideoToolboxAv1Decoder.IsHardwareSupported`
as a cached platform and bridge probe. Install the bridges before the first probe.
`UsingHardware` on a decoder instance reports whether a hardware-only session
is active. The session requires a compatible in-band sequence header in a
low-overhead AV1 OBU stream. It accepts Main 4:2:0 limited-range SDR or 10-bit
BT.2020 HLG. A missing hardware decoder, rejected configuration, session
creation failure or first keyframe failure falls back to libaom before any
frame is delivered. The decoder keeps its backend for dependent frames.
Reset the decoder to retry hardware after a software fallback.

For both SDR and HLG, `VideoToolboxAv1Decoder` holds standalone sized sequence
headers, temporal delimiters, metadata and padding until the next picture.
Only the picture supplies presentation and decode timestamps. The decoder
rejects more than 65,535 bytes of pending OBUs and discards pending data on
drain, reset or disposal. A delimiter alone never submits an empty sample.

Check split headers, timestamps and buffer limits with a synthetic bridge on
macOS, including Macs without AV1 hardware. Run from the SDK root:

```sh
stub="$(mktemp -d)"
cc -dynamiclib validation/macos-videotoolbox/av1-auxiliary-stub.c -o "$stub/libhkvt.dylib"
DYLD_LIBRARY_PATH="$stub" dotnet run -c Release --project validation/macos-videotoolbox -- --av1-auxiliary
```

To reuse a hardware picture in a mixer, see [native playback](video-surfaces.md).
AV1 SDR uses NV12 and Main10 HLG uses P010. The latter requires explicit
VideoToolbox playback and `preferGpuFrames: true` on the HLG decoder registry.
Run `dotnet run -c Release --project validation/macos-videotoolbox -- --av1-gpu`
to exercise both formats on supported hardware or verify fallback and rejection on older Macs.

Keep `libhkvideo.dylib` for SDR fallback and `libhkaom.dylib` for HLG fallback.
For SDR, select `macos-software` for libaom or `video-toolbox` to require hardware.
For hardware-only RTMP HLG playback, pass
`CodecCapabilities.CreateHlgDecoderRegistry("video-toolbox", VideoStreamCodec.Av1)`
with `rtmpHlgPlayback: true`. This selection disables software fallback for AV1.
HEVC still uses its default decoder when available. For direct use, construct `new VideoToolboxAv1Decoder(output,
hlg: true, requireHardware: true)`. Vulkan Video AV1 decoding is unavailable on macOS.

Enable `HlgPlayback` before starting an Enhanced RTMP(S) input. Check
`ProbeHlgAv1Decoder()` on a worker thread. By default the SDK advertises `av01` in HLG
mode when hardware support or the HLG software decoder is available. HEVC HLG
availability depends independently on VideoToolbox.

The software decoder accepts limited-range 10-bit 4:2:0 AV1 with BT.2020
primaries, HLG transfer and a BT.2020 non-constant-luminance matrix. It
checks the bitstream and returns packed `P010HlgBt2020` frames. Use
`HlgSdrConversionWorker` for an SDR preview.

Build the development bridges with Homebrew libaom and run the local AV1
HLG and Opus loopback from the SDK root. The check also verifies rejection
of a PQ keyframe.

```sh
out="$(mktemp -d)"
cmake -S Codecs/Aom/native -B "$out" -DCMAKE_BUILD_TYPE=Release
cmake --build "$out"
bash Codecs/VideoToolbox/native/build.sh "$out/libhkvt.dylib"
bash Codecs/Portable/native/build-macos.sh "$out/libhkvideo.dylib"
bash validation/macos-videotoolbox/av1-fallback.sh "$out"
DYLD_LIBRARY_PATH="$out" dotnet run -c Release --project validation/macos-videotoolbox -- --av1
DYLD_LIBRARY_PATH="$out" dotnet run -c Release -f net10.0 --project validation/desktop-codecs -- --av1-timing
opus="$(brew --prefix opus)/lib"
bash Codecs/Opus/native/build.sh "$out/libhkopus.dylib" "$opus/libopus.dylib"
DYLD_LIBRARY_PATH="$out:$opus" dotnet run -c Release --project validation/macos-videotoolbox -- --av1-hlg-rtmp
```

`--av1` reports the actual SDR and HLG backends. On an AV1-capable Mac,
repeat it with `--hardware-av1` to fail if either decoder uses software.
The fallback script simulates a positive hardware probe followed by session
creation failure and checks both formats with real libaom. `--av1-timing` selects
libaom explicitly and checks SDR and HLG frame durations across frame rate changes,
timestamp discontinuities and decoder resets.

With the HEVC bridge and Opus available, run `validation/linux-hevc-hlg` with
`--rtmp` to check HEVC playback and the advertised HLG formats. Run a separate
process with `--rtmp --without-av1` and no hkaom bridge to verify that HEVC
remains available and `av01` is advertised only with hardware support.

## HEVC Main10 HLG

Rebuild the VideoToolbox bridge with `Codecs/VideoToolbox/native/build.sh`. The SDR path stays NV12. Enhanced RTMP(S) HLG is opt-in and accepts limited-range 10-bit HEVC with BT.2020 primaries, HLG transfer and the BT.2020 non-constant-luminance matrix. PQ, missing signaling and full-range input are rejected.

- Before starting an RTMP input, set `HlgPlayback = true` and run `ProbeHlgHevcDecoder()` on a worker thread. The first probe decodes a small Main10 picture. The returned screen frame contains packed P010. Keep it for HDR composition and use `HlgSdrConversionWorker` for an SDR monitor.
- Check `HlgVideoOutput.ProbeEncoder(VideoStreamCodec.HevcAnnexB, settings)` on a worker thread. Use `new HlgVideoOutput(width, height, VideoStreamCodec.HevcAnnexB, VideoCompositorMode.Auto)` for each destination. Pass its registry to `MediaMixerOutput.StartPublishing` and feed the P010 frames returned by `Compose`. The existing `VideoToolboxHlgEncoderFactory` remains available for hosts with a separate P010 pipeline.
- To require HEVC Main10 hardware, pass `"video-toolbox"` to the encoder probe and output constructor. Use `CodecCapabilities.ProbeHlgDecoder(VideoStreamCodec.HevcAnnexB, "video-toolbox")` and `CodecCapabilities.CreateHlgDecoderRegistry("video-toolbox", VideoStreamCodec.HevcAnnexB)` for playback. Explicit selection requires the current `libhkvt.dylib` and fails if the requested session cannot be created. The default route retains the original bridge entry points. Keep `MaxBFrames` at zero.

- Deliver P010 from `P010HlgCompositor.Compose` or `VulkanVideoCompositor.CreateHlg()` to that output. The CPU path mixes SDR and HLG in display light and preserves a full-size opaque P010 layer without conversion. Never feed an NV12 mixer buffer directly to the HLG encoder.

With the rebuilt native libraries on the loader path, run these checks locally from the SDK root.

```sh
dotnet run -c Release --project validation/hlg-composition
dotnet run -c Release --project validation/linux-hevc-hlg -- --rtmp
dotnet run -c Release --project validation/hlg-output -- --video-toolbox /tmp/hardware-main10.hevc
dotnet run -c Release --project validation/macos-videotoolbox -- --hlg-encode /tmp/studio-main10.hevc
dotnet run -c Release --project validation/macos-videotoolbox -- --hlg-rtmp
```
