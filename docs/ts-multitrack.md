# Multiple video and audio tracks over SRT and MPEG-TS

`SrtStreamSession` and `TransportStreamRecording` use the same single-program muxer.
For local files, `HaishinKit` supplies `TransportStreamRecording` in the
`HaishinKit.Containers.MpegTs` namespace. Add `HaishinKit.Streaming.Srt`
for SRT publishing and playback.
Supply already encoded access units on a common timeline. Send all tracks in
interleaved decode order, including the primary video that drives the program
clock. The track set stays fixed until close.

```csharp
var format = new StreamPublishFormat(mainVideo, mainAudio)
{
    AdditionalVideoTracks = [new(7, alternateVideo)],
    AdditionalAudioTracks = [new(7, commentary, Language: "jpn")]
};

using IStreamSession output = new SrtStreamSession(url);
// For a new local file, use new TransportStreamRecording(path).
await output.PublishAsync(format, token);
// Repeat with each batch of encoded samples, in timestamp order.
await output.SendVideoAsync(mainPicture, token);
await output.SendVideoAsync(alternatePicture with { TrackId = 7 }, token);
await output.SendAudioAsync(mainSound, token);
await output.SendAudioAsync(commentarySound with { TrackId = 7 }, token);
await output.CloseAsync(token);
```

Video accepts Annex B H.264 and HEVC. Audio accepts raw AAC-LC with an
AudioSpecificConfig or mono/stereo 48 kHz Opus with an OpusHead. Multitrack
formats require `MaxBFrames = 0` on every video. The muxer carries a supplied
video DTS but does not infer one in this mode. Each video has its own initial
codec header and each Opus track has independent pre-skip. `SimulcastOf`
describes the source in the SDK. Each rendition is an ordinary video stream
in the TS program.

## Selecting tracks

```csharp
await using var input = new SrtListener { VideoTrackId = 7, AudioTrackId = 0 };
input.Play(url); // Or call Start(address, port) for listener mode.
```

The receiver decodes one video and one audio stream. Both IDs default to zero.
Playback waits for both selected tracks to buffer. If one ID is absent,
playback cannot start. Sending an undeclared ID throws an argument exception.

After an H.264 continuity gap or timestamp reset on the same track, SRT and
[MPEG-TS file playback](file-media-player.md#mpeg-ts-video-recovery)
wait for a timestamped IDR picture. The receiver keeps the most
recent SPS and PPS and inserts any missing sets before that picture. A change
of video PID or codec releases the previous decoder and discards both sets.
The new H.264 track must supply its own SPS and PPS. These may arrive in
separate PES packets, including packets without timestamps.

During H.264 recovery, SRT, MPEG-TS file playback and WHEP check Annex B framing and the
`forbidden_zero_bit` of SPS, PPS and IDR slices. Excluding start codes and
trailing zeros, SPS must contain at least five bytes and PPS at least two.
Each cached set is limited to 64 KiB including its original start code and
padding. An invalid set clears its cached copy and disqualifies that access
unit. Later valid sets before the first slice can still update the cache.
Every slice in the recovery picture must be an IDR with a nonempty payload.
The receiver skips a recovery picture if a start code has no NAL unit or if
SPS or PPS appears after the first slice. Such late sets do not enter the cache.
The decoder interprets the contents of the sets and slices. Uninterrupted
SRT and file startup still pass timestamped data directly to the decoder.

SRT playback collects HEVC VPS, SPS and PPS from separate PES packets, even
without timestamps. It skips pictures without a PTS. Before caching a set,
the receiver checks that `forbidden_zero_bit` is zero and
`nuh_temporal_id_plus1` is nonzero in the NAL header. The payload must be
nonempty after removing trailing zeros. Each set must fit in 64 KiB including
a four-byte start code. The decoder interprets the parameter set contents.

If a set fails these checks, the receiver clears its cached copy, skips the
current picture and releases the decoder without draining it. It still
processes subsequent sets before the first picture in the PES for recovery.

If the checks pass and a cached set changes during continuous playback, the
receiver drains the outgoing decoder once and releases it. Identical sets keep the
decoder active. Playback resumes on a timestamped random access picture (IRAP)
with all three sets available.

A continuity gap discards delayed HEVC pictures and keeps the parameter sets
for recovery on the same track. A video PID change, codec change or timeline
reset discards both the delayed pictures and the cached sets.

* IDs are scoped to the media kind. Video PID is `0x100 + 2 * TrackId`, audio
  PID is `0x101 + 2 * TrackId`, PCR PID is `0x100`, and PMT PID is `0x1000`.
* The PMT lists primary video and audio first, then additional video and audio
  in declaration order. With additional tracks, each elementary stream includes
  an SDK-private descriptor (tag `0x80`, length 5, ASCII `HKMT` and the ID byte).
  This preserves sparse IDs when PIDs change but descriptors survive. Three-letter
  ISO 639-2 language codes use the standard audio language descriptor.
* Without SDK descriptors for a media kind, `SrtListener` selects by zero-based
  PMT order among supported streams of that kind. After a remux that removes
  the descriptors, the second video in this example has index 1. File playback
  and the SRT-to-RTMP relay retain their previous AVC/AAC preference.
* The PMT must fit one section (maximum section length 1021 bytes). An oversized
  configuration is rejected before the file or socket opens. With only the
  primary pair, both the TS packet layout and the PMT stay unchanged.

## Local checks

Run `dotnet run --project validation/ts-multitrack` for managed packet tests.
Run `dotnet run --project validation/srt-playback -- --opus` to check Opus
timing and trim in SRT and file playback, including an audio track that
disappears from the PMT and returns before its next timestamp.
Run `dotnet run --project validation/srt-playback -- --avc-recovery` to check
SRT and file H.264 recovery after packet loss, timestamp resets and PID changes,
including split parameter sets, file read-ahead, SRT codec changes and cancellation.
Run `dotnet run --project validation/srt-playback -- --hevc-drain` to check HEVC
recovery with split and untimed headers, parameter changes, timestamps, loss
and cleanup with a delayed test decoder.
These checks run without native libraries or a network connection.

For the optional SRT loopback, install the platform's native SRT, H.264 and AAC
dependencies and run the following with new output paths. The test reads an
untagged FFmpeg fixture, publishes both pairs, verifies the second picture size
and audio tone on the listener, and writes a separate recording.

```sh
ffmpeg -f lavfi -i testsrc2=s=160x96:r=30 -f lavfi -i testsrc2=s=320x180:r=30 \
  -f lavfi -i sine=frequency=440:sample_rate=48000 -f lavfi -i sine=frequency=880:sample_rate=48000 \
  -map 0 -map 2 -map 1 -map 3 -t 3 -c:v libx264 -preset ultrafast -tune zerolatency \
  -g 30 -bf 0 -c:a aac -ac 2 -pes_payload_size 0 -f mpegts fixture.ts
dotnet run --project validation/ts-multitrack -- fixture.ts recording.ts
ffprobe -v error -show_streams -count_frames recording.ts
ffmpeg -v error -xerror -i fixture.ts -map 0 -f streamhash -hash sha256 -
ffmpeg -v error -xerror -i recording.ts -map 0 -f streamhash -hash sha256 -
```

All four decoded stream hashes should match in order. The second AAC stream
should report language `jpn`.

### H.264 recovery over local SRT

With libsrt, Opus and a platform H.264 decoder available, create a new
five-second fixture and run both checks from the repository root.

```sh
ffmpeg -f lavfi -i testsrc2=s=160x96:r=25 -f lavfi -i sine=frequency=440:sample_rate=48000 \
  -t 5 -c:v libx264 -preset ultrafast -tune zerolatency -g 10 -bf 0 \
  -x264-params repeat-headers=1:scenecut=0 -c:a libopus -ac 2 -f mpegts recovery.ts
dotnet run --project validation/srt-playback -c Release -- recovery.ts --session
dotnet run --project validation/srt-playback -c Release -- recovery.ts --verify-reset
```

The session check uses automatic decoder selection. The reset check drops a
packet from the first IDR and repeats the stream to force a timestamp reset.
It checks for decoded NV12 and non-silent stereo PCM using VideoToolbox on
macOS, Media Foundation on Windows or OpenH264 on Linux.
