# Choosing screen objects

The [core SDK](../../../HaishinKit.csharp.csproj) defines `ScreenObject`, a layer placed in a scene.
Call `CreateScreenObject` on a source to give its layer a position, size and drawing order.
`HaishinKit.ScreenObjects.All` is the NuGet package that installs all the visual renderers together.
You can also select one or both animation packages independently.

| API | NuGet package |
| --- | --- |
| `PagScreenObject`, `PagDecoder`, `PagFrameSource` | [HaishinKit.ScreenObjects.Pag](../../../docs/packages/HaishinKit.ScreenObjects.Pag.md) |
| `LottieScreenObject`, `LottieAsset`, `SkottieSource` | [HaishinKit.ScreenObjects.Lottie](../../../docs/packages/HaishinKit.ScreenObjects.Lottie.md) |
| [Text and image helpers](../../../docs/sdk-guide.md#text-image-and-asset-layers), [browser capture](../../../docs/sdk-guide.md#webview-and-lottie-layers), Windows lottie-web player and both animation packages | [HaishinKit.ScreenObjects.All](PACKAGE.md) |

All three packages target `net10.0` and `net10.0-windows`. The published
`0.1.0-preview.2` release predates these packages.

To upgrade, replace the retired `HaishinKit.VisualSources` reference with
`HaishinKit.ScreenObjects.All` or its [project file](HaishinKit.ScreenObjects.All.csproj).
If you used animation types through the core SDK alone, add the relevant
standalone packages. Rebuild the app with matching SDK versions. Type names and
namespaces stay the same.

## Runtime requirements

| API | Purpose | Dependencies / host requirements |
| --- | --- | --- |
| `PagScreenObject.Load` and `PagDecoder` | Full-size scene playback and bounded previews | Host-provided [libpag](../../../docs/sdk-guide.md#pag-animation-layers) |
| `TextScreenObject.Render` | Draws wrapped plain text into a transparent frame with a chosen font family | SkiaSharp and installed fonts |
| `ImageScreenObject.Load` / `Decode` | Decodes files or encoded bytes up to 32 MiB and 32 million pixels | SkiaSharp |
| `ImageScreenObject.NormalizePng` | Produces an even-sized PNG for portable scene caches | SkiaSharp |
| `WebViewScreenObject.Open` on Linux | Sandboxed Chromium URL/CSS capture; immutable NV12/alpha frames | net10.0, Playwright and a sandbox-capable Chromium installation |
| `WebViewScreenObject.Open` on Windows | Windows browser capture | net10.0-windows, WebView2 Runtime, STA UI thread with a running synchronization context |
| `WebViewScreenObject.Open` on macOS | Core WebKit browser capture | AppKit main loop and libhkwebkit |
| `LottieScreenObject.Open` on all desktop targets | Worker-owned Lottie rendering and immutable frames | SkiaSharp.Skottie; no browser required |

Studio owns its asset catalog, scene placement, gain and user messages.
External Lottie resources are not supported.

```csharp
using HaishinKit.Mixer.Screens;
using HaishinKit.Mixer.Screens.Lottie;

await using var lottie = LottieScreenObject.Open(LottieAsset.Load("animation.json"));
var frame = lottie.Latest; // immutable SDK ScreenFrame, including alpha
```

Skottie retains a maximum of five active workers, including sources winding
down, to cover four layers and an isolated preview. Dispose cancels presentation;
DisposeAsync waits for native animation objects to be released. Chromium keeps
its four-source slot limit, latest-frame capture, browser sandbox, muted audio,
blocked downloads/permissions/service workers/popups, original URL/resource
policy and generic error messages without private URLs. It must run as a regular
user; the SDK does not disable Chromium's sandbox to support root.

## Browser settings

WebView2, Chromium and WebKit use the same managed URL checks. Both the
source and destination must be absolute URLs without embedded credentials.
Remote HTTPS sources may load other remote HTTPS sites. HTTP and HTTPS
loopback sources must keep the same scheme, host and effective port.
For example, `localhost` and `127.0.0.1` are different hosts.

The default captures a snapshot every 200 ms in a fresh, private session.
Set the interval to 16–10000 ms. A slow capture delays the next snapshot.
This controls snapshot timing independently of the mixer frame rate.

```csharp
using HaishinKit.Mixer.Screens;

var options = new WebViewCaptureOptions { CaptureIntervalMs = 100 };
await using var browser = WebViewScreenObject.Open(options, url, css, 640, 360);
```

For opt-in persistence set `PersistentProfileId` to a nonempty GUID, save the ID
per trusted source, and reuse it only after awaiting disposal. A browser profile
can retain cookies, site data and browsing history. Session cookie lifetime is
browser-specific. Disabling persistence leaves old data on disk. Never use
a personal browser profile directory or accept profile IDs from external scenes.

| Platform | Default | Persistent profile | Optional absolute `UserDataFolder` |
| --- | --- | --- | --- |
| Windows | WebView2 InPrivate | Named WebView2 profile | WebView2 environment directory, including for private sources |
| Linux | New Chromium context | Dedicated Chromium directory per ID | Parent directory for persistent profiles only |
| macOS | Temporary WKWebsiteDataStore | Identifier-based WKWebsiteDataStore on macOS 14+ | Managed by WebKit |

Check `WebViewCaptureOptions.SupportsPersistentProfiles` and `SupportsUserDataFolder`
for platform support. `Validate()` rejects incompatible settings before startup.
The original `Open(url, css, width, height, userDataFolder)` remains private.
Its folder argument is Windows-only. Rebuild the macOS bridge for custom settings.

## Explicit WebView2 playback on Windows

`LottieScreenObject.Open` accepts the previous `userDataFolder` argument for
compatibility. Skottie ignores it. To use the bundled lottie-web player, reference
`HaishinKit.ScreenObjects.All` and open the Windows renderer on the STA UI thread.

```csharp
using HaishinKit.Mixer.Screens;
using HaishinKit.Mixer.Screens.Lottie;
using HaishinKit.Mixer.Screens.WebView.Windows;

var asset = LottieAsset.Load("animation.json");
await using var animation = new LottieScreenObject(asset,
    WebView2BrowserSources.Open(new WebView2BrowserLayer(asset)));
```

WebView2 runs all controller/window operations on the host's STA thread. It
keeps four active capture slots, fresh InPrivate profile names, transparent
captures and denied privileged interactions. Opening validates that STA/synchronization-context requirement. Dispose is safe
from another thread: it cancels work and the owner-context finally closes the
controller/window. Await the view's `Completion` or
`DisposeAsync` asynchronously while the UI loop is running; do not synchronously
join it on the UI thread. Hosts can pass their existing application directory. The bundled Lottie HTML/JS
and licensed lottie-web player are served from an isolated synthetic HTTPS
origin; external requests remain denied.

Lottie JSON is limited to 4 MiB; images must be embedded. Viewports are bounded
to 1280x720 and composition fitting uses the original aspect ratio.

## NuGet

To build and check the local feed from the SDK repository root, run

```sh
feed=./obj/screen-objects/feed
version=0.1.0
bash scripts/pack-screen-objects.sh "$feed" "$version"
bash validation/visual-sources-packages/run.sh "$feed" "$version"
```

The feed contains the base SDK, both animation packages and `HaishinKit.ScreenObjects.All`.
Both scripts accept a feed directory and an optional version, in that order.
The consumer uses a fresh package cache. It checks the base SDK, each animation
package and both together for unwanted dependencies. It also checks the full
package's publish output for Windows, Linux and macOS and runs the rendering
checks on the host. To test native PAG playback, make libpag available to the
loader and pass the directory containing `SampleAlpha.pag` as the third argument
to `run.sh`.

## Local validation

```sh
dotnet build Mixer/Screens/All/HaishinKit.ScreenObjects.All.csproj -c Release -f net10.0
dotnet run --project validation/visual-sources/VisualSourcesValidation.csproj -c Release -f net10.0
# Windows, no WebView2 session required
dotnet run --project validation/visual-sources/VisualSourcesValidation.csproj -c Release -f net10.0-windows
# Optional original resources folder, with native libpag available beside the test:
dotnet run --project validation/visual-sources/VisualSourcesValidation.csproj -c Release -f net10.0 -- /absolute/resources
```

The standalone validation launches no browser or GUI. It checks Lottie validation,
original-aspect fitting, Skottie keyframe motion, alpha, immutable frames and teardown, browser URL
policy, and optionally [PAG preview and mixer layers](../../../docs/sdk-guide.md#pag-animation-layers)
with `SampleAlpha.pag`. Browser/WebView2 capture and scene integration require
host-runtime tests. Windows/Linux browser runtime behavior is not established
by a cross-build. Studio's existing synthetic preview/browser checks cover the
integrated host paths.

A host that already builds the core SDK separately can pass
`HaishinKitCoreAssembly=/absolute/HaishinKit.csharp.dll` to reference that exact
assembly. Otherwise the visual source projects build the core through a normal
ProjectReference. Studio uses its existing fixed-core binary on net10.0 and its
normal core ProjectReference on Windows. Core SDK dependency closure is unchanged.
