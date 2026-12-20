# HaishinKit.Codecs.Aom

AV1 software video encoding and decoding with libaom. NuGet also installs the matching HaishinKit SDK for .NET 10.

```sh
dotnet add package HaishinKit.Codecs.Aom --prerelease
```

Register once at startup before creating encoders or decoders.

```csharp
using HaishinKit.Codecs;

AomCodec.Register();
```

Windows uses `hkaom.dll` for SDR and HLG. Linux uses `libhkvideo_av1.so` for SDR
and `libhkaom.so` for HLG. On macOS deploy `libhkvideo_av1.dylib` for SDR and
`libhkaom.dylib` for HLG. Supply libaom for dynamically linked bridges.

Registration does not load or validate native libraries. Use `CodecCapabilities` to check availability on the target device. The standard package does not bundle native codecs.
