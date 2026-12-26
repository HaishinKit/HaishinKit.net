# HaishinKit

Mix live audio and video, play media and record MPEG-TS on Windows, Linux and macOS.
Target `net10.0-windows` for Windows backends and `net10.0` for Linux or macOS.

```sh
dotnet add package HaishinKit --prerelease
```

```csharp
using HaishinKit.Mixer;

var mixer = new MediaMixer(1280, 720);
```

## Choose optional packages

Use matching versions and register transports and software codecs before creating sessions.

| Package | Use | Startup call |
| --- | --- | --- |
| HaishinKit.Streaming.Rtmp | RTMP and RTMPS | `StreamSessionRegistry.Default.UseRtmp()` |
| HaishinKit.Streaming.Srt | SRT with libsrt | `StreamSessionRegistry.Default.UseSrt()` |
| HaishinKit.Streaming.WebRtc | WHIP, WHEP and WebRTC with libdatachannel | `StreamSessionRegistry.Default.UseWebRtc()` |
| HaishinKit.Streaming | All transports | `StreamingProtocols.RegisterAll()` |
| HaishinKit.Codecs | All software codecs or choose a provider such as HaishinKit.Codecs.Opus | `SoftwareCodecs.RegisterAll()` or `OpusCodec.Register()` |
| HaishinKit.ScreenObjects.Pag | `PagScreenObject` and `PagDecoder` with host-provided libpag | No registration required |
| HaishinKit.ScreenObjects.Lottie | `LottieScreenObject.Open` with Skottie, without a browser | No registration required |
| HaishinKit.ScreenObjects.All | Both animation packages plus text, image and browser layers | No registration required |

Import `HaishinKit.Streaming` for transports and `HaishinKit.Codecs` for codecs.

The `0.1.0-preview.2` release predates the screen object packages. To upgrade,
replace `HaishinKit.VisualSources` with `HaishinKit.ScreenObjects.All`. If you used
animation types from the base package alone, add the matching PAG or Lottie
package. Rebuild the app. Type names and namespaces are unchanged.

## Native setup

The standard packages omit HaishinKit native bridges and codec libraries.
For example, Windows can use installed Media Foundation codecs. On Linux,
software H.264 via OpenH264 requires `libhkopenh264.so` and the OpenH264
runtime. macOS VideoToolbox and AudioConverter use `libhkvt.dylib` and
`libhkaac.dylib`. Vulkan composition requires a compatible loader and driver.
Supply matching binaries for your process architecture. Check each provider's
README and probe codec initialization on the target host before going live.
