# 🍎 macOS VideoToolbox

The full sample build requires Xcode 27.2+ with macOS SDK 27; macOS 27.2+ is the runtime target. See [macOS setup](macos-platform.md).

The portable C# target uses VideoToolbox for H.264 and HEVC (H.265) encoding and decoding.
Encoders accept packed, limited-range BT.601 NV12 and emit Annex B access units, including
SPS/PPS (and HEVC VPS) on keyframes. H.264 supports Baseline/Main/High with automatic level
selection or an explicit `H264Level` of 30–32, 40–42 or 50–52. HEVC encoding uses Main.
Rebuild `libhkvt.dylib` before using explicit levels or requesting B-frames.
For B-frames, select `video-toolbox` explicitly or use `video-toolbox-hardware`
with a hardware registry. Use H.264 Main or High, or HEVC, and drain delayed
packets at the end. Explicit H.264 profile and level settings do not apply to HEVC.

Decoders accept one Annex B access unit per `Push`, including parameter sets before the first
picture. One active parameter set per NAL type is supported; streams requiring concurrent
VPS/SPS/PPS IDs are outside this bridge's scope. Output is independently owned 8-bit NV12
normalized to limited-range BT.601.
BT.601/BT.709 and unspecified matrices are supported; HDR and other color matrices are rejected.
Actual format and hardware availability still depend on VideoToolbox session creation.
Hardware acceleration is enabled for encoding, with system-selected decoding; this does not
promise a hardware backend on every Mac.

## 🔧 Build and launch

On Apple Silicon, install .NET 10 SDK, Xcode with Swift, and the sample's native dependencies:

```sh
brew install opus pkg-config libvpx aom cmake srt openssl@3
bash exsample/run-macos.sh
```

The script builds the Release app and `libhkvt.dylib`, including encoder and decoder exports.
Rebuild the dylib when updating from the original H.264-only encoder. For device/streaming setup, see [macOS platform support](macos-platform.md). No .NET macOS workload is needed.

The existing **配信** view offers H.264 and HEVC. Video changes preserve the selected audio; choose
Opus explicitly when wanted. H.264/AAC remains the studio publishing default; AAC decoding was added separately in the
[macOS platform work](macos-platform.md). Start **視聴 → RTMP ローカル待ち受け**, then
publish to that loopback port. HEVC needs an Enhanced RTMP-compatible receiver/server.
Use **配信 → ローカルで送受信** for a one-click test with the same settings.

```sh
bash exsample/run-macos.sh --smoke --opus
bash exsample/run-macos.sh --smoke --hevc --opus
```

These checks publish generated video and Opus to the local receiver on TCP 19358, verify decoded
video and non-silent PCM, recover from an audio gap and receiver stall, then stop both connections.
The screenshot is saved to a unique temporary folder and its path is printed.
Speaker output, capture devices, SRT/WHIP interoperability and recording are outside these checks.

## 🧪 Codec checks

Run from the repository root:

```sh
dotnet build validation/macos-videotoolbox -c Release -p:TargetFrameworks=net10.0
out=validation/macos-videotoolbox/bin/Release/net10.0
bash Codecs/VideoToolbox/native/build.sh "$out/libhkvt.dylib"
dotnet "$out/MacOSVideoToolboxValidation.dll" /tmp/macos-videotoolbox-results
ffmpeg -v error -i /tmp/macos-videotoolbox-results/video.h264 -f null -
ffmpeg -v error -i /tmp/macos-videotoolbox-results/video.h265 -f null -
dotnet "$out/MacOSVideoToolboxValidation.dll" --durations
bash validation/macos-videotoolbox/external-frames.sh
```

FFmpeg with libx264/libx265 is used only for independent validation, not by the library at runtime.
The native build uses the currently selected Xcode; set `DEVELOPER_DIR` if needed.
The bridges are used by the existing `VideoCodec`/`VideoCodecRegistry` API with factory identifier
`video-toolbox`. Explicit registrations retain priority over platform defaults.

Create, use and dispose a codec on one processing thread. Native callbacks copy output into a
synchronized queue; managed output callbacks run on the owning thread during `Push` or `Drain`.
`Reset` discards buffered output and parameter sets; provide parameter sets with the next keyframe.
`Drain` emits delayed frames and prevents further input until reset. Format changes through the
codec API drain the old native session before replacement. If `SequenceStart` changes the
configuration without a `SequenceEnd`, the RTMP receiver drains delayed HEVC pictures only
when the next keyframe's DTS continues the previous timeline.
See the [HLG loopback check](video-surfaces.md#hlg-configuration-changes-during-playback).

B-frame output is ordered by PTS: HEVC uses the SPS reorder depth; H.264 Baseline uses zero
buffering, and Main/High use the SPS VUI restriction when present. Without that restriction,
AVC conservatively retains up to 16 frames, adding startup delay and limiting low-frame-rate
live playback. Supply original PTS and DTS for reordered input and use
`Drain` for complete final output. Frame duration uses consecutive output PTS for positive gaps
up to 250 ms; the first frame and discontinuities use the native duration (normally 1/30 second).
The live viewer clears queued media on disconnect.

## 📋 Development results

2026-12-14, changes based on `1794f6da267461647e098ad394c52dab7a838970`:
macOS 27.2 ARM64, Xcode 27.2, .NET SDK 10.0.405.

| Check | H.264 | HEVC |
| --- | --- | --- |
| 24-frame encode/decode, NV12 values and PTS | Passed | Passed |
| 15/24/60fps duration and reset history | Passed | Passed |
| Keyframe request, bitrate change, drain/reset/disposal | Passed | Passed |
| Output callback disposal/reset and resolution change (direct codec API) | Passed | Passed |
| Independent FFmpeg decoding | Passed | Passed |
| H.264 Main/High, 5fps without B frames: output before Drain | Passed | N/A |
| External libx264/libx265 B-frame decode, PTS/DTS ordering | Passed | Passed |
| Existing sample RTMP send/receive, 640×360 + non-silent Opus | Passed | Passed |

Initial B-frame checks exposed decode-order callbacks. A bounded PTS queue fixed both codec tests.
Windows sample cross-compilation is checked separately from runtime behavior. Intel Macs,
Windows/Linux runtime regression checks, external RTMPS services, hardware-backend identification,
HDR/10-bit input, end-to-end latency and A/V synchronization were not verified.
These are development checks, not release interoperability verification.

## 📚 Reference

Session setup, output callbacks, format-change invalidation and delayed-frame completion follow
[HaishinKit.swift](https://github.com/HaishinKit/HaishinKit.swift/tree/f09220b7b37491adffe8c9d570be711eaf90df70/HaishinKit/Sources/Codec)
and its [decompression extension](https://github.com/HaishinKit/HaishinKit.swift/blob/f09220b7b37491adffe8c9d570be711eaf90df70/HaishinKit/Sources/Extension/VTDecompressionSession%2BExtension.swift).
The bridge adapts that lifecycle to the C# synchronous output contract and packed NV12 mixer.

## Externally scheduled file layers

`VideoToolboxFileDecoderFactory` is an opt-in H.264/SDR factory migrated from
Studio. Use `factoryIdentifier: "video-toolbox-file"` and package the separately
built `libhkvtfile.dylib`. It preserves conservative file decode-ahead and bounded
BGRA output; it does not replace the low-latency live decoder. See
[file audio and video scheduling](file-media-audio.md) for the build command,
limits and validation.
