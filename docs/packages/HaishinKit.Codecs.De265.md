# HaishinKit.Codecs.De265

Linux HEVC software decoding with libde265 for SDR and Main10 HLG playback. NuGet also installs the matching HaishinKit SDK for .NET 10.

```sh
dotnet add package HaishinKit.Codecs.De265 --prerelease
```

Register once at startup before creating encoders or decoders.

```csharp
using HaishinKit.Codecs;

De265Codec.Register();
```

Install libde265 and build the decoder bridge with CMake from Codecs/Portable/native
using -DHKVIDEO_HEVC_ONLY=ON. Supply libhkde265.so on the Linux library path.
Registration has no effect on Windows or macOS. HEVC encoding requires a separate provider.

Registration does not load or validate native libraries. Use `CodecCapabilities` to check availability on the target device. The standard package does not bundle native codecs.
