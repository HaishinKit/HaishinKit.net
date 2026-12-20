# RTMP connections and streams

Use `RtmpConnection` for one RTMP(S) application and `RtmpStream` for each
named publication or playback. The URL-based `StreamSessionFactory` APIs still
open dedicated connections. Use them for a common interface across protocols.

## Playback and events

This example takes the application URI and stream name separately. The host
supplies the cancellation token and reads decoded media on its own render and
audio clocks. Register handlers before starting the operation.

```csharp
using HaishinKit.Streaming.Rtmp;

static async Task MonitorAsync(Uri app, string name, CancellationToken token)
{
    await using var connection = new RtmpConnection();
    connection.StatusChanged += (_, e) => Console.WriteLine(e.Code);
    await connection.ConnectAsync(app, token);

    await using var stream = new RtmpStream(connection);
    stream.StatusChanged += (_, e) => Console.WriteLine($"{e.Level} {e.Code}");
    stream.DataReceived += (_, e) =>
    {
        if (e.Name == "onMetaData" &&
            e.Arguments is [IReadOnlyDictionary<string, object?> info, ..] &&
            info.TryGetValue("width", out var width))
            Console.WriteLine($"Video width {width}");
    };
    await stream.PlayAsync(name, token);
    // A renderer can pull stream.GetVideo() and stream.GetAudio(firstSample, count).
    await stream.Completion.WaitAsync(token);
}
```

For example, pass `rtmps://example.com/live` as the application URI and
`camera` as the stream name. Use RTMPS for remote publishing. Avoid logging
stream keys, peer descriptions, metadata and RPC payloads.

| Event | Sender | Contents |
| --- | --- | --- |
| `StatusChanged` | Connection or stream | `Code`, `Level`, optional `Description` and the peer's `Info` dictionary |
| `DataReceived` | Stream | Data message name, arguments and timestamp, including metadata and cue points |
| `CommandReceived` | Connection or stream | Custom server command name and arguments, without the transaction ID or command object |
| `TimestampReceived` | Stream or RTMP input | Original milliseconds and the exact nanosecond offset on tags carrying a timestamp modifier |
| `ColorInfoChanged` | Stream or RTMP input | Replacement video color information or a reset, in decode order |

Playback delivers standalone and aggregated data in order on its decoder
worker. Status and command events can run concurrently on the connection
reader. Callbacks run synchronously. Return promptly, queue UI updates
on your dispatcher and avoid blocking on connection operations. A subscriber
throwing synchronously does not stop the reader or later subscribers.
Server notifications depend on the peer. For example, playback can start on
media without a `NetStream.Play.Start` message. Check the start task for acceptance,
`PlaybackState` for buffer readiness and `Completion` for subsequent termination
or errors. A local close does not manufacture a server stop notification.

## Publish from a mixer

The host keeps rendering timed video and audio to the supplied mixer. Start
the render loop independently, then call this method to publish until the
server stops or the caller cancels.

```csharp
using HaishinKit.Mixer;
using HaishinKit.Streaming;
using HaishinKit.Streaming.Rtmp;

static async Task PublishCameraAsync(MediaMixer mixer, Uri app, CancellationToken token)
{
    await using var connection = new RtmpConnection();
    await connection.ConnectAsync(app, token);

    await using var stream = new RtmpStream(connection)
    {
        VideoSettings = new VideoCodecSettings
        {
            Codec = VideoStreamCodec.HevcAnnexB,
            Bitrate = 2_500_000,
            FrameRate = 30
        },
        AudioSettings = new AudioCodecSettings
        {
            Codec = AudioStreamCodec.Opus,
            Bitrate = 128_000
        }
    };
    mixer.AddOutput(stream);
    try
    {
        await stream.PublishAsync("camera", token);
        await stream.Completion.WaitAsync(token);
    }
    finally
    {
        await stream.CloseAsync();
        mixer.RemoveOutput(stream);
    }
}
```

The stream uses the mixer's NV12 dimensions and PCM format. Without an explicit
audio format, supply stereo PCM at 48 kHz. Opus needs 48 kHz. The default is
H.264 with Opus. Select `AudioStreamCodec.AacRaw` with H.264 for traditional
RTMP. The example requires installed HEVC and Opus codecs and an Enhanced
RTMP server that accepts both.

One dedicated worker per publication owns its encoders. The mixer copies
timed video and audio into a queue of at most 40 combined packets. Overflow
fails the publication. A normal close drains queued samples. Change settings
and mixer bindings while idle. The stream keeps its binding across closes
until removed or disposed. The caller owns the mixer.

For pre-encoded input use `PublishAsync(name, format, token)` followed by
`SendVideoAsync` and `SendAudioAsync`. This path ignores mixer bindings and
settings. Keep each sample alive until its send finishes.

## Enhanced RTMP v2

### Choose mixer codecs from the server reply

After `ConnectAsync`, inspect `connection.ServerCapabilities`. The SDK reads
both Properties and Information, preferring Information for repeated keys.
For example,
`CanReceive(VideoStreamCodec.HevcAnnexB)` checks whether the server can
decode or forward HEVC. The SDK uses the per-track FourCC maps first and
the older `fourCcList` if a map is missing. An encode-only flag does not
qualify a server to receive that codec.

To enable automatic selection, use this stream in the mixer example above.

```csharp
await using var stream = new RtmpStream(connection)
{
    AutomaticCodecSelection = true,
    VideoSettings = new VideoCodecSettings { Bitrate = 2_500_000 }
};
```

Before publishing, the SDK tries locally available video encoders in HEVC,
AV1, VP9, VP8 and H.264 order. Audio prefers Opus, then AAC. Without a codec
announcement the fallback is H.264 and AAC. Explicitly setting either
`Codec` pins that track. To restore automatic selection, replace its settings
with a new instance that omits `Codec`. Selection defaults to off.

Read `stream.SelectedVideoCodec` and `stream.SelectedAudioCodec` after
`PublishAsync` completes, while the mixer is publishing. A server rejection
ends the attempt. The SDK never retries a publish command with other codecs.
Caller-encoded publications always use the supplied format.

### Preserve sub-millisecond time

If `SupportsNanosecondTimestamps` is true, the server advertised both
ModEx and timestamp offsets in `capsEx`. The publisher sends a modifier on
enhanced frames with fractional milliseconds. For H.264 and AAC the peer
must also advertise enhanced `avc1` and `mp4a` respectively. If a server
accepts only the enhanced headers for these codecs, the SDK uses them
even without ModEx, retaining millisecond timing in that case.

```csharp
// 123 ms + 456789 ns. Each TimeSpan tick holds 100 ns.
var sample = new StreamSample(encodedAudio, TimeSpan.FromTicks(1_234_567))
{
    NanosecondRemainder = 89
};
await stream.SendAudioAsync(sample, token);
```

The optional remainder adds 0–99 ns. On playback, subscribe to
`TimestampReceived` before starting. The event exposes the exact wire time
in `TimestampNanoseconds` and distinguishes video from audio with `IsVideo`.
This clock wraps with the RTMP millisecond timestamp. Video composition
offsets remain whole milliseconds. Decoder input uses `TimeSpan` and truncates
to 100 ns ticks. Device clocks and renderers can have lower precision.

### Describe the video color signal

For an already encoded 10-bit BT.2020 PQ source, set `ColorInfo` before
publishing. The SDK sends the AMF0 video metadata frame before the first
video sequence header. Check `connection.ServerCapabilities.SupportsVideoMetadata`
if the relay's handling of these frames is unknown. Setting the property
explicitly requests transmission even when the server omits its capabilities.

```csharp
stream.ColorInfo = new RtmpColorInfo
{
    ColorConfig = new RtmpColorConfig(10, 9, 16, 9),
    HdrCll = new RtmpHdrCll(MaxFall: 400, MaxCll: 1000)
};
await stream.PublishAsync("camera", format, token);
```

Use actual values for the source. `HdrMdcv` optionally describes mastering
display primaries, white point and luminance. Metadata does not convert
an SDR mixer to HDR or enable HDR rendering.

Await `stream.SendColorInfoAsync(info, token)` before submitting the
pictures affected by an update. Each update replaces all groups. Passing
`null` sends AMF0 Undefined to reset them. For precise scene boundaries,
account for pictures already queued by the mixer or the B-frame buffer.
The initial setting persists for the next publication.

On playback, read `ReceivedColorInfo` or subscribe to `ColorInfoChanged`.
The event runs on the decoder worker before it processes subsequent pictures.
An `RtmpInput` configured with `HlgPlayback = true` advertises HDR support
for HLG playback. Ordinary SDR playback advertises metadata parsing only.
A reset delivers null. This video metadata is separate from `onMetaData`,
which still arrives on `DataReceived`.

See the [Enhanced RTMP v2 specification](https://veovera.org/docs/enhanced/enhanced-rtmp-v2.html)
for packet modifiers, color fields and connection flags.

## Application calls and timed data

`await connection.CallAsync("echo", ["hello"], token)` waits for the server's
AMF0 reply and returns the first result value. Unsupported result types, such
as AMF0 Date, fail only that call with `IOException`. Supply a deadline for servers
that may not respond. A cancelled request can still run on the server.
`await stream.SendAsync("onCuePoint", ["chapter 1"], token)` sends a one-way
data message at the latest media timestamp of either kind of publication.
Both require peer support. Incoming custom commands are notifications only.

## Ownership and reuse

- `connection.CreateStream()` and `new RtmpStream(connection)` both require an
  open connection. Each play or publish requests a new server stream ID.
- Use one logical stream per simultaneous operation. Share a connection only
  when the server supports multiple streams. For single-stream servers use a
  separate connection for each publication or playback.
- The token passed to a start method cancels startup. After startup, wait on
  `Completion` or call `CloseAsync()` to stop. Cancelling the wait alone leaves
  the operation running. Capture a new completion task after each start.
- Await `stream.CloseAsync()` before switching names or directions. An idle stream
  keeps its subscriptions and settings. The next start resets its counters.
  The server must keep the application connection open to allow reuse.
- `stream.DisposeAsync()` permanently releases the stream. Closing the connection
  ends all of its streams and pending calls. Reconnect with a new connection.
