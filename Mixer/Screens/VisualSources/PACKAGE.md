# HaishinKit.VisualSources

Adds text, image, Lottie and browser renderers to the HaishinKit mixer.
Install this package in a .NET 10 app. NuGet also installs the matching
HaishinKit SDK. No streaming or software codec package is required.

```sh
dotnet add package HaishinKit.VisualSources --prerelease
```

```csharp
using HaishinKit.Mixer.Screens;
using HaishinKit.Mixer.Screens.Lottie;

var title = TextScreenObject.Render("Live", 640, 96, 48);
var logo = ImageScreenObject.Load("logo.png");
await using var animation = LottieScreenObject.Open(LottieAsset.Load("intro.json"));
```

Keep the SkiaSharp native assets and browser support files copied by
`dotnet publish` for the target OS and architecture. Text uses installed fonts. SkiaSharp and Skottie render images and Lottie
without a browser. Embed images in the animation JSON.

## Browser capture

| Host | Target framework | Requirements for WebViewScreenObject.Open |
| --- | --- | --- |
| Windows | `net10.0-windows` | WebView2 Runtime and an STA UI thread with a running synchronization context |
| Linux | `net10.0` | Playwright driver files from publish output and sandbox-capable Chromium running as a regular user |
| macOS | `net10.0` | AppKit main loop and a separately deployed HaishinKit WebKit bridge (`libhkwebkit.dylib`) |

Keep the browser session alive until capture finishes. Await disposal while
the UI loop is running. The portable target also includes Playwright for Linux.
The Windows assembly embeds the optional lottie-web player. Retain its
`lottie-web.LICENSE` notice in distributions.
