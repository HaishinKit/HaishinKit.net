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

For SDR and HLG publishing, the SDK rounds the requested bitrate down to whole
kbit/s before passing it to libaom. A request of 350,999 bit/s sets a target of 350,000 bit/s.
Mixer and session statistics keep the original request in `VideoBitrate` and
report the applied target in `EncoderVideoTargetBitrate` from startup. Each
video track's `TargetBitrate` changes only after a successful update.

For both SDR and HLG, software playback estimates each frame's duration from the
previous decoded picture's presentation time. The first picture after opening or
`Reset()`, repeated or decreasing timestamps, and gaps over 250 ms use a nominal
1/30 second. Packets that produce no picture leave the estimate unchanged.

Registration does not load or validate native libraries. Use `CodecCapabilities` to check availability on the target device. The standard package does not bundle native codecs.
