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
`Latest` stays stable while paused. Each loop resets the clock and audio buffer.
The worker resets the video decoder or releases it if the selected video track
changed. At EOF, `CompletedLoops` counts a pass only after `Drain` finishes
with at least one picture presented during the pass. Stopping during the
last input or drain preserves the previous count. A synchronous decoder may
finish its current call after cancellation. The worker ignores late pictures
and still reports decoder errors through `Failed`.
`loop: false` completes once and retains the last frame until disposal. Repeated
disposal is safe. A cancelled worker clears its frames and queued PCM on exit.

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
from `Drain`, and handle `Reset` before a loop or after an interruption.

On macOS, `VideoToolboxFileDecoderFactory` pins the H.264 access unit only
for the native call inside `Push`. The bridge copies the parameter sets and
sample bytes it needs for delayed decoding. The caller can reuse the input
after `Push` returns. Output pictures still have their own storage.

For example, require a specific H.264 hardware decoder for one asset using a
backend name from `CodecCapabilities.HardwareDecoders`. Selection is local to
the asset. The device and driver must support the file.

```csharp
var registry = CodecCapabilities.CreateHardwareDecoderRegistry(backend, VideoStreamCodec.H264AnnexB);
await using var clip = new AssetScreenObject(path, loop: true, videoDecoders: registry);
```

## MPEG-TS video recovery

An uninterrupted start passes timestamped H.264 data to the decoder without
requiring an initial IDR.
After video packet loss or a timestamp rollback, playback waits for a timestamped
IDR with SPS and PPS from the selected track. The file player and SRT share the
[same recovery checks](ts-multitrack.md#selecting-tracks), including support for
parameter sets in separate PES packets without timestamps.

The file player submits pictures queued before the gap to the original decoder
and drains its delayed output. Once presentation has started and audio is
available, timestamps on skipped pictures keep the reader about half a second
ahead of the presentation clock. This lets the mixer consume audio during a
long IDR wait. The player resets the decoder before the recovery IDR.
When the video PID changes or disappears and returns, playback discards the old
SPS and PPS and creates a fresh decoder for the new track's first configured IDR.
If a segment ends while waiting for an IDR, only previously accepted pictures
play. With audio present, the clock continues to the last skipped video timestamp
before the next loop or Opus timeline reset clears the buffer.

## Scope and limits

- Local H.264 SDR MP4/M4V and MPEG-TS, up to 128 MiB and 4096 pixels per side.
- MP4 playback keeps a sample index and reads media from the open file on
  demand. Keep the file unchanged until playback ends. Replaying a loop
  reuses the index and buffers and can read the same media again. The
  reader caches eight 4 KiB pages and uses a separate buffer for larger
  samples. Individual samples and assembled Annex B access units are
  limited to 8 MiB each. Interleaved tracks can cause
  overlapping reads and a fragmented file still requires a scan of its
  fragment headers at startup.
- Standard MP4 sample tables and Studio's one-sample fragmented MP4 layout;
  this is not a complete ISO BMFF reader. MP4 limits are 108000 video samples
  and 180000 audio samples; presentation timestamps are limited to one hour.
- The first decoded video frame starts the presentation clock. The MP4 reader
  preserves the portable recorder's leading empty edit in the track timestamps.
  Playback starts mixing audio about 40 ms before that first picture, so it
  can skip earlier audio even when the file contains it.
- MP4/M4V/TS AAC-LC (8–48 kHz, mono/stereo) and MPEG-TS Opus.
  The SDK converts AAC to 48 kHz stereo. The selected Opus decoder must
  produce 48 kHz stereo directly. See [Opus playback](file-media-audio.md#mpeg-ts-opus).
- Without a matching registration, macOS uses `video-toolbox-file` from
  `libhkvtfile.dylib` to retain its file-specific reorder window. Windows and
  Linux use their default H.264 decoders.
- The file reader looks ahead about half a second to supply audio while
  video waits for its presentation time. For MPEG-TS the extra compressed
  picture queue is limited to 32 access units and 8 MiB of payload.
  Buffer capacity can exceed the payload length. The pool shared by file
  players retains less than 8 MiB of idle buffers and discards buffers
  larger than 128 KiB on return.
  The player copies borrowed bytes into a reusable buffer and passes only
  the payload to the decoder. The buffer can be reused as soon as `Push`
  returns. A decoder that needs the bytes later must make its own copy.
- When the MPEG-TS reader detects a timestamp rollback in a timeline that
  used Opus or currently selects it, the player presents queued pictures
  with the old audio, drains and resets the active video decoder, then
  restarts the audio buffer and presentation clock. A custom decoder can
  receive multiple drain/reset pairs within one pass. After a reset, video
  resumes at an IDR with SPS and PPS available from the same track.
  If the first IDR is still being assembled when Opus timestamps roll back,
  the reader keeps it when its own decode timestamp also rolled back.
  The one-hour limit spans all segments in a pass. These boundaries do
  not increment `CompletedLoops`.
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
dotnet run --project validation/mp4-recording -c Release
dotnet run --project validation/srt-playback -- --avc-recovery
# With a folder containing stereo.mp4, fragmented.mp4 and mono.ts fixtures:
dotnet run --project validation/file-media-player/FileMediaPlayerValidation.csproj -- /absolute/fixtures
```

Append `video-toolbox` on macOS or `nvdec` on Windows/Linux after the fixture
folder to exercise an explicit hardware decoder. The fragmented MP4 fixture
must follow the SDK recorder layout.

The MP4 recording check measures index allocation and reads from large sparse
files, including short reads and repeated passes. It also checks sample bounds
and signed composition offsets.

Without fixtures, the player check covers registration order, failure handling, decoder
drain/reset, malformed files and repeated disposal. The MPEG-TS test varies
picture sizes and presentation order, checks payload lengths and timestamps,
and measures managed allocations after warm-up. It also stops MP4 and
MPEG-TS playback before and during drain and checks loop counts, cancellation
of automatic decoder fallback and decoder cleanup. Real SDK
playback checks changing frames/PCM, pause/resume, two loops, single-play
completion, teardown while paused, and unsupported-audio/video continuity.
Studio's packaged tests additionally decode actual mixer recordings, check
mute/unmute/removal, and exercise TS/Opus. Windows builds are cross-compiled;
Windows/Linux runtime playback is not covered by the macOS validation.
