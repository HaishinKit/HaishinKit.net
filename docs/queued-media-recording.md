# Bounded mixer transfer and portable recording

Studio's media queue and recorder are now reusable SDK APIs. Product decisions
such as recording folders, generated file names, UI state and localized error
text remain in the application.

## Queued recording

```csharp
await using var recording = new QueuedMediaRecording(width, height);
var encoding = new MediaMixerEncoding(30, VideoBitrate: 1_800_000, AudioCodec: AudioStreamCodec.AacRaw);
var container = MediaRecordingContainer.Mp4;
var tracks = MediaRecordingTracks.AudioVideo;
if (!recording.SupportsSettings(encoding, container, tracks, out var reason))
    throw new NotSupportedException(reason);
recording.Start(destinationPath, encoding, container, tracks);
// Wait for initialization if every frame of an offline source is needed.
while (recording.Running && !recording.AcceptingInput)
    await Task.Delay(10);
// In the render loop, feed each active track on its existing timeline.
recording.Video(videoTimestamp, nv12);
recording.Audio(audioTimestamp, stereoPcm);
await recording.StopAsync();
if (recording.LastError is { } error) ReportRecordingError(error);
```

`QueuedMediaRecording` accepts a fixed source size and optional PCM format and
codec registries. It owns a long-running encoder/file worker, a bounded queue and
its independent encoder/session. It does not depend on a publishing connection;
stopping a publication does not stop or flush a recorder's input.

The default queue holds 40 combined video/audio packets. Inputs are copied before
returning. Overflow fails this output rather than stalling capture or growing
memory indefinitely. `StopAsync` stops accepting input and drains already accepted
packets before closing codecs and the file. The worker's ten-second inactivity /
drain deadline does not renew while draining; synchronous codec/file operations
must return before teardown can finish. A stopped instance can start another recording; `DisposeAsync` ends its lifetime
and later `Start` calls throw `ObjectDisposedException`. Repeated disposal is safe.
`Completion`, `Running`, `Seconds`,
`TooShort` and `LastError` provide generic state for the host's UI.

### Choosing a container

| `MediaRecordingContainer` | Tracks | Implementation |
| --- | --- | --- |
| `MpegTransportStream` (default) | H.264 or HEVC and AAC or Opus | `TransportStreamRecording` |
| `Mp4` | H.264, AAC-LC, or both | Portable `Mp4Recording` with a final sample index |
| `FragmentedMp4` | H.264 with optional AAC-LC | Portable `FragmentedMp4Recording` with one-sample fragments |
| `NativeMp4` | Windows H.264 and/or AAC, macOS H.264 with optional AAC | Media Foundation or AVAssetWriter |

`MediaRecordingCapabilities.GetOptions(container)` returns the allowed track combinations,
video and audio codecs and whether the writer owns its encoders. A null result means
the route is unavailable on this OS or build target. `SupportsSettings` checks the
selected tracks against the recorder's dimensions, PCM, container rules and encoder
overrides required by AVAssetWriter. It leaves files and recorder state untouched.
Use `CodecCapabilities` separately for provider-specific settings and initialization.
Native writer libraries, filesystem access and available hardware are checked at startup.

Pass `MediaRecordingTracks.Video`, `.Audio` or `.AudioVideo` as the fourth
argument. The queue ignores unselected tracks and opens only the required
encoders. An audio-only recorder reports time from PCM timestamps. The original
`includeAudio` overload still keeps both MPEG-TS tracks. Select `AacRaw`
explicitly for MP4 with audio. Video-only MP4 needs no audio library.

The portable flat MP4 parser accepts the indexed rates in `AudioCodec.AacSampleRates`
up to 64 kHz. MPEG-TS also accepts AAC-LC at 7350 Hz (ADTS index 12) from a
registered encoder. Fragmented MP4 passes through the supplied AudioSpecificConfig
and requires a sample rate that fits its 16-bit field.

Both portable MP4 writers require Annex B H.264 without B-frames or data
partitioning. Each video sample must begin with a start code, optionally
preceded by zero bytes. Start with an IDR. Supply one SPS and one PPS in the
decoder configuration, in separate samples or before the first slice in that
IDR. Configuration-only samples return `false` from `SendVideoAsync` and
consume no timestamp. Identical sets can repeat with different start-code
lengths or trailing zero padding.
Changing either set requires a new recording. Both writers check the forbidden
bit and minimum size of each SPS, PPS and slice without decoding the bitstream.
An invalid picture, a parameter change or a cancelled media send discards the
staging file. `Completion` and later `CloseAsync` calls report that failure.

Use `Mp4` for the same file format across Windows, Linux and macOS. For
audio supply indexed mono/stereo AAC-LC up to 64 kHz.
Host applications provide the codec libraries. The muxer streams encoded samples
to disk and retains per-sample index entries until close. It preserves track
start offsets with a leading empty edit. The [SDK file player](file-media-player.md)
reads those offsets but starts its clock at the first video frame. For playback
there, start with video to avoid skipping audio that precedes the first picture.
The player's 128 MiB file limit is independent of the recorder's 64-bit offsets.
Hosts with encoded samples can use either writer as an `IStreamSession` and
call `CloseAsync` to commit. Disposing `Mp4Recording` without closing discards
the stage. Disposing `FragmentedMp4Recording` also closes a healthy recording.

`NativeMp4` requests an OS writer explicitly. On Windows use the
`net10.0-windows` target. On macOS the [AVAssetWriter bridge](macos-mp4.md)
owns its encoders, requires macOS 27.2 or newer and accepts optional stereo
48 kHz audio. Use the portable muxer for custom registries, GOP, profile or
level settings on macOS. A failed native selection is reported in `LastError`.
Windows callers migrating from the removed direct mixer recorder must pass frames to the queue and await `StopAsync`. The direct `MacMp4Recording` API remains available.

TS uses `CreateNew`. MP4 writes to a private staging file. `FilePath` is
set after a successful MP4 close, or when the TS file opens. Existing files
are never overwritten. Check `LastError` and `TooShort` after `StopAsync`.
The host decides whether to retain partial TS files. The fragmented writer
holds at most 128 early AAC packets or 2 MiB before AVC configuration.

## Publishing or other custom outputs

`MediaSendQueue(width, height, capacity: 40)` can run on a caller-owned output
worker. `Video` and `Audio` copy inputs; `VideoHlg` copies the layer array but the
pixel memories inside its layers must remain immutable. `Send` normalizes the
first accepted timestamp to zero. If audio arrives first and the first picture's
frame boundary predates it, that picture starts at zero without shifting subsequent
timestamps. The worker validates transport lifetime, fits/resizes SDR
video to the destination and updates a caller-supplied seconds callback on the
same encoder worker. It accepts a `MediaQueuedVideoTransform` for P010/HLG or
other layer composition. `Drain` preserves backlog; a subsequent `Stop` overrides draining and discards
pending media. `Stop` does not replace an existing overflow error; overflow
and transport closure throw instead of silently dropping a recording timeline.
Dispose only after the sender has stopped consuming the queue.

With standard SDR output, the first packed program frame can allocate a
copy on the producer thread. After returning that frame, the sender prepares
spare buffers up to the smallest of 16 frames, the queue capacity and 24 MiB.
This limits the initial reservation only. A burst can still grow the pool.
A queue receiving only `VideoGpu` frames skips this reservation. Worker-side
readback and resizing use separate buffers when needed.

Create one `HlgVideoOutput(width, height, codec, mode)` per HLG destination.
Use `VideoStreamCodec.Av1` with hkaom or `VideoStreamCodec.HevcAnnexB` with Media Foundation on Windows,
VA-API, NVENC or Vulkan Video on Linux or VideoToolbox on macOS. To override the
default, pass a backend from `CodecCapabilities.HlgEncoders` as the fifth
constructor argument. HEVC and AV1 accept `"nvenc"` on Windows x64 and Linux
and `"vaapi"` on Linux. HEVC also accepts `"vulkan"` on Windows and Linux. The two- and three-argument
constructors select AV1. The default mode is `VideoCompositorMode.Auto`.

On the destination worker, pass `output.Registry` to `MediaMixerOutput.StartPublishing`
with the same codec and dimensions. Supply `layers => output.Compose(layers)` to
`MediaSendQueue.Send` for P010 frames. Consume the returned buffer before the
next composition. Keep SDR NV12 on its own registry. Dispose the publishing
output before the HLG compositor. Automatic CPU fallback preserves the encoder,
timestamps and 10-bit output. Read `output.Compositor.ActiveMode` for the active
backend. Portable builds need `-p:HaishinKitEnableVulkan=true` for Vulkan.

## Validation

```sh
dotnet run --project validation/queued-recording/QueuedRecordingValidation.csproj -- /absolute/fresh-output
dotnet run --project validation/mp4-recording -c Release
# macOS with matching VideoToolbox/AAC/Opus native libraries available:
# Add --native-mp4 to test the platform writer as well.
dotnet run --project validation/queued-recording/QueuedRecordingValidation.csproj -- /absolute/fresh-native-output --native
python3 validation/queued-recording/verify.py /absolute/fresh-native-output
```

Pure validation covers source ownership, timestamp origin, resizing, immediate
stop vs drain, overflow, blocked-consumer isolation, closed transports, immutable
layer collection ownership, fMP4 lifecycle/staging/collisions, explicit codec
registries, recorder reuse and finalization ownership. The native mode generates
standard and fragmented AAC MP4, Opus TS and video-only MP4 without opening any physical input; FFmpeg
independently decodes all frames and verifies stereo 440/880 Hz. FFmpeg is only a
validation dependency. Windows builds are cross-compiled in the macOS development
environment; actual Windows/Linux GPU/recording behavior needs runtime testing.
