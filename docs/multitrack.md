# Multiple tracks in a publishing session

A session carries one fixed set of tracks to one destination. Each media kind
has its own byte-sized ID space. Video 0 and audio 0 are the original program.
Omitting the additional lists and sending samples without an ID retains the
single-pair behavior. Start a new publication to change the track set.

| Transport | Additional video | Additional audio | Selection at playback |
| --- | --- | --- | --- |
| [Enhanced RTMP v2](rtmp-multitrack.md) | Independent pictures or renditions | AAC and Opus | One ID per kind |
| [MPEG-TS over SRT or TS file](ts-multitrack.md) | H.264 or HEVC in one program | AAC-LC and Opus | One ID per kind over SRT |
| [WHIP](whip-simulcast.md) | H.264 simulcast of video 0 | None, single Opus source | Ingest server chooses how to distribute the layers |

## Mixer input

```csharp
var settings = new MediaMixerEncoding(FrameRate: 30, VideoBitrate: 3_000_000)
{
    VideoRenditions = [new(1, 800_000), new(2, 300_000)],
    AudioChannelTracks = [new(2, Channel: 1, Bitrate: 64_000, Language: "jpn")]
};
using var output = MediaMixerOutput.StartPublishing(mixer, url, settings, cancellation);
// Feed timed NV12 and stereo PCM through the mixer on the owning worker.
```

For WHIP omit the audio channel list. The main stereo mix is preserved.
Channel indices are zero-based. Additional encoders use the same audio codec,
packet boundaries and delay as the program. Video layers share the frame rate,
codec, GOP settings and keyframe requests. Each layer halves both dimensions
of the preceding one, rounding down to even. Packed NV12 input uses a CPU box
filter and reusable buffers. [GPU renditions](video-surfaces.md#gpu-renditions)
can feed compatible encoders directly and fall back to packed NV12 as needed.
Allow enough bandwidth and encoder capacity for all streams. Use SDR and
disable B-frames for multiple video renditions.

## Independent mixer tracks and live control

For Enhanced RTMP and SRT, attach a [screen or object](logical-video-tracks.md)
and select [audio inputs](audio-monitor-microphones.md) for an independent
stereo mix. The mixer renders attached screens at canvas size. Configure both
the source and the corresponding encoder before feeding timed mixer callbacks.

```csharp
mixer.VideoOutputTracks.AttachObject(3, camera);
mixer.SetAudioBus(3, 0, 2);
var settings = new MediaMixerEncoding
{
    VideoInputs = [new(3, mixer.Width, mixer.Height, 1_500_000)],
    AudioMixTracks = [new(3, 128_000, "jpn")],
    TrackFailurePolicy = AdditionalTrackFailurePolicy.DisableFailedTrack
};
using var output = MediaMixerOutput.StartPublishing(mixer, url, settings, cancellation);
// On the encoder worker, when supported by the backend
output.RequestKeyFrame(3);
int applied = output.SetTargetBitrate(3, 900_000);
var stats = output.GetTrackStatistics(resetInterval: true);
```

Use [`output.GetVideoTrackDiagnostics(id)`](gpu-video-statistics.md#gpu-decisions-by-video-track)
to inspect automatic encoder selection and GPU readback reasons for each video track.

The same track ID can identify a video and an audio bus. Each kind must
have distinct IDs across all its encoders. For externally rendered sources
call `OnVideoTrack` with packed NV12 of the declared size or `OnAudioTrack`
with stereo PCM at the mixer sample rate. Use the same clock as the program.
Choose one delivery method per input to avoid duplicate timestamps.
WHIP supports only the simulcast configuration above.

`RequestKeyFrame()` still addresses all active video encoders. The single
argument `SetTargetBitrate(bitrate)` addresses video 0. An explicit ID
addresses only that encoder. Unsupported manual controls report an error.
`StreamSession.GetTrackStatistics` and the owning output share counters and
the reset interval. Sample from one place. Units and payload rates describe
packets accepted by the publisher. Encode time excludes transport waits.
Drops include rejected packets and skipped inputs after an encoder failure.
They do not measure network loss. GPU inputs count direct encoder submissions.

By default a failed encoder stops the publication. With `DisableFailedTrack`,
a recoverable additional encoder error during live processing stops that track
until the next publication. The negotiated track list stays fixed. Inspect
`Failure` for the exception type. Startup, negotiation, primary encoder and
transport failures still stop the publication.

The additional mixer settings apply to live publishing. Queued recording
accepts only the primary tracks. To write a multitrack TS file, supply encoded
samples to `TransportStreamRecording` as shown in the [TS example](ts-multitrack.md).

## Pre-encoded sources

Separate cameras or sound mixes can be encoded independently. Use one shared
timeline, interleave the packets and send the actual configuration for each
track. Set `SimulcastOf: 0` only for a rendition of the primary video.

```csharp
var format = new StreamPublishFormat(mainVideo, mainAudio)
{
    AdditionalVideoTracks = [new(7, cameraVideo)],
    AdditionalAudioTracks = [new(9, commentaryAudio, Language: "eng")]
};
await using var session = StreamSessionFactory.CreatePublishingSession(url, format);
await session.ConnectAsync(cancellation);
await session.SendVideoAsync(mainFrame, cancellation);
await session.SendVideoAsync(cameraFrame with { TrackId = 7 }, cancellation);
await session.SendAudioAsync(mainPacket, cancellation);
await session.SendAudioAsync(commentaryPacket with { TrackId = 9 }, cancellation);
// Continue with subsequent packets, then close.
await session.CloseAsync(cancellation);
```

For RTMP or SRT playback, pass `new StreamTrackSelection(7, 9)` after the
destination in `CreatePlaybackSession` or `CreateManagedPlaybackSession`, or
after the port in `CreateRtmpListenerSession` or `CreateSrtListenerSession`.
Selection is fixed for that session. Missing IDs do not substitute the main
program. WHEP does not accept nonzero IDs.

The transport-specific pages include local verification steps. Run
`dotnet run -c Release --project validation/mixer-output` for scaling, channel
isolation, validation, keyframes, flushing and cleanup with test encoders.
