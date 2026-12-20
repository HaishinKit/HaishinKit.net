# HaishinKit.Streaming.Rtmp

RTMP, RTMPS and Enhanced RTMP publishing and playback. NuGet also installs the matching HaishinKit SDK for .NET 10.

```sh
dotnet add package HaishinKit.Streaming.Rtmp --prerelease
```

Register before using the URL-based MediaMixer or StreamSessionFactory APIs.

```csharp
using HaishinKit.Streaming;

StreamSessionRegistry.Default.UseRtmp();
```

Use an `rtmp://` or `rtmps://` URL. The transport is managed. For mixing or playback, also supply the codec backends required by your media. Preserve the HaishinKit.swift notice in `licenses/` when redistributing.

For an isolated registry, call `new StreamSessionRegistry().UseRtmp()` instead. Software codecs are optional and register separately.
