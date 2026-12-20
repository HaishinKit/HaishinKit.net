# 🍎 macOS desktop sample

The existing Avalonia sample supports macOS camera/microphone input, display/window capture,
speaker monitoring, AAC/Opus audio and RTMP, SRT and WHIP/WHEP. It uses the same scene editor,
publish/receive views and recording commands as the other desktop targets.

## 🔧 Build and launch

The runtime target is macOS 27.2+. Build on a host compatible with Xcode 27.2 or later and macOS
SDK 27, with .NET 10 SDK. Older SDKs cannot compile the AVAudioEngine APIs used by this build.
The signed sample and Homebrew dependencies are supported on macOS 27.2+; earlier macOS versions are unverified and are not claimed by this build. Bundle creation checks native dependency deployment versions and rejects a newer requirement.
Run from the repository root:

```sh
brew install opus pkg-config libvpx aom cmake srt openssl@3
bash exsample/run-macos.sh
```

The first run downloads the pinned libdatachannel 0.25.0 source and builds its media-enabled
shared library. Subsequent runs reuse `exsample/build/network`. The sample builds all codec and
device bridges and copies libsrt/libdatachannel beside the application. Homebrew runtime
dependencies remain installed on the host; this is a development bundle, not a standalone installer.

The launcher creates and ad-hoc signs `exsample/build/macos/HaishinKit.app`, including camera and
microphone usage descriptions, then runs its framework-dependent app host. Use
`bash exsample/run-macos.sh --build-only` to build without launching, followed by
`bash exsample/build-macos-app.sh --from-built` to create the bundle. Finder can launch the bundle.
For a custom Opus library, set both `HAISHINKIT_OPUS_DYLIB` and its matching `HAISHINKIT_OPUS_LICENSE` file.
Set `HAISHINKIT_CODESIGN_IDENTITY` to a development signing identity when stable permission
identity across rebuilds is needed; ad-hoc rebuilds may require granting access again.

## 🎛️ Inputs and sound

Use the existing input selectors and refresh button. Device enumeration never requests capture
permission. Selecting a camera or microphone can request permission; selecting a display/window
can request Screen Recording consent. Manage access for **HaishinKit CSharp** under macOS System
Settings → Privacy & Security. Refresh after granting permission; restart if macOS requests it.
Windows are listed only after Screen Recording has been granted. No system-audio capture is included.

Capture outputs owned SDR NV12; microphone and speaker use stereo PCM16 at 48 kHz. Camera output
can differ from requested dimensions. A suspended camera produces an actionable error rather than
an indefinite wait. Device removal and denied permission are reported through the existing input status.

Use **音声モニター** for the mixed program, or the receive-view mute control for received sound.
The application does not change the system volume or mute state. AAC decoding now supports AAC-LC
mono/stereo at the standard indexed rates from 8 through 96 kHz at the codec boundary.
RTMP/SRT playback accepts 8–48 kHz AAC-LC and renders at 48 kHz. Default H.264/AAC local reception
no longer needs an Opus substitution. The shared publishing controls preserve the selected audio codec when video changes.

## 📡 Streaming and recording

- RTMP(S): H.264; Enhanced RTMP adds HEVC, VP8, VP9, AV1 and Opus.
- SRT: H.264/HEVC with AAC or Opus. The existing sample accepts caller/listener URLs.
- WHIP publishing: H.264/Opus in this sample. WHEP receives H.264, VP8 or VP9 with Opus.
- Recording: macOS and Windows write H.264/AAC MP4; disabling audio creates a video-only file.
  Linux retains H.264/Opus MPEG-TS with a silent track when audio is off. Recording is independent of publishers.
  See [MP4 recording](macos-mp4.md) for the native API and checks.

WHIP needs the actual H.264 SPS/PPS before creating SDP. The VideoToolbox encoder obtains and
caches these using one short-lived probe session, without consuming the live encoder's timestamps.
This briefly uses an additional compression session; unavailable encoder resources are reported.

For local server validation, install MediaMTX separately (`brew install mediamtx`). Start a dedicated
instance on unused loopback ports; do not reuse or stop another task's server. The sample's optional
CLI test entry drives the normal view-model commands and accepts only loopback destinations.
For the following example, start `mediamtx exsample/mediamtx.yml` separately:

```sh
# Start an independent publisher first, then verify decoded samples in the sample UI.
bash exsample/run-macos.sh --interop-receive rtmp://127.0.0.1:21935/test/aac 20
# Use an independent receiver to verify this publication's compressed output.
bash exsample/run-macos.sh --interop-publish http://127.0.0.1:21889/test/rtc/whip 30
# Existing scene, recording and local RTMP start/stop checks:
bash exsample/run-macos.sh --studio-smoke
```

The interop CLI creates no camera/microphone capture and mutes received playback. Video/audio
hashes and RMS establish decoded synthetic content, not physical speaker output or A/V synchronization.
Use an FFmpeg build with SRT/WHIP support for independent peers; a minimal FFmpeg installation may
lack those protocols. Native setup, supported formats and focused tests are described in
[AAC decoding](macos-aac-decoder.md), [audio devices](macos-audio-io.md),
[capture](macos-capture.md), [VideoToolbox](macos-videotoolbox.md) and
[VP8/VP9/AV1](macos-video-codecs.md) and [SRT/WebRTC checks](macos-network.md).

## 🧪 Development checks and limits

Development checks on 2026-12-14 used Apple Silicon/macOS 27.2, Xcode 27.2 and .NET SDK 10.0.405.
AAC-LC fixtures cover all twelve indexed rates in mono/stereo. CoreAudio enumeration, silent speaker
queue consumption, microphone frame delivery and stop/reopen, display capture and an external
software-camera source were checked separately from the signed Avalonia application.
The built-in camera was suspended and microphone PCM was silent; these observations do not prove
physical camera acquisition or non-silent physical microphone input. No system settings were changed.

The signed sample passed scene editing, recording/finalization and local H.264/AAC receive/restart.
An independent FFmpeg H.264/AAC publisher produced 20 seconds of changing video and non-silent PCM
in the sample. The sample also received external WHIP/WHEP for 20 seconds (244 changing displayed frames, non-silent PCM) and published WHIP independently decoded for 22.3 video seconds/24 PCM seconds with 440/880 Hz tones. Synthetic TS recordings independently decoded as H.264/Opus. Network-only interop
checks are development evidence, not a minor-release interoperability certification.

Intel Macs, denied-permission interactions, hot-unplug behavior, physical speaker audibility,
end-to-end latency, A/V synchronization and external/cloud endpoints have not been verified here.
The existing HEVC RTMP SequenceStart replacement can discard delayed frames; this separate
receiver limitation remains documented in the VideoToolbox guide.
