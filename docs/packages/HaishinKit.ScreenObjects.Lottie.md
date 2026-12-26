# HaishinKit.ScreenObjects.Lottie

Use `LottieScreenObject` to play a Lottie JSON animation in a HaishinKit scene.
NuGet adds HaishinKit and Skottie to your .NET 10 app. Playback runs on a
worker thread without Playwright, WebView2 or libpag.

Install the package with the following command.

```sh
dotnet add package HaishinKit.ScreenObjects.Lottie --version 0.1.0
```

```csharp
using HaishinKit.Mixer.Screens;
using HaishinKit.Mixer.Screens.Lottie;

var asset = LottieAsset.Load("overlay.json");
await using var animation = LottieScreenObject.Open(asset);
ScreenObject layer = animation.CreateScreenObject(
    Guid.NewGuid(), "Overlay", new ScreenPlacement(0, 0, 640, 360, Fit: true));
var screen = new Screen([layer]);
```

Embed images in the JSON and keep the SkiaSharp native files from
`dotnet publish`. The first frame is available asynchronously. Keep the
animation alive while its layer is in use and await disposal at shutdown.

Skottie continues rendering as the animation advances. For up to 8 MiB of
BGRA pixels per source, it compares the current image with the previous one.
Identical images share the same immutable frame. A changed image gets new
output planes, so a previously returned frame remains valid.

Add `HaishinKit.ScreenObjects.Pag` for PAG layers. Use
`HaishinKit.ScreenObjects.All` for both formats, text, images, browser
capture and explicit lottie-web playback on Windows.
