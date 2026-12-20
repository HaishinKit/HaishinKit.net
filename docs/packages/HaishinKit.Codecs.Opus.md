# HaishinKit.Codecs.Opus

Opus audio encoding and decoding with libopus. NuGet also installs the matching HaishinKit SDK for .NET 10.

```sh
dotnet add package HaishinKit.Codecs.Opus --prerelease
```

Register once at startup before creating encoders or decoders.

```csharp
using HaishinKit.Codecs;

OpusCodec.Register();
```

Supply `libopus.dll` on Windows, `libopus.so` on Linux or `libopus.dylib` on
macOS. macOS encoding also needs the `libhkopus.dylib` control bridge.
WebRTC duplex audio uses this provider.

Registration does not load or validate native libraries. Use `CodecCapabilities` to check availability on the target device. The standard package does not bundle native codecs.
