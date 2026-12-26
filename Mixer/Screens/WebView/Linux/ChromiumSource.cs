#if !WINDOWS
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Playwright;
using SkiaSharp;

namespace HaishinKit.Mixer.Screens.WebView.Linux;

// A dedicated browser per source keeps cookies, downloads and privileges
// separate from the user's browser. The URL and stylesheet stay off the command line.
public sealed class ChromiumSource : IScreenRenderer
{
    [DllImport("libc", EntryPoint = "geteuid")]
    public static extern uint EffectiveUser();

    readonly WebViewLifetime<ChromiumSource> lifetime = new();
    public ScreenFrame? Latest => lifetime.Latest;
    public string Status => lifetime.Status;
    public Task Completion { get; } = Task.CompletedTask;

    public ChromiumSource(string? url, string? css, int width, int height)
        : this(url, css, width, height, new()) { }

    internal ChromiumSource(string? url, string? css, int width, int height, WebViewCaptureOptions capture)
    {
        if (!WebViewOpenSettings.TryCreate(url, css, width, height, out var settings, out var error))
        {
            lifetime.Publish(null, error);
            return;
        }
        if (EffectiveUser() == 0)
        {
            lifetime.Publish(null, "Run as a regular user. Chromium cannot start as root.");
            return;
        }
        var viewport = new ViewportSize { Width = settings.Width, Height = settings.Height };
        Completion = Task.Run(() => lifetime.RunAsync(
            token => RunAsync(settings.Address, settings.Css, viewport, capture, token)));
    }

    /// <summary>Allows credential-free HTTPS between remote sites or HTTP(S) within one loopback origin.</summary>
    public static bool Allowed(Uri target, Uri origin) => WebViewNavigationPolicy.IsAllowed(target, origin);

    public static string? SystemBrowser() =>
        new[] { "/usr/bin/google-chrome-stable", "/usr/bin/google-chrome", "/usr/bin/chromium",
            "/usr/bin/chromium-browser", "/snap/bin/chromium" }.FirstOrDefault(File.Exists);

    public static Task<IBrowser> LaunchAsync(IPlaywright playwright)
    {
        if (EffectiveUser() == 0) throw new PlatformNotSupportedException();
        Task<IBrowser> Launch(string? executable) => playwright.Chromium.LaunchAsync(new()
        {
            Headless = true, ChromiumSandbox = true, ExecutablePath = executable,
            Args = ["--mute-audio"], Timeout = 15000
        });
        return TryBrowsersAsync(Launch);
    }

    static async Task<T> TryBrowsersAsync<T>(Func<string?, Task<T>> Launch)
    {
        if (!OperatingSystem.IsLinux()) return await Launch(null);
        // A managed browser explicitly selected by the user takes precedence.
        bool managed = !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("PLAYWRIGHT_BROWSERS_PATH"));
        var system = SystemBrowser();
        if (system == null) return await Launch(null);
        try { return await Launch(managed ? null : system); }
        catch (PlaywrightException) { return await Launch(managed ? system : null); }
    }

    static Task<IBrowserContext> LaunchProfileAsync(IPlaywright playwright, WebViewCaptureOptions capture,
        Guid profileId, ViewportSize viewport)
    {
        var root = capture.UserDataFolder ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "HaishinKit", "VisualSources", "Chromium");
        var folder = Path.Combine(root, profileId.ToString("N"));
        return TryBrowsersAsync(executable => playwright.Chromium.LaunchPersistentContextAsync(folder, new()
        {
            Headless = true, ChromiumSandbox = true, ExecutablePath = executable,
            Args = ["--mute-audio"], Timeout = 15000,
            AcceptDownloads = false, Permissions = [], ServiceWorkers = ServiceWorkerPolicy.Block,
            ViewportSize = viewport, DeviceScaleFactor = 1
        }));
    }

    async Task RunAsync(Uri address, string css, ViewportSize viewport, WebViewCaptureOptions capture, CancellationToken cancellation)
    {
        bool launched = false;
        try
        {
            using var playwright = await Playwright.CreateAsync();
            cancellation.ThrowIfCancellationRequested();
            await using var browser = capture.PersistentProfileId.HasValue ? null : await LaunchAsync(playwright);
            cancellation.ThrowIfCancellationRequested();
            await using var context = capture.PersistentProfileId is Guid id
                ? await LaunchProfileAsync(playwright, capture, id, viewport)
                : await browser!.NewContextAsync(new()
            {
                AcceptDownloads = false, Permissions = [], ServiceWorkers = ServiceWorkerPolicy.Block,
                ViewportSize = viewport, DeviceScaleFactor = 1
            });
            launched = true;
            cancellation.ThrowIfCancellationRequested();
            bool Allows(string url) => Uri.TryCreate(url, UriKind.Absolute, out var target) && Allowed(target, address);
            await context.RouteAsync("**/*", route => Allows(route.Request.Url)
                ? route.ContinueAsync() : route.AbortAsync());
            await context.AddInitScriptAsync(
                "if (window === window.top) { const style = new CSSStyleSheet(); style.replaceSync(" +
                JsonSerializer.Serialize(css) + "); document.adoptedStyleSheets = [...document.adoptedStyleSheets, style]; }");
            var page = context.Pages.FirstOrDefault() ?? await context.NewPageAsync();
            context.Page += (_, popup) => { if (popup != page) _ = popup.CloseAsync(); };
            page.SetDefaultTimeout(5000);
            await page.GotoAsync(address.AbsoluteUri, new() { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = 15000 })
                .WaitAsync(cancellation);
            byte[]? previousPng = null;
            while (!cancellation.IsCancellationRequested)
            {
                long start = Stopwatch.GetTimestamp();
                if (!Allows(page.Url)) throw new InvalidDataException();
                byte[] png = await page.ScreenshotAsync(new() { OmitBackground = true, Type = ScreenshotType.Png })
                    .WaitAsync(cancellation);
                if (!Allows(page.Url) || png.Length > 6 * 1024 * 1024) throw new InvalidDataException();
                // Playwright returns an owned PNG. Compare before allocating decoded pixels.
                if (previousPng == null || !png.AsSpan().SequenceEqual(previousPng))
                {
                    using var bitmap = SKBitmap.Decode(png, new SKImageInfo(viewport.Width, viewport.Height,
                        SKColorType.Bgra8888, SKAlphaType.Unpremul));
                    if (bitmap == null || bitmap.Width != viewport.Width || bitmap.Height != viewport.Height)
                        throw new InvalidDataException();
                    var frame = ScreenFrame.FromBgra32(bitmap.GetPixelSpan(), bitmap.Width, bitmap.Height, bitmap.RowBytes);
                    lifetime.Publish(frame, "Receiving");
                    previousPng = png;
                }
                var delay = TimeSpan.FromMilliseconds(capture.CaptureIntervalMs) - Stopwatch.GetElapsedTime(start);
                if (delay > TimeSpan.Zero) await Task.Delay(delay, cancellation);
            }
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            // Diagnostics from the browser may contain the private page URL.
            lifetime.Publish(null, launched ? "Browser capture failed. Reload to retry."
                : "Chromium could not start. Check the browser installation and sandbox.");
        }
    }

    public void Dispose() => lifetime.RequestStop(Completion, preserveCompletedStatus: true);

    public async ValueTask DisposeAsync() { Dispose(); await Completion.ConfigureAwait(false); }
}
#endif
