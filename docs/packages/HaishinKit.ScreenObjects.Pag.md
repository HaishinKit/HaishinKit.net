# HaishinKit.ScreenObjects.Pag

Use `PagScreenObject` to add a looping PAG layer to a HaishinKit scene.
This package depends only on the .NET 10 HaishinKit SDK. Deploy libpag with
your app and keep the license notices for the build you use.

Install the package with the following command.

```sh
dotnet add package HaishinKit.ScreenObjects.Pag --version 0.1.0
```

```csharp
using HaishinKit.Mixer.Screens;

using var animation = PagScreenObject.Load("overlay.pag", outputFrameRate: 30);
ScreenObject layer = animation.CreateScreenObject(
    Guid.NewGuid(), "Overlay", new ScreenPlacement(0, 0, 640, 360, Fit: true));
var screen = new Screen([layer]);
var firstFrame = screen.VideoAt(0);
```

Consecutive requests for the same frame index reuse the decoded frame.
For up to 8 MiB of BGRA pixels per source, different indices with identical
pixels also reuse the previous NV12 and alpha planes. Only the conversion
is skipped when the index changes.

Match the output frame rate to your mixer. Keep the animation alive while
the layer is in use. For a bounded preview, use `PagDecoder` from
`HaishinKit.Mixer.Screens.Pag`.

Supply `pag.dll` or `libpag.dll` on Windows, `libpag.so` on Linux or
`libpag.dylib` on macOS. For both animation formats you can add
`HaishinKit.ScreenObjects.Lottie` alongside this package.
`HaishinKit.ScreenObjects.All` includes both, text, images and browser capture.
