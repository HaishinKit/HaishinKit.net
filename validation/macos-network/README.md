# 🌐 macOS network validation

This harness checks the portable SDK against localhost MediaMTX and an independent FFmpeg peer.
It does not replace the Avalonia sample tests or measure physical playback, latency or A/V sync.
Use H.264 Baseline without B frames, 1280×720 at 30 fps, and 48 kHz stereo audio.

## 🔧 Build

Install .NET 10, Xcode/Swift and native dependencies:

```sh
brew install cmake pkg-config openssl@3 srt opus mediamtx ffmpeg-full
dotnet build validation/macos-network -c Release -p:TargetFrameworks=net10.0
out=validation/macos-network/bin/Release/net10.0
bash Codecs/VideoToolbox/native/build.sh "$out/libhkvt.dylib"
bash Codecs/Aac/native/build.sh "$out/libhkaac.dylib"
opus="$(brew --prefix opus)/lib/libopus.dylib"
bash Codecs/Opus/native/build.sh "$out/libhkopus.dylib" "$opus"
cp -fL "$opus" "$out/libopus.dylib"
bash scripts/build-macos-network.sh "$out"
```

The network build pins libdatachannel 0.25.0 and copies libsrt from Homebrew.
The libraries retain their installed OpenSSL dependencies; this is not a relocatable package.
Set `DEVELOPER_DIR` if the desired Xcode is not selected.

## 🧪 Run

Start a dedicated server in another terminal. Do not stop or reuse unrelated server instances.
The configuration binds only 127.0.0.1, using TCP 21970/21971 and UDP 21972/21973.

```sh
mediamtx validation/macos-network/mediamtx.yml
FFMPEG="$(brew --prefix ffmpeg-full)/bin/ffmpeg" \
  bash validation/macos-network/run.sh /path/to/reference.mp4 /tmp/macos-network-results
```

Supply a 32-second or longer H.264 Baseline/no-B MP4 with AAC-LC 48 kHz stereo, left 440 Hz and
right 880 Hz. The checked development fixture was generated from HaishinKit.swift's test signal;
keep media local and record the actual fixture hash when repeating a test.

The runner performs four separate cases: SDK SRT publish → FFmpeg decode; SDK WHIP publish →
FFmpeg decode through the server's SRT reader; FFmpeg SRT publish → SDK decode; and FFmpeg WHIP
publish → SDK WHEP decode. WebRTC uses Opus. SDK publishers use the C# `TestSignal`, whose tone
amplitude differs from the Swift fixture, so these directions are not identical-source comparisons.

Each sender runs for 34 seconds. FFmpeg discards two seconds of startup media and requests 21 seconds,
then the verifier requires at least 20 actual decoded seconds of both tracks. SDK receivers observe
20 seconds after the first displayed frame and record decoded and pulled PCM separately. Startup,
source encoding and decoded PTS extent are not wall-clock receiver latency. A case has a 90-second SDK
cancellation deadline; normal cases finish within 35 seconds. Artifacts include logs, PCM, frame hashes
and JSON; they are not committed. Every case creates fresh sender/receiver instances.

To exercise either supported SRT consumer block size, set `HK_AUDIO_BLOCK=960` (default) or `1024`.
The receiver asserts returned stereo block sizes and sufficient PCM actually pulled for playback.
This covers the wrapper's managed-clock path after initial join buffering.
