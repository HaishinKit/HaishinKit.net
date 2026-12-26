#if WINDOWS
// Avalonia hosts the WebView controller directly.
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using HaishinKit.Mixer.Screens.Lottie;
using Microsoft.Web.WebView2.Core;

namespace HaishinKit.Mixer.Screens.WebView.Windows;

public class WebView2BrowserLayer
{
    public const int MaxWidth = WebViewOpenSettings.MaxWidth;
    public const int MaxHeight = WebViewOpenSettings.MaxHeight;
    public const int MaxSources = WebViewLifetime<WebView2BrowserSources.View>.MaxSources;
    public const int LottieCaptureIntervalMs = 33;
    private const int MinimumLottieViewport = 32;
    public static readonly Uri LottieAddress = new("https://lottie.haishinkit.invalid/");
    private volatile WebViewOutput output = new("Waiting to Load");
    private int hasView;

    public WebView2BrowserLayer(string url, string css, int width, int height)
    {
        if (WebViewOpenSettings.ParseAddress(url, trim: false) is not { } address)
            throw new ArgumentException("Enter an HTTPS URL or a loopback HTTP URL for local testing.");
        if (css.Length > WebViewOpenSettings.MaxCssLength)
            throw new ArgumentException("Custom CSS is limited to 16,384 characters.");
        if (width is < 2 or > MaxWidth || height is < 2 or > MaxHeight)
            throw new ArgumentException("Browser width must be 2–1280 and height must be 2–720.");

        Address = address;
        Css = css;
        Width = width;
        Height = height;
    }

    public Uri Address { get; }
    public string Css { get; }
    public int Width { get; }
    public int Height { get; }
    public LottieAsset? Lottie { get; }

    public WebView2BrowserLayer(LottieAsset lottie)
    {
        Lottie = lottie;
        Address = LottieAddress;
        Css = "";
        // Very small WebView viewports can capture as transparent. The compositor still uses
        // the scene dimensions and original aspect ratio, independently of this oversampling.
        Width = Math.Max(MinimumLottieViewport, lottie.Width);
        Height = Math.Max(MinimumLottieViewport, lottie.Height);
    }
    public string Status => output.Status;
    public ScreenFrame? GetFrame(long _) => output.Latest;

    public void SetFrame(ScreenFrame? value) => output.Latest = value;
    public void SetStatus(string value) => output.Status = value;

    internal WebViewOutput BeginView()
    {
        // The first view adopts any caller-provided frame and status. Reopening
        // isolates the layer from late events and disposal of the previous view.
        var initial = output;
        if (Interlocked.Exchange(ref hasView, 1) == 0) return initial;
        return output = new("Waiting to Load");
    }

    /// <summary>Allows credential-free HTTPS between remote sites or HTTP(S) within one loopback origin.</summary>
    public static bool IsAllowed(Uri address, Uri source) => WebViewNavigationPolicy.IsAllowed(address, source);
}

public static class WebView2BrowserSources
{
    const int LottieLoadTimeoutMs = 15000;
    [ThreadStatic] static Task<CoreWebView2Environment>? environment;
    [ThreadStatic] static string? environmentFolder;

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    static extern nint CreateWindowExW(uint exStyle, string className, string windowName,
        uint style, int x, int y, int width, int height, nint parent, nint menu, nint instance, nint param);

    [DllImport("user32.dll")]
    static extern bool DestroyWindow(nint hwnd);

    public static View Open(WebView2BrowserLayer layer, string? userDataFolder = null)
        => OpenConfigured(layer, new WebViewCaptureOptions { UserDataFolder = userDataFolder });

    internal static View OpenConfigured(WebView2BrowserLayer layer, WebViewCaptureOptions capture)
    {
        if (!OperatingSystem.IsWindows() || Thread.CurrentThread.GetApartmentState() != ApartmentState.STA ||
            SynchronizationContext.Current is null || SynchronizationContext.Current.GetType() == typeof(SynchronizationContext))
            throw new InvalidOperationException("WebView2 capture must open on an STA UI thread with its running synchronization context.");
        string folder = capture.UserDataFolder ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "HaishinKit", "VisualSources", "WebView2");
        if (environment == null || environment.IsFaulted || environmentFolder != folder)
        {
            environment = CoreWebView2Environment.CreateAsync(userDataFolder: folder);
            environmentFolder = folder;
        }
        var view = new View(layer);
        view.Completion = view.RunAsync(environment, capture);
        return view;
    }

    public sealed class View(WebView2BrowserLayer layer) : IScreenRenderer
    {
        readonly WebViewLifetime<View> lifetime = new(layer.BeginView());
        public ScreenFrame? Latest => disposed ? null : lifetime.Latest;
        public string Status => disposed ? "Inactive" : lifetime.Status;
        public Task Completion { get; internal set; } = Task.CompletedTask;
        private CoreWebView2Controller? controller;
        private nint host;
        private bool ready;
        private bool disposed => lifetime.IsStopping;
        readonly int ownerThread = Environment.CurrentManagedThreadId;
        private int navigationVersion;
        private ulong navigationId;
        private long navigationCompletedAt;
        private (string Data, ScreenFrame Frame)? previousScreenshot;

        internal Task RunAsync(Task<CoreWebView2Environment> initialization, WebViewCaptureOptions capture)
            => lifetime.RunAsync(token => RunControllerAsync(initialization, capture, token));

        private async Task RunControllerAsync(Task<CoreWebView2Environment> initialization,
            WebViewCaptureOptions capture, CancellationToken cancellation)
        {
            try
            {
                lifetime.PublishStatus("Starting WebView2…");
                var runtime = await initialization.WaitAsync(cancellation);
                if (disposed)
                    return;
                // Keep controller lifetime and thread affinity on the Avalonia STA.
                host = CreateWindowExW(0x08000080, "STATIC", "HaishinKit Browser", 0x90000000,
                    -32000, -32000, layer.Width, layer.Height, 0, 0, 0, 0);
                if (host == 0) throw new InvalidOperationException("Cannot create WebView host");
                var options = runtime.CreateCoreWebView2ControllerOptions();
                options.IsInPrivateModeEnabled = capture.PersistentProfileId == null;
                options.ProfileName = (capture.PersistentProfileId ?? Guid.NewGuid()).ToString("N");
                var created = await runtime.CreateCoreWebView2ControllerAsync(host, options);
                if (disposed)
                {
                    created.Close();
                    return;
                }
                controller = created;
                controller.DefaultBackgroundColor = Color.Transparent;
                controller.Bounds = new Rectangle(0, 0, layer.Width, layer.Height);
                controller.IsVisible = true;
                CoreWebView2 web = controller.CoreWebView2;
                Configure(web);
                await web.CallDevToolsProtocolMethodAsync("Emulation.setDeviceMetricsOverride",
                    JsonSerializer.Serialize(new { width = layer.Width, height = layer.Height, deviceScaleFactor = 1, mobile = false }));
                await web.CallDevToolsProtocolMethodAsync("Emulation.setDefaultBackgroundColorOverride",
                    """{"color":{"r":0,"g":0,"b":0,"a":0}}""");
                if (layer.Lottie is null)
                {
                    await web.AddScriptToExecuteOnDocumentCreatedAsync(
                        "if (window === window.top) { const style = new CSSStyleSheet();" +
                        "style.replaceSync(" + JsonSerializer.Serialize(layer.Css) + ");" +
                        "document.adoptedStyleSheets = [...document.adoptedStyleSheets, style]; }");
                }
                if (disposed)
                    return;
                web.Navigate(layer.Address.AbsoluteUri);
                while (!disposed)
                {
                    long start = Environment.TickCount64;
                    bool started = ready;
                    if (started) await CaptureAsync(web);
                    // Poll navigation independently so a long interval does not delay the first frame.
                    int delay = layer.Lottie != null ? WebView2BrowserLayer.LottieCaptureIntervalMs
                        : started ? Math.Max(1, capture.CaptureIntervalMs - (int)(Environment.TickCount64 - start)) : 16;
                    await Task.Delay(delay, cancellation);
                }
            }
            catch (WebView2RuntimeNotFoundException)
            {
                lifetime.Publish(null, "WebView2 Runtime was not found.");
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                lifetime.Publish(null, layer.Lottie is null ? "Could not capture browser video. Reload to try again."
                    : "Could not play the Lottie animation. Reload to try again.");
            }
            finally { previousScreenshot = null; CloseController(); }
        }

        private void Configure(CoreWebView2 web)
        {
            web.IsMuted = true;
            web.Settings.AreHostObjectsAllowed = false;
            web.Settings.IsWebMessageEnabled = false;
            web.Settings.AreDevToolsEnabled = false;
            web.Settings.AreDefaultScriptDialogsEnabled = false;
            web.Settings.AreDefaultContextMenusEnabled = false;
            web.Settings.IsPasswordAutosaveEnabled = false;
            web.Settings.IsGeneralAutofillEnabled = false;
            web.Settings.AreBrowserAcceleratorKeysEnabled = false;
            web.NewWindowRequested += (_, e) => e.Handled = true;
            web.PermissionRequested += (_, e) =>
            {
                e.State = CoreWebView2PermissionState.Deny;
                e.SavesInProfile = false;
                e.Handled = true;
            };
            web.LaunchingExternalUriScheme += (_, e) => e.Cancel = true;
            web.DownloadStarting += (_, e) => { e.Cancel = true; e.Handled = true; };
            web.BasicAuthenticationRequested += (_, e) => e.Cancel = true;
            web.ClientCertificateRequested += (_, e) => { e.Cancel = true; e.Handled = true; };
            web.ProcessFailed += (_, _) =>
            {
                ready = false;
                previousScreenshot = null;
                lifetime.Publish(null, "The browser stopped. Reload to try again.");
            };
            web.NavigationStarting += (_, e) =>
            {
                ready = false;
                previousScreenshot = null;
                navigationVersion++;
                navigationId = e.NavigationId;
                e.Cancel = !Allows(e.Uri);
                lifetime.Publish(null, e.Cancel ? "The page navigated to an unauthorized URL." : "Loading…");
            };
            web.FrameNavigationStarting += (_, e) => e.Cancel = !Allows(e.Uri);
            web.NavigationCompleted += (_, e) =>
            {
                if (e.NavigationId != navigationId || disposed)
                    return;
                ready = e.IsSuccess;
                navigationCompletedAt = Environment.TickCount64;
                if (!ready)
                    lifetime.Publish(null, layer.Lottie is null ? "Could not load the page. Check the URL and reload."
                        : "Could not load the Lottie player.");
            };
            web.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All, CoreWebView2WebResourceRequestSourceKinds.All);
            web.WebResourceRequested += (_, e) =>
            {
                if (layer.Lottie is { } lottie)
                    ServeLottie(web, e, lottie);
                else if (!Allows(e.Request.Uri))
                    e.Response = web.Environment.CreateWebResourceResponse(null, 403, "Forbidden", "");
            };
        }

        private static void ServeLottie(CoreWebView2 web, CoreWebView2WebResourceRequestedEventArgs e, LottieAsset lottie)
        {
            if (Uri.TryCreate(e.Request.Uri, UriKind.Absolute, out Uri? address) && address.Scheme == "data")
                return; // The player's CSP restricts these URLs to images and fonts.

            string root = WebView2BrowserLayer.LottieAddress.AbsoluteUri;
            (Stream? content, string type) = e.Request.Uri switch
            {
                var url when url == root => (typeof(WebView2BrowserSources).Assembly.GetManifestResourceStream("LottiePlayer.html"), "text/html"),
                var url when url == root + "LottiePlayer.js" =>
                    (typeof(WebView2BrowserSources).Assembly.GetManifestResourceStream("LottiePlayer.js"), "text/javascript"),
                var url when url == root + "lottie_light.min.js" =>
                    (typeof(WebView2BrowserSources).Assembly.GetManifestResourceStream("lottie_light.min.js"), "text/javascript"),
                var url when url == root + "animation.json" =>
                    (new MemoryStream(Encoding.UTF8.GetBytes(lottie.Json), writable: false), "application/json"),
                _ => (null, "")
            };
            e.Response = content is null
                ? web.Environment.CreateWebResourceResponse(null, 403, "Forbidden", "")
                : web.Environment.CreateWebResourceResponse(content, 200, "OK", $"Content-Type: {type}; charset=utf-8");
        }

        private bool Allows(string url) => Uri.TryCreate(url, UriKind.Absolute, out Uri? address) &&
            (layer.Lottie is null ? WebView2BrowserLayer.IsAllowed(address, layer.Address) : address == WebView2BrowserLayer.LottieAddress);

        private async Task CaptureAsync(CoreWebView2 web)
        {
            int version = navigationVersion;
            if (layer.Lottie is not null)
            {
                string status = await web.ExecuteScriptAsync("typeof renderFrame === 'function' ? renderFrame() : 'failed'");
                if (disposed || !ready || version != navigationVersion)
                    return;
                if (status == "\"loading\"" && Environment.TickCount64 - navigationCompletedAt < LottieLoadTimeoutMs)
                    return;
                if (status != "\"ready\"")
                    throw new InvalidOperationException("Lottie playback failed.");
            }
            string screenshot = await web.CallDevToolsProtocolMethodAsync("Page.captureScreenshot",
                """{"format":"png","fromSurface":true,"captureBeyondViewport":false}""");
            if (disposed || !ready || version != navigationVersion)
                return;
            if (screenshot.Length > 6 * 1024 * 1024)
                throw new IOException("Browser frame exceeds the capture limit.");
            // SetFrame and SetStatus can change the output between captures. Republish even on a hit.
            var frame = previousScreenshot is { } last && last.Data == screenshot
                ? last.Frame : DecodeScreenshot(screenshot);
            previousScreenshot = (screenshot, frame);
            lifetime.Publish(frame, layer.Lottie is null ? "Receiving" : "Playing");
        }

        private ScreenFrame DecodeScreenshot(string screenshot)
        {
            using JsonDocument data = JsonDocument.Parse(screenshot);
            using var stream = new MemoryStream(data.RootElement.GetProperty("data").GetBytesFromBase64());
            using var bitmap = SkiaSharp.SKBitmap.Decode(stream, new SkiaSharp.SKImageInfo(layer.Width, layer.Height,
                SkiaSharp.SKColorType.Bgra8888, SkiaSharp.SKAlphaType.Unpremul));
            if (bitmap == null || bitmap.Width != layer.Width || bitmap.Height != layer.Height)
                throw new IOException("Unexpected browser viewport size.");
            return ScreenFrame.FromBgra32(bitmap.GetPixelSpan(), bitmap.Width, bitmap.Height, bitmap.RowBytes);
        }

        public void Dispose()
        {
            lifetime.RequestStop(Completion);
            // Native cleanup stays in RunControllerAsync's owner-context finally. Dispose may
            // be called from a mixer/background thread; DisposeAsync waits for it.
        }

        public async ValueTask DisposeAsync() { Dispose(); await Completion.ConfigureAwait(false); }

        private void CloseController()
        {
            if (Environment.CurrentManagedThreadId != ownerThread)
                throw new InvalidOperationException("WebView2 native cleanup must run on its owner UI thread.");
            var closing = controller; controller = null;
            try { closing?.Close(); }
            finally { var window = host; host = 0; if (window != 0) DestroyWindow(window); }
        }
    }
}
#endif
