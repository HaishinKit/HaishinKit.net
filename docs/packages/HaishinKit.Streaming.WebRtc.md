# HaishinKit.Streaming.WebRtc

WHIP publishing, WHEP playback, WebRTC duplex sessions and data channels with libdatachannel. NuGet also installs the matching HaishinKit SDK for .NET 10.

```sh
dotnet add package HaishinKit.Streaming.WebRtc --prerelease
```

Register before using the URL-based MediaMixer or StreamSessionFactory APIs.

```csharp
using HaishinKit.Streaming;

StreamSessionRegistry.Default.UseWebRtc();
```

Use HTTP or HTTPS endpoints for WHIP and WHEP. Deploy libdatachannel 0.25.0
with media support and its linked dependencies. Supply `datachannel.dll`
on Windows, `libdatachannel.so` on Linux or `libdatachannel.dylib` on macOS.
Duplex sessions use application signaling.

WHEP playback creates an Opus decoder at startup. MediaMixer needs a 48 kHz Opus
encoder for WHIP audio. Unless you register compatible codecs yourself, install
`HaishinKit.Codecs.Opus` and call `HaishinKit.Codecs.OpusCodec.Register()` before
creating sessions. Duplex audio specifically uses the libopus provider. Deploy
libopus and, on macOS, the hkopus bridge when using that provider.

For an isolated registry, call `new StreamSessionRegistry().UseWebRtc()` instead.
