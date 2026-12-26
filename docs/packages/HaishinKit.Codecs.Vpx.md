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

Direct, WHEP and Enhanced RTMP playback convert 8-bit VP9 BT.601 and BT.709
frames to limited-range BT.601 NV12. An unspecified matrix is treated as
BT.601. On Windows and Linux, direct and WHEP playback with an older bridge
that lacks `hkvpx_decoder_next_frame` assumes limited-range BT.601. Update
the bridge for correct full-range or BT.709 playback.

The VP8 and VP9 decoders estimate frame duration from the presentation
timestamps of consecutive output pictures. They use 1/30 second for the
first picture after opening or `Reset()`, repeated or decreasing timestamps,
and gaps over 250 ms. Hidden frames do not advance the reference timestamp.

Registration does not load or validate native libraries. Use `CodecCapabilities` to check availability on the target device. The standard package does not bundle native codecs.
