# Choosing streaming protocols

Install matching versions of the packages you need. Each provider brings in the base
`HaishinKit` SDK. Software codecs remain optional and register separately.

| NuGet package | Registry extension | Transports | Native transport library |
| --- | --- | --- | --- |
| HaishinKit.Streaming.Rtmp | UseRtmp() | RTMP, RTMPS, Enhanced RTMP | None |
| HaishinKit.Streaming.Srt | UseSrt() | SRT caller, listener and rendezvous | libsrt |
| HaishinKit.Streaming.WebRtc | UseWebRtc() | WHIP publishing, WHEP playback, WebRTC duplex and data channels | libdatachannel |
| HaishinKit.Streaming | UseAll() | All providers plus the SRT to RTMP relay | Both |

## Select providers

For example, reference the RTMP and SRT packages to create an isolated registry.

```csharp
using HaishinKit.Streaming;

var registry = new StreamSessionRegistry().UseRtmp().UseSrt();
await using var input = registry.CreatePlaybackSession("rtmp://localhost/live/camera");
```

Registration is explicit and idempotent. A new registry is empty. Custom publisher and
playback registrations override the provider for the same scheme and mode on that registry.
A session only connects when the application calls ConnectAsync.

For the existing StreamSessionFactory and MediaMixer URL APIs, configure the default
registry before creating sessions. For example, install `HaishinKit.Streaming.WebRtc` and
`HaishinKit.Codecs.Opus` for WHEP playback.

```csharp
using HaishinKit.Streaming;
using HaishinKit.Codecs;

OpusCodec.Register();
StreamSessionRegistry.Default.UseWebRtc();
await using var playback = StreamSessionFactory.CreatePlaybackSession(
    "https://example.com/whep", whepBearerToken: token);
```

HTTP(S) selects WHIP for publishing and WHEP for playback. RtcDuplexSession uses
application signaling.

WHEP playback creates an Opus decoder at startup. MediaMixer needs a 48 kHz Opus
encoder for WHIP audio. Unless you register compatible codecs yourself, install
`HaishinKit.Codecs.Opus` and call `HaishinKit.Codecs.OpusCodec.Register()` before
creating sessions. Duplex audio specifically uses the libopus provider. Deploy
libopus and, on macOS, the hkopus bridge when using that provider.

WHEP starts H.264 decoding on an IDR picture with both SPS and PPS available
in the media stream. Send them before the first slice, together or in separate
frames. The receiver inserts only missing sets, keeping a leading access unit
delimiter (AUD) first. At startup, WHEP skips IDR pictures that fail the
[structural checks used for SRT recovery](ts-multitrack.md#selecting-tracks)
and waits for another IDR. The decoder validates the slice contents.

Run `dotnet run --project validation/rtmp-playback -- --whep-avc-recovery` to
check the bytes and timestamps passed to a registered decoder without opening
a network connection.

WHEP copies each encoded frame before the native callback returns. The receive
queue holds up to 96 audio and video frames combined. When full, it drops the
oldest frame and increments `ReceiveQueueDrops`. The receiver can reuse the
storage once decoding finishes or a frame is dropped. Run
`dotnet run --project validation/rtmp-playback -c Release -- --whep-frame-queue`
to check buffer reuse and cleanup locally.

## Migrating from the combined SDK

- To enable all transports, reference HaishinKit.Streaming and call
  `StreamingProtocols.RegisterAll();` once at startup. Source builds can import
  `Streaming/HaishinKit.Streaming.props`.
- Rebuild callers. The transport implementations now live in separate assemblies.
  Keep the existing HaishinKit.Streaming.Rtmp, Srt and WebRtc namespaces.
  RTMP mixer bindings are extension methods in HaishinKit.Mixer.
- MPEG-TS file playback and recording remain in the base SDK. Import
  `HaishinKit.Containers.MpegTs` for TransportStreamRecording.
- If your app uses a native library resolver, install it on the assembly containing
  SrtSocket or WhipStreamSession as appropriate.

## Local packaging

Run `bash scripts/pack-streaming.sh ./feed` and then
`bash validation/streaming-packages/run.sh ./feed` for isolated consumer tests.
The [standard release](nuget-packages.md) produces managed packages. Supply [native libraries](nuget-native.md) on the target
system. For private feeds only, set `HK_STREAMING_ASSETS` to a staging directory before packing.
Stage redistributable files separately under each package ID, for example
`HaishinKit.Streaming.Srt/runtimes/win-x64/native/srt.dll` and
`HaishinKit.Streaming.Srt/licenses/`. Use the WebRtc package directory for
libdatachannel and its dependencies. The legacy local Windows and Linux feeds
continue to bundle the managed providers together.
