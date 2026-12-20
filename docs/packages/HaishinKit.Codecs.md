# HaishinKit.Codecs

All six HaishinKit software codec providers for audio and video. NuGet also installs the matching HaishinKit SDK for .NET 10.

```sh
dotnet add package HaishinKit.Codecs --prerelease
```

Register once at startup before creating encoders or decoders.

```csharp
using HaishinKit.Codecs;

SoftwareCodecs.RegisterAll();
```

Includes OpenH264, De265, Aom, Vpx, Opus and FdkAac. Install a single provider such as `HaishinKit.Codecs.Opus` to select only one. Each provider README lists its native filenames. Match the libraries to the
host OS and process architecture. For example, Linux VP9 needs both
`libhkvpx.so` and the corresponding libvpx runtime.

Registration does not load or validate native libraries. Use `CodecCapabilities` to check availability on the target device. The standard package does not bundle native codecs.
