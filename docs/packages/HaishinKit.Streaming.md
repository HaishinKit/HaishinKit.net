# HaishinKit.Streaming

RTMP, SRT, WHIP, WHEP and WebRTC providers with an SRT to RTMP relay. NuGet also installs the matching HaishinKit SDK for .NET 10.

```sh
dotnet add package HaishinKit.Streaming --prerelease
```

Register before using the URL-based MediaMixer or StreamSessionFactory APIs.

```csharp
using HaishinKit.Streaming;

StreamingProtocols.RegisterAll();
```

Includes Rtmp, Srt and WebRtc. Install a single provider such as `HaishinKit.Streaming.Rtmp` to select only one. Supply libsrt for SRT and libdatachannel 0.25.0 with media support for
WebRTC. See the individual provider READMEs for filenames on each OS.

WHEP playback creates an Opus decoder at startup. MediaMixer needs a 48 kHz Opus
encoder for WHIP audio. Unless you register compatible codecs yourself, install
`HaishinKit.Codecs.Opus` and call `HaishinKit.Codecs.OpusCodec.Register()` before
creating sessions. Duplex audio specifically uses the libopus provider. Deploy
libopus and, on macOS, the hkopus bridge when using that provider.

For an isolated registry, call `new StreamSessionRegistry().UseAll()` instead.
