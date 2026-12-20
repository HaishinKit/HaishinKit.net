# HaishinKit.Codecs.X265

HEVC software video support with x265 and libde265, including optional HLG encoding. NuGet also installs the matching HaishinKit SDK for .NET 10.

```sh
dotnet add package HaishinKit.Codecs.X265 --prerelease
```

Register once at startup before creating encoders or decoders.

```csharp
using HaishinKit.Codecs;

X265Codec.Register();
```

Linux uses `libhkvideo_hevc.so` with x265 and libde265. The Windows and
macOS routes support HLG encoding only. Supply `hkx265.dll` or
`libhkx265.dylib` with a 10-bit capable x265 build. Check the license terms of
the specific native build before redistribution.

Registration does not load or validate native libraries. Use `CodecCapabilities` to check availability on the target device. The standard package does not bundle native codecs.
