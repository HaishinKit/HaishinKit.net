# macOS AAC publishing PoC

The full sample build requires Xcode 27.2+ with macOS SDK 27; macOS 27.2+ is the runtime target. See [macOS setup](macos-platform.md).

H.264/HEVC video encoding and decoding are now covered by the [VideoToolbox guide](macos-videotoolbox.md); AAC decoding was added separately; see [the decoder guide](macos-aac-decoder.md).

For VP8/VP9/AV1 publishing and playback added after this AAC PoC, see [macOS video codecs](macos-video-codecs.md).

The portable `net10.0` library selects the `av-audio-converter` AAC encoder on macOS. It accepts one interleaved PCM16 block of 1024 samples per channel and returns one independently owned raw AAC-LC access unit. Rebuild the Swift bridge for indexed sample rates from 8 to 48 kHz in mono or stereo. The native encoder checks the requested bitrate. `GetStreamFormat()` supplies AudioSpecificConfig. `Lookahead` comes from AVAudioConverter priming information (2112 samples in the tested environment); the existing mixer offsets video and feeds trailing silence on clean completion. Use and dispose each encoder on one processing thread. The existing GUI stop command cancels its publishing token, so it skips this clean-completion drain; the final encoder-delay interval (about 44 ms at 48 kHz) may be omitted on GUI stop.

## Selecting an AAC rate

`AudioCodec.AacSampleRates` lists the twelve indexed AAC-LC rates in AudioSpecificConfig order.
Check the rate, channel count and bitrate together on a worker thread. For example,
`CodecCapabilities.ProbeEncoder(AudioStreamCodec.AacRaw, new(24000, 2, 96000))` tests
24 kHz stereo at 96 kbit/s. A lower sample rate can require a lower bitrate. Inspect
`encoder.GetStreamFormat()` for the coded rate, channels and AudioSpecificConfig.
File and stream playback may have narrower limits.

| Platform | Default encoding backend | Optional FDK-AAC 2.x encoding |
| --- | --- | --- |
| macOS | AVAudioConverter for 8–48 kHz | 64, 88.2 and 96 kHz with `libfdk-aac.2.dylib` |
| Windows | Media Foundation for 44.1 and 48 kHz | 8–32 kHz and 64, 88.2 and 96 kHz with `libfdk-aac-2.dll` |
| Linux | FDK-AAC for 8–96 kHz with `libfdk-aac.so.2` | Already used for all rates |

Use an architecture-matched FDK-AAC 2.x build with the default 16-bit PCM ABI.
The SDK does not bundle FDK-AAC. Supply it on the native library search path when
using these rates. If it is absent the probe reports `LibraryMissing`, and
encoder creation on macOS or Windows throws `NotSupportedException`. The SDK
preserves the requested sample rate. The optional encoder does not override
native bitrate restrictions at the existing rates.

## Build and launch

Requires Apple Silicon, .NET 10, Xcode command-line tools with Swift, and installed native dependencies (`brew install opus pkg-config libvpx aom cmake srt openssl@3`). No .NET macOS workload is needed. From the repository root:

```sh
bash exsample/run-macos.sh
```

The script builds the existing Avalonia application, `libhkvt.dylib`, `libhkaac.dylib`, `libhkopus.dylib`, `libhkvpx.dylib` and `libhkvideo.dylib`, then copies libopus to the output. The libraries belong beside the managed application. To use another installed Opus library, set `HAISHINKIT_OPUS_DYLIB` to its full path and `HAISHINKIT_OPUS_LICENSE` to its matching license file. The control shim links against that installation, which must remain available.

Use the existing 配信 page, enter a full `rtmp://localhost:port/app/key` or `rtmps://host/app/key` URL, and press 配信開始 / 配信停止. The macOS default is H.264 / AAC-LC; 詳細 exposes the audio codec selection. Audio is the existing stereo test tone. FFmpeg is not used for encoding or publishing.

The Opus shim wraps `opus_encoder_ctl` in fixed-argument C functions. Darwin arm64's variadic calling convention differs from the existing fixed P/Invoke declarations; direct control calls previously crashed the コーデック screen with AccessViolationException. Windows/Linux continue to use their existing calls.

## Codec validation

```sh
dotnet build validation/macos-aac -c Release -p:TargetFrameworks=net10.0
out="$PWD/validation/macos-aac/bin/Release/net10.0"
opus="$(brew --prefix opus)/lib/libopus.dylib"
bash Codecs/Aac/native/build.sh "$out/libhkaac.dylib"
bash Codecs/Opus/native/build.sh "$out/libhkopus.dylib" "$opus"
cp -fL "$opus" "$out/libopus.dylib"
dotnet "$out/MacOSAacValidation.dll" /tmp/macos-aac-validation-output
```

The validator checks default and explicit factory selection, each supported rate/channel combination, block length, unsupported formats, invalid bitrate, disposed sessions, and Opus initialization/encoding. Its ADTS files can be independently decoded with FFmpeg; ADTS is only a validation container, not part of RTMP output.

## Observations — 2026-12-13

Development checks on base revision `0471489` plus this change, macOS 27.2 / Apple Silicon, .NET SDK 10.0.405 / runtime 10.0.16, Xcode 27.2 (27B52), Avalonia 12.2.1, FFmpeg 9.0.2:

- Library, existing desktop sample, and AAC validator: Release build succeeded with zero warnings/errors.
- AAC-LC at 44.1/48 kHz, mono/stereo: decoded successfully; RMS -17.91 to -17.89 dBFS, no NaN/Inf. Each of two simultaneous encoders emitted one packet per input frame. Priming delay: 2112 samples.
- Standalone Opus initialization crashed before the shim; afterward initialization and encoding passed with lookahead 312 samples.
- Existing Avalonia コーデック page and 再確認 completed without a crash; H.264, AAC-LC and Opus encoders were shown as available. macOS H.264/AAC decoding remains unsupported.
- Used the existing 配信 URL field, default H.264/AAC selection, start button, and stop button. Both first publishing and subsequent restart/stop succeeded. Restart capture: 259 H.264 packets and 405 AAC packets; full decode succeeded.
- First localhost RTMP capture: 581 H.264 Baseline video packets at 1280×720, 908 AAC-LC packets at 48 kHz stereo. Full decode succeeded: 929,792 audio samples, RMS -17.020631 dBFS, no NaN/Inf. Video begins at 44 ms, matching the configured AAC priming compensation; perceptual A/V synchronization was not measured.

The local receiver was FFmpeg, used only to save and inspect the stream:

```sh
ffmpeg -hide_banner -listen 1 -i rtmp://127.0.0.1:21935/live/debug \
  -map 0 -c copy -y /tmp/received.flv
ffprobe -v error -count_packets -show_streams /tmp/received.flv
ffmpeg -hide_banner -i /tmp/received.flv -af astats=metadata=0:reset=0 -f null -
```

The initial receiver used `-probesize 32 -analyzeduration 0`, so its startup log temporarily showed the FLV legacy 44.1 kHz field; final inspection of AAC configuration and full decoding confirmed 48 kHz. The subsequent receiver used default probing. The receiver logged an I/O error at sender disconnect and exited 0; captured files decoded successfully.

GUI verification used a temporary `.app` wrapper around the same build for accessibility automation; no new screen was added. Remaining unverified: external services/RTMPS, physical input devices, macOS in-app receiving, recording, Intel, end-to-end latency, freezes and A/V synchronization. This is development PoC evidence, not minor-release interoperability verification. No credentials were used.
