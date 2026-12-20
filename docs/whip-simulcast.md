# WHIP video simulcast

[WHIP](https://www.rfc-editor.org/rfc/rfc9725.html#section-4.8) permits multiple encodings
of the same video source in one video media section. The SDK rejects independent video
sources, additional audio tracks and audio-only offers with video renditions before
opening a peer connection.

For encoded input, supply H.264 Annex B SPS/PPS in each video's `DecoderConfiguration`.
Use compatible H.264 profiles, no B-frames and 48 kHz mono or stereo Opus. The highest
required H.264 level is offered. Feed each encoding on the same timeline, starting
with aligned IDR pictures and repeating them periodically.

```csharp
var format = new StreamPublishFormat(primary, opus)
{
    AdditionalVideoTracks = [new VideoTrackFormat(7, lower, 600_000, SimulcastOf: 0)]
};
using var whip = new WhipStreamSession(endpoint);
await whip.PublishAsync(format, cancellation);
await whip.SendVideoAsync(new StreamSample(primaryFrame, time), cancellation);
await whip.SendVideoAsync(new StreamSample(lowerFrame, time) { TrackId = 7 }, cancellation);
await whip.SendAudioAsync(new StreamSample(opusPacket, time), cancellation);
// Continue sending encoded access units, then close the publication.
await whip.CloseAsync(cancellation);
```

The SDK negotiates `a=simulcast:send v0;v7` and matching `a=rid` declarations
([RFC 8853](https://www.rfc-editor.org/rfc/rfc8853.html#section-5.3)). Every
configured RID must be accepted and active, with matching MID and RID extension
IDs. Unsupported RID restrictions, paused or missing encodings and endpoints
without simulcast support fail publication. To publish a single encoding, omit
the additional tracks. The single-encoding path also supports VP8 and VP9.

Each encoding has its own SSRC, RTP sequence numbers, parameter sets, sender
reports and [RtpStreamId](https://www.rfc-editor.org/rfc/rfc8852.txt) SDES
item. Each RTP packet carries MID and RID. The mixer can respond to picture
loss indications (PLI). The simulcast video path does not negotiate generic
NACK retransmission or REMB bitrate adaptation. Opus uses the existing packetizer.

## Local verification

Install libdatachannel 0.25 with media support on the native library search path.
Run `dotnet run --project validation/whip-simulcast` from the SDK repository.
The test hosts a loopback WHIP endpoint, supplies the negotiated RID attributes
in its answer, and inspects decrypted RTP and RTCP from a second libdatachannel peer.
Synthetic H.264 access units exercise packetization, including FU-A fragmentation.
The test also checks PLI feedback, rejected negotiations and session deletion.

Run `dotnet run --project validation/whip-simulcast -- --mixer` with H.264 and
Opus encoders and decoders installed to validate a complete media path.
`MediaMixerOutput` encodes changing NV12 frames at 320×192 and 160×96 and a
400 Hz stereo tone. The receiver checks three SSRCs, RTP timestamps, decoded
video dimensions and pixel values, and decoded PCM frame sizes and amplitude.
Both tests run locally without an external media server.
