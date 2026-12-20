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
