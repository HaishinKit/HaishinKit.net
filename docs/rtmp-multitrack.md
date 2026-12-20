# Enhanced RTMP v2 multitrack publishing

A single RTMP or RTMPS stream can carry independent video sources, lower-bitrate
renditions and multiple soundtracks. The peer must advertise the multitrack bit
(`capsEx & 0x02`) and accept the requested codecs. Check
`RtmpConnection.ServerCapabilities.SupportsMultitrack` on a shared connection.
The SDK rejects an unsupported publication before issuing `createStream`.
With just the primary pair, the usual legacy or enhanced headers still apply.

## Encoded samples

```csharp
var format = new StreamPublishFormat(mainVideo, mainAudio)
{
    AdditionalVideoTracks = [
        new(7, alternateCamera, 2_000_000),
        new(23, smallerPicture, 600_000, SimulcastOf: 0)
    ],
    AdditionalAudioTracks = [new(7, translation, 128_000, Language: "jpn")]
};

using var output = new RtmpStreamSession(url);
await output.PublishAsync(format, token);
// Send the encoded access units as they become available, on one timeline.
await output.SendVideoAsync(mainFrame, token);
await output.SendVideoAsync(cameraFrame with { TrackId = 7 }, token);
await output.SendVideoAsync(smallFrame with { TrackId = 23 }, token);
await output.SendAudioAsync(mainPacket, token);
await output.SendAudioAsync(translatedPacket with { TrackId = 7 }, token);
// After the last packet
await output.CloseAsync(token);
```

On a shared connection, use `RtmpStream.PublishAsync(name, format, token)` with
the same samples. IDs are unique per media kind. Zero is the primary video or
audio, and additional IDs range from 1 to 255. The track set stays fixed for
the publication. Sending an undeclared ID throws. `SimulcastOf` identifies the
source in the SDK. Supply separately encoded pictures for each rendition.
Keep `MaxBFrames` at zero for all video tracks in a multitrack publication.
Explicit AVC and HEVC decode timestamps are supported. Initial and updated
color metadata apply to video ID 0.

For mixer-backed `RtmpStream` publishing, set
`VideoSettings.VideoRenditions` and `AudioSettings.AudioChannelTracks` while
idle. Each rendition halves the preceding width and height, rounded down to
even dimensions. Each additional mono track uses one zero-based mixer PCM
channel. For example, the following adds video ID 3 and audio ID 8 from the
right channel of a stereo mixer.

```csharp
stream.VideoSettings = new() { VideoRenditions = [new(3, 600_000)] };
stream.AudioSettings = new() { AudioChannelTracks = [new(8, 1, 64_000)] };
mixer.AddOutput(stream);
await stream.PublishAsync("program", token);
```

## Playback

```csharp
await using var input = new RtmpInput { VideoTrackId = 23, AudioTrackId = 7 };
input.Play(url); // Or use input.Listen(port) for an incoming publisher.
```

The same properties are available on an idle `RtmpStream`. Untagged packets
belong to ID 0. Each receiver decodes one video and one audio track. Playback
waits for both selected tracks to buffer. Choosing another track requires a
new playback attempt. Network statistics include the entire received stream.

The [Enhanced RTMP v2 specification](https://veovera.org/docs/enhanced/enhanced-rtmp-v2)
defines a separate track ID on each audio and video message. The SDK sends
`OneTrack` tags, including for ID 0 and sequence headers, and accepts
`OneTrack`, `ManyTracks` and `ManyTracksManyCodecs`. Track descriptions are
in the `onMetaData` callback's `videoTrackIdInfoMap` and `audioTrackIdInfoMap`.
Negotiated timestamp modifiers precede the multitrack header.

## Local validation

Run `dotnet run --project validation/rtmp-multitrack` with H.264, Opus and AAC
encoders and decoders installed. The harness checks both publishing APIs, the
mixer, per-track selection, grouped tags, legacy single-track behavior and
unsupported peers. To also check packet interoperability, use an FFmpeg build
with multitrack FLV support and fresh output paths.

```sh
ffmpeg -f lavfi -i testsrc2=s=160x96:r=25 -f lavfi -i testsrc2=s=128x80:r=25 \
  -f lavfi -i sine=frequency=440:sample_rate=48000 -f lavfi -i sine=frequency=880:sample_rate=48000 \
  -map 0 -map 2 -map 1 -map 3 -t 2 -c:v libx264 -preset ultrafast -tune zerolatency \
  -g 25 -bf 0 -c:a aac -ac 2 -f flv reference.flv
dotnet run --project validation/rtmp-multitrack -- sent.flv reference.flv
ffprobe -v error -show_streams -count_frames sent.flv
ffmpeg -v error -xerror -i sent.flv -map 0 -f null -
```

The harness relays the reference tags to the SDK listener, checks the 128-pixel
video and 880 Hz audio, and saves the SDK publisher's media tags in a separate
FLV. Expect three AVC streams, one Opus stream and one AAC stream. These checks
use a local RTMP peer. External services can impose additional ingest rules.

For independent tracks on a mixer-backed RTMP stream, set
`stream.VideoSettings.VideoInputs` and `stream.AudioSettings.AudioMixTracks`
while idle. Attach the corresponding canvas-sized screens and stereo buses to
the source mixer as in the [mixer example](multitrack.md#independent-mixer-tracks-and-live-control).
Set `stream.TrackFailurePolicy` before publishing to opt into fault isolation.
