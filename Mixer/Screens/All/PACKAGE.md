# HaishinKit.ScreenObjects.All

A `ScreenObject` is a layer placed in a HaishinKit scene. This package installs
text, image and browser renderers, both animation packages and the matching
HaishinKit SDK for .NET 10. No streaming or software codec package is required.

| API | Package to install |
| --- | --- |
| `PagScreenObject`, `PagDecoder`, `PagFrameSource` | `HaishinKit.ScreenObjects.Pag` with host-provided libpag |
| `LottieScreenObject`, `LottieAsset`, `SkottieSource` | `HaishinKit.ScreenObjects.Lottie` for browser-free playback |
| Both animation packages, `TextScreenObject.Render`, `ImageScreenObject.Load`, `WebViewScreenObject.Open` and the Windows lottie-web player | `HaishinKit.ScreenObjects.All` |

The `0.1.0-preview.2` release predates these packages. To upgrade, replace
`HaishinKit.VisualSources` with `HaishinKit.ScreenObjects.All`. If you used
animation types from the base SDK alone, you can add the matching standalone
packages. Rebuild the app. Type names and namespaces stay the same.

Install the full package with the following command.

```sh
dotnet add package HaishinKit.ScreenObjects.All --version 0.1.0
```

```csharp
using HaishinKit.Mixer.Screens;
using HaishinKit.Mixer.Screens.Lottie;

var title = TextScreenObject.Render("Live", 640, 96, 48);
var logo = ImageScreenObject.Load("logo.png");
await using var animation = LottieScreenObject.Open(LottieAsset.Load("intro.json"));
```

Keep the SkiaSharp native assets and browser support files copied by
`dotnet publish` for the target OS and architecture. Text uses installed fonts.
SkiaSharp and Skottie render images and Lottie without a browser. Embed images
in the animation JSON. Only PAG playback requires libpag.

## Browser capture

| Host | Target framework | Requirements for WebViewScreenObject.Open |
| --- | --- | --- |
| Windows | `net10.0-windows` | WebView2 Runtime and an STA UI thread with a running synchronization context |
| Linux | `net10.0` | Playwright driver files from publish output and sandbox-capable Chromium running as a regular user |
| macOS | `net10.0` | AppKit main loop and a separately deployed HaishinKit WebKit bridge (`libhkwebkit.dylib`) |

Capture continues at the configured interval. Consecutive identical
screenshots can reuse the published frame. Windows and Linux compare the
encoded capture before decoding it. macOS compares up to 8 MiB of BGRA
pixels per source before conversion. A new capture need not produce a new
frame reference.

Keep the browser session alive until capture finishes. Await disposal while
the UI loop is running. The portable target also includes Playwright for Linux.
The Windows assembly embeds the optional lottie-web player. Retain its
`lottie-web.LICENSE` notice in distributions.
