# HaishinKit.Streaming.Srt

SRT publishing and playback with MPEG-TS in caller, listener and rendezvous modes. NuGet also installs the matching HaishinKit SDK for .NET 10.

```sh
dotnet add package HaishinKit.Streaming.Srt --prerelease
```

Register before using the URL-based MediaMixer or StreamSessionFactory APIs.

```csharp
using HaishinKit.Streaming;

StreamSessionRegistry.Default.UseSrt();
```

Use an `srt://` URL. Deploy `srt.dll` on Windows, `libsrt.so` on Linux or
`libsrt.dylib` on macOS. Encrypted sessions require a libsrt build with
encryption enabled and the corresponding crypto libraries. This package
does not bundle libsrt.

For an isolated registry, call `new StreamSessionRegistry().UseSrt()` instead. Software codecs are optional and register separately.
