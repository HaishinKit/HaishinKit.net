# macOS WebKit browser source

`HaishinKit.Mixer.Screens.WebView.MacOS.WebKitBrowserSource` captures a URL and CSS
as immutable mixer `ScreenFrame` objects. It migrates Studio's WebKit source to
the SDK; it does not depend on Avalonia or start Chromium.

The host must initialize AppKit and keep its main thread/run loop running for
WebKit. Capture runs from a worker, and all native view operations run on the
main queue. Await shutdown asynchronously; blocking the main thread while
waiting for `Completion` can deadlock native view closure.

```csharp
using HaishinKit.Mixer.Screens;
using HaishinKit.Mixer.Screens.WebView.MacOS;

await using var source = new WebViewScreenObject(new WebKitBrowserSource(url, css, 640, 360));
var layer = source.CreateScreenObject(Guid.NewGuid(), "Browser", new ScreenPlacement(0, 0, 640, 360));
// From the host's mixer/update loop:
ScreenFrame? frame = source.Latest;
string status = source.Status;
// On removal: Dispose() initiates shutdown; await Completion or DisposeAsync().
```

A source defaults to a nonpersistent website data store isolated from the user's browser.
An optional `WebViewCaptureOptions` argument enables a dedicated WebKit-managed
persistent store by ID on macOS 14+. See [browser settings](../Mixer/Screens/VisualSources/README.md#browser-settings).
Rebuild libhkwebkit for the configured entry point. URLs/CSS are not placed on the command line or
included in error status. The source captures video only: audio, input interaction,
downloads, popups, file upload, dialogs, credential prompts and media capture are
not provided. TLS uses WebKit's standard certificate validation.

The managed and native policies retain Studio's restrictions: remote sources
use HTTPS and cannot navigate to literal loopback origins; local HTTP(S) sources
stay within the exact scheme, host and port. Content rules also restrict
subresources and WebSockets. This is a bounded overlay source, not a general
network sandbox or protection against arbitrary DNS changes. `IsNavigationAllowed`
exposes the managed policy without starting WebKit.

URL length is limited to 4096 characters, CSS to 16384. Dimensions are clamped to
32–1280 by 32–720. Up to four SDK source workers are active; additional instances
wait for a slot and can be cancelled while waiting. Native snapshots run about
five times per second by default, while managed polling copies only new frames. Partial
alpha is unpremultiplied before conversion to the mixer's frame format. Offscreen
render windows never become key. Disposal releases views and temporary content
rule directories; `ActiveCount` is diagnostic and includes closing native views.

Build and package beside the application:

```sh
MACOSX_DEPLOYMENT_TARGET=15.5 ARCHS=arm64 bash Mixer/Screens/WebView/MacOS/build.sh /absolute/output/libhkwebkit.dylib
```

The host signs the library with the rest of its bundle. This migration keeps the
macOS 15.5 build target; actual validation was on Apple Silicon/macOS 27.2.
The API throws `PlatformNotSupportedException` on other OSes. See [WebView and Lottie layers](sdk-guide.md#webview-and-lottie-layers) for platform selection.

Validation:

```sh
dotnet run --project validation/webkit-source/WebKitSourceValidation.csproj
python3 validation/webkit-source/native.py /absolute/fresh-output
```

The first checks public API origin policy, invalid sources and repeated disposal.
The standalone AppKit native host checks CSS, full/partial alpha, animation,
configured intervals, persistent profile reuse, cookie isolation, same-source cookies, denied cross-origin subresources/popups
and repeated teardown using only local synthetic pages. Studio additionally
checks the managed SDK source through WebViewScreenObject, including hide/show, reload,
removal, shutdown and independently decoded mixer recording.
