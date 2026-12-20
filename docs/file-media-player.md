# MP4 / MPEG-TS mixer file playback

For a scene placement, use [AssetScreenObject](sdk-guide.md#text-image-and-asset-layers).
It plays once by default. Studio explicitly requests looping.

`HaishinKit.Playback.FileMediaPlayer` owns file parsing, decoding and the
presentation worker previously implemented by Studio. It uses the SDK's
`FileMediaAudioBuffer`, `FileMediaAudioDecoder` and registered video codecs.
No Studio or UI framework sources are needed.

```csharp
await using var player = new FileMediaPlayer("clip.mp4", loop: true);
// Poll immutable video from the host's mixer/update loop:
ScreenFrame? video = player.Latest;
// Mix 48 kHz stereo into an existing output block, with percentage gain:
if (!player.Paused && !player.Failed) player.Audio.Mix(outputStereoPcm, gain: 100);
player.Paused = true;
// Dispose() cancels without blocking; await Completion or DisposeAsync() to finish.
```

Each instance has one long-running decoder worker (MTA on Windows). Pausing
stops its presentation clock; callers also stop requesting PCM while paused.
`Latest` stays stable while paused. Each loop resets the clock, audio buffer and
decoder, including Drain at EOF. `CompletedLoops` reports drained passes.
`loop: false` completes once and retains the last frame until disposal. Disposal
is idempotent and clears frames/audio after the worker exits.

Missing/malformed files and unsupported video set `Failed` and complete the
worker; invalid constructor paths throw an argument exception. Unsupported
file audio sets `AudioUnavailable` while playable video continues. These generic
states avoid exposing file paths in errors. Hosts own scene visibility, gain,
notification text and the number of concurrently playing files.

## Choosing a video decoder

`FileMediaPlayer` and `AssetScreenObject` accept an optional `videoDecoders` registry.
Both prefer the first available registered H.264 decoder, including registrations
on `VideoCodecRegistry.Shared` when no registry is supplied. A factory that accepts
the codec and then fails to create its decoder causes playback to fail.
Custom decoders should deliver frames in presentation order, emit delayed pictures
from `Drain`, and handle `Reset` before a loop.

For example, require a specific H.264 hardware decoder for one asset using a
backend name from `CodecCapabilities.HardwareDecoders`. Selection is local to
the asset. The device and driver must support the file.

```csharp
var registry = CodecCapabilities.CreateHardwareDecoderRegistry(backend, VideoStreamCodec.H264AnnexB);
await using var clip = new AssetScreenObject(path, loop: true, videoDecoders: registry);
```

## Scope and limits

- Local H.264 SDR MP4/M4V and MPEG-TS, up to 128 MiB and 4096 pixels per side.
- Standard MP4 sample tables and Studio's one-sample fragmented MP4 layout;
  this is not a complete ISO BMFF reader. MP4 limits are 108000 video samples
  and 180000 audio samples; presentation timestamps are limited to one hour.
- The first decoded video frame starts the presentation clock. The MP4 reader
  preserves the portable recorder's leading empty edit in the track timestamps.
  Playback starts mixing audio about 40 ms before that first picture, so it
  can skip earlier audio even when the file contains it.
- MP4/M4V/TS AAC-LC (8–48 kHz, mono/stereo), plus existing MPEG-TS Opus framing.
  Output audio is resampled to 48 kHz stereo by the existing SDK codec path.
- Without a matching registration, macOS uses `video-toolbox-file` from
  `libhkvtfile.dylib` to retain its file-specific reorder window. Windows and
  Linux use their default H.264 decoders.
- The file reader looks ahead about half a second to supply audio while
  video waits for its presentation time. For MPEG-TS the extra compressed
  picture queue is limited to 32 access units and 8 MiB.
- Windows, Linux and macOS retain up to eight seconds of 48 kHz stereo PCM
  (at most 4096 blocks). Late video cannot rewind consumed audio. After a loop
  reset, an empty queue waits for the first decoded samples.
- No new seek controls, HEVC/HDR file support, network URLs or browser behavior
  are added. Native decoder dependencies must still be packaged by the host.

The internal MP4 reader and existing MPEG-TS reader now remain inside the SDK
assembly. Studio no longer links `TransportStreamReader.cs` or owns an MP4 parser.
See [file audio and decoders](file-media-audio.md) for lower-level primitives.

Validation:

```sh
dotnet run --project validation/file-media-player/FileMediaPlayerValidation.csproj
# With a folder containing stereo.mp4, fragmented.mp4 and mono.ts fixtures:
dotnet run --project validation/file-media-player/FileMediaPlayerValidation.csproj -- /absolute/fixtures
```

Append `video-toolbox` on macOS or `nvdec` on Windows/Linux after the fixture
folder to exercise an explicit hardware decoder. The fragmented MP4 fixture
must follow the SDK recorder layout.

Without fixtures this checks registration order, failure handling, decoder
drain/reset, malformed files and repeated disposal. Real SDK
playback checks changing frames/PCM, pause/resume, two loops, single-play
completion, teardown while paused, and unsupported-audio/video continuity.
Studio's packaged tests additionally decode actual mixer recordings, check
mute/unmute/removal, and exercise TS/Opus. Windows builds are cross-compiled;
Windows/Linux runtime playback is not covered by the macOS validation.
