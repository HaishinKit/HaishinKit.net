# HaishinKit.Codecs.OpenH264

H.264 software video support on Linux with OpenH264. NuGet also installs the matching HaishinKit SDK for .NET 10.

```sh
dotnet add package HaishinKit.Codecs.OpenH264 --prerelease
```

Register once at startup before creating encoders or decoders.

```csharp
using HaishinKit.Codecs;

OpenH264Codec.Register();
```

On Linux, deploy `libhkopenh264.so` and its matching OpenH264 runtime. Review the terms of the selected OpenH264 binary before distribution.

Registration does not load or validate native libraries. Use `CodecCapabilities` to check availability on the target device. The standard package does not bundle native codecs.
