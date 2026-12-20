# Audio for externally scheduled file layers

`FileMediaAudioBuffer` and `FileMediaAudioDecoder` are public SDK APIs shared by
Windows, Linux and macOS. They replace Studio's local playback buffer and linked
AAC decoder sources. Live RTMP/SRT/WHEP keeps its existing scheduler; the two
paths share only the internal decoded-PCM sink contract and codec implementations.

The file owner schedules video, feeds source timestamps to `Present`, and mixes
48 kHz stereo PCM into its output buffer. A decoder belongs to one processing
thread. The buffer synchronizes the decoder and mixer threads.

```csharp
using HaishinKit.Playback;

var audio = new FileMediaAudioBuffer(retainedSamples: 48000 * 2 * 8);
using var decoder = new FileMediaAudioDecoder(audio, () => ReportUnsupportedAudio());
decoder.Aac(audioSpecificConfig, accessUnit, sourcePts);
audio.Present(displayedVideoPts);
audio.Mix(outputStereoPcm, gain: 100);
```

For MPEG-TS payloads use `Transport(streamType, payload, pts)`: 0x0f is ADTS
AAC-LC, 0x06 is the existing MPEG-TS Opus framing. AAC uses Media Foundation on
Windows, AVAudioConverter on macOS, and the existing FDK-AAC path on Linux.
Native codec dependencies must still be packaged by the host.

The buffer compensates for 40 ms of video/audio presentation latency. Its default
cursor advances monotonically when a video callback is late, while skipping
forward after a gap larger than 100 ms. Call `Reset()` and recreate the decoder
on a loop or seek; decreasing `Present()` alone does not seek audio. Muting with
zero gain still consumes PCM. A temporarily empty decode queue does not advance
the cursor beyond decoded audio, so late-arriving file PCM can resume without
replaying old samples. The buffer adds into output PCM with saturation.
`AddAudio` takes ownership of an interleaved stereo array; do not mutate it after
queuing it.

A positive sample budget is also limited to 4096 blocks. Zero retains the legacy
32-block policy for standalone buffers. The SDK file player and Studio layers
use an eight-second budget and a monotonic cursor on all three desktop targets.
Extreme decode-ahead beyond the configured budget drops
oldest blocks. Unsupported audio invokes the decoder callback once and disables
subsequent input on that decoder instance.

For file video use `VideoCodecRegistry.Shared.CreateDecoder` with
`factoryIdentifier: "video-toolbox-file"` on macOS, or instantiate
`VideoToolboxFileDecoderFactory`. Build its bridge with:

```sh
MACOSX_DEPLOYMENT_TARGET=15.5 bash Codecs/VideoToolbox/native/build-file.sh /absolute/output/libhkvtfile.dylib
```

This opt-in H.264 SDR factory migrates Studio's conservative DPB window, bounded
BGRA queue (32 frames / 256 MiB), 4096-pixel dimension limit and Drain/Reset.
Managed output is an independently owned `ScreenFrame`; duration is zero and
the file owner supplies presentation scheduling. The low-latency
`video-toolbox` live decoder stays separate: simply using it for interleaved
MPEG-TS file layers can starve audio while video presentation blocks the demuxer.
Studio's original native sources and old dylib are removed; the bridge now
belongs to the SDK. This does not expand Studio's formats to HEVC or HDR.

Validation:

```sh
dotnet run --project validation/file-media-audio/FileMediaAudioValidation.csproj
dotnet build HaishinKit.csharp.csproj -p:TargetFrameworks=net10.0-windows
```

The deterministic test covers a stalled video clock, explicit seek/reset,
bounded queues, gain saturation, mute progression, legacy block retention and
unsupported AAC reporting. `validation/macos-videotoolbox --file` verifies file decoder ordering, owned
frames, Drain/Reset/disposal and reentrant callbacks. `file-decoder.py` tests
45 real B-frames through the migrated native bridge. The existing live decoder tests
cover external B-frames, original PTS/DTS, low-delay streams, Drain/Reset and
callback disposal. Studio additionally verifies actual AAC file layers and
independently decodes their mixer recordings. Physical Windows/Linux playback
is outside the macOS validation performed for this migration.
