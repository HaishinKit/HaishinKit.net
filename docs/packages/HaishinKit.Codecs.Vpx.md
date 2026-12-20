# HaishinKit.Codecs.Vpx

VP8 and VP9 software video encoding and decoding with libvpx. NuGet also installs the matching HaishinKit SDK for .NET 10.

```sh
dotnet add package HaishinKit.Codecs.Vpx --prerelease
```

Register once at startup before creating encoders or decoders.

```csharp
using HaishinKit.Codecs;

VpxCodec.Register();
```

Deploy `hkvpx.dll` and `libvpx.dll` on Windows. Use `libhkvpx.so` on Linux or
`libhkvpx.dylib` on macOS with the matching libvpx runtime.

Registration does not load or validate native libraries. Use `CodecCapabilities` to check availability on the target device. The standard package does not bundle native codecs.
