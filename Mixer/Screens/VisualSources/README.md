# Optional visual source extension

`HaishinKit.VisualSources.csproj` builds the optional backends for [text and images](../../../docs/sdk-guide.md#text-image-and-asset-layers) and [WebView and Lottie layers](../../../docs/sdk-guide.md#webview-and-lottie-layers). This is an optional assembly, not a dependency of the core
`HaishinKit.csharp` project. It targets `net10.0` and `net10.0-windows`.

| API | Purpose | Dependencies / host requirements |
| --- | --- | --- |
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
compatibility. Skottie ignores it. For assets that rely on the bundled lottie-web
player, Windows hosts can choose that renderer directly on the STA UI thread.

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

Install `HaishinKit.VisualSources` in the host application. See
[package setup and platform requirements](PACKAGE.md). To build a local feed and
test the package from the SDK repository root, run

```sh
scripts/pack-visual-sources.sh
validation/visual-sources-packages/run.sh obj/visual-sources/feed
```

Both scripts accept a feed directory and an optional version, in that order.
The consumer restores only NuGet packages into a fresh cache, using the local
feed and third-party packages cached by the build. It checks publish output for
Windows, Linux and macOS, then runs the visual smoke tests on the host.

## Local validation

```sh
dotnet build Mixer/Screens/VisualSources/HaishinKit.VisualSources.csproj -c Release -f net10.0
dotnet run --project validation/visual-sources/VisualSourcesValidation.csproj -c Release -f net10.0
# Windows, no WebView2 session required
dotnet run --project validation/visual-sources/VisualSourcesValidation.csproj -c Release -f net10.0-windows
# Optional original resources folder, with native libpag available beside the test:
dotnet run --project validation/visual-sources/VisualSourcesValidation.csproj -c Release -f net10.0 -- /absolute/resources
```

The standalone validation launches no browser or GUI. It checks Lottie validation,
original-aspect fitting, Skottie keyframe motion, alpha, immutable frames and teardown, browser URL
policy, and optionally PAG rendering with SampleAlpha.pag.
The same validation also exercises the [core SDK's PAG preview and mixer
layers](../../../docs/sdk-guide.md#pag-animation-layers). Browser/WebView2 capture and scene integration require
host-runtime tests. Windows/Linux browser runtime behavior is not established
by a cross-build. Studio's existing synthetic preview/browser checks cover the
integrated host paths.

A host that already builds the core SDK separately can pass
`HaishinKitCoreAssembly=/absolute/HaishinKit.csharp.dll` to reference that exact
assembly. Otherwise the extension project builds the core through a normal
ProjectReference. Studio uses its existing fixed-core binary on net10.0 and its
normal core ProjectReference on Windows. Core SDK dependency closure is unchanged.
