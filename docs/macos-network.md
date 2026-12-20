# 🌐 macOS SRT and WebRTC checks

The portable SDK can publish and receive SRT H.264/AAC-LC and WHIP/WHEP H.264/Opus on macOS
with the native dependencies prepared by `scripts/build-macos-network.sh`.
[Build and repeat the checks](../validation/macos-network/README.md). These results are SDK harness
checks; normal Avalonia sample validation is recorded separately.

## 📋 Development observations

Measured on 2026-12-14, macOS 27.2 ARM64, .NET SDK 10.0.405, Xcode 27.2, MediaMTX
`v1.22.1-dirty` from Homebrew, libsrt 1.5.7, libdatachannel 0.25.0
(`af4d275e6a61ba3da7ed83dec8d2edb63f51a2bc`) and FFmpeg-full 9.1.
Code is based on SDK `93aeba4` with the AAC decoder, SRT managed-clock wrapper and VideoToolbox
upfront-AVC-header changes included in this update.

| Case | Video | PCM audio | Result |
| --- | --- | --- | --- |
| SDK SRT → MediaMTX → FFmpeg | 600 distinct 720p frames, 20.000 s, no PTS backsteps | 20.000 s, L/R RMS 0.14137/0.14139 | Passed |
| SDK WHIP → MediaMTX → FFmpeg SRT reader | 629 distinct 720p frames, 20.9667 s, no PTS backsteps | 21.000 s, L/R RMS 0.14142/0.14118 | Passed |
| FFmpeg SRT → MediaMTX → SDK | 618 decoded frames, 601 distinct presented hashes, 20.5667 s decoded PTS extent | 21.6107 s decoded; 20.040 s pulled for playback | Passed |
| FFmpeg WHIP → MediaMTX → SDK WHEP | 640 decoded frames, 287 distinct presented hashes, 21.300 s decoded PTS extent | 22.300 s decoded; 20.020 s pulled for playback | Passed |

All audio was 48 kHz stereo with left 440 Hz/right 880 Hz. Central one-second tone fractions exceeded
0.99996; SDK receiver RMS was approximately 0.0565 per channel. Sender directions used the C# test
signal (20% peak); receiver directions used the Swift fixture (about 8% peak). These are PCM decoder
measurements, not proof of sound from speakers. Distinct hashes establish image change, not display FPS.

The common receiver fixture is a 40-second H.264 Baseline level 3.1/no-B + AAC-LC MP4, generated from
HaishinKit.swift `f09220b7b37491adffe8c9d570be711eaf90df70`, SHA-256
`47cd664f69540a7d42a1ba7a3f1fa812a9409621bdbe25e42e886f98d381043d`.
SRT copied its encoded tracks; FFmpeg WHIP copied H.264 and converted AAC to Opus.

## 🔎 Retries and boundaries

- Initial external attempts used a different FFmpeg binary without SRT protocol support; those attempts
  are invalid tool/setup trials. The full binary was used for the passing cases.
- SDK SRT receive initially decoded media but returned no image: its direct wrapper clock remained
  behind frames dropped from the bounded join queue. Delegating the wrapper to the existing managed
  playback clock fixed startup without changing the shared buffer or legacy 1024-only inner API.
  Separate five-second checks passed with both 960- and 1024-frame pulls (5.020/5.0133 s pulled PCM).
- Initial WHIP publishing lacked upfront SPS/profile metadata and correctly failed SDP compatibility
  validation. The VideoToolbox header change fixed this; SDP checks were retained.
- An initial sender capture contained only 18.5 decoded video seconds despite 20 seconds of audio.
  A later WHIP capture was one frame short of 20 seconds. These were diagnostic trials; the table
  uses measured intervals of at least 20 seconds after startup media was excluded.

Each case used newly created SDK and FFmpeg instances, and publishers/receivers were disposed or stopped
when complete. This does not establish same-instance reconnect, packet-loss recovery, physical playback,
end-to-end latency, freezes or A/V synchronization. All listeners and traffic were localhost only;
external services, Windows/Linux runtime, HEVC/VP codecs and release interoperability were not checked.
