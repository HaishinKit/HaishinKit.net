# 🎬 macOS MP4 recording

The existing Avalonia sample records H.264 with optional 48 kHz stereo AAC-LC in MP4 on macOS.
Turning off recorded audio creates a video-only file, matching Windows. Linux retains H.264/Opus
MPEG-TS. Recording remains independent of the selected publishing codecs and destinations.

`bash exsample/run-macos.sh` builds `libhkmp4.dylib` beside the application. The current development
bundle requires macOS 27.2+, as described in [macOS setup](macos-platform.md). AVAssetWriter encodes
and multiplexes the supplied NV12/PCM; FFmpeg is used only as an independent test decoder.

## 🔧 Library use

Create, call and dispose on one worker thread. Use one timeline starting at zero for both inputs:

```csharp
using HaishinKit.Mixer.Recording;

using var recording = new MacMp4Recording("capture.mp4", 1280, 720,
    frameRate: 30, includeAudio: true);
// Supply packed limited-range BT.601 NV12 and stereo PCM16 at 48 kHz.
recording.OnVideo(videoTime, nv12, 1280, 720);
recording.OnAudio(audioTime, stereo, 48000);
// Dispose finalizes the MP4 synchronously. Supply samples to every enabled track.
```

The parent directory must exist and the destination must not exist. Buffers are copied before
returning. Interleave video/audio callbacks. Pending media is bounded to two seconds per track; video
is additionally limited to 64 MiB, with a minimum of two frames. If capacity remains unavailable for
10 seconds, recording fails instead of dropping media. Video timestamps must increase; audio blocks must not overlap. Finalization can wait
up to 30 seconds. A failed, empty or abandoned recording removes its hidden temporary file; it
never replaces an existing destination. Video-only recordings do not accept audio callbacks.

## 🧪 Validation

```sh
bash validation/macos-mp4/run.sh
```

The synthetic checks cover two-second audio/video and video-only files, thread ownership,
nonincreasing timestamps, empty/failure cleanup and destination protection. Independent FFmpeg
checks H.264/AAC metadata, duration, 60 changing frames and stereo 440/880 Hz tones.
Native budget checks include portrait and narrow frames, using aligned CVPixelBuffer/IOSurface allocation sizes.
`--studio-smoke` additionally exercises the existing sample's recording, copy and close flow.
No camera, microphone or physical audio output is needed. Windows native publishing and Linux
runtime behavior require their respective hosts; cross-build and managed choice validation are separate checks.
