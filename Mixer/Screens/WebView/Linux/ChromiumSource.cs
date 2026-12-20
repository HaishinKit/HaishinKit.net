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

    // Rapid reloads must also respect the four-source limit while older processes exit.
    static readonly SemaphoreSlim slots = new(4);
    readonly CancellationTokenSource stop = new();
    volatile ScreenFrame? latest;
    volatile string status = "Loading…";
    public ScreenFrame? Latest => latest;
    public string Status => status;
    public Task Completion { get; } = Task.CompletedTask;

    public ChromiumSource(string? url, string? css, int width, int height)
        : this(url, css, width, height, new()) { }

    internal ChromiumSource(string? url, string? css, int width, int height, WebViewCaptureOptions capture)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            status = "Enter a URL and reload.";
            return;
        }
        if (url.Length > 4096 || css?.Length > 16384 ||
            !Uri.TryCreate(url.Trim(), UriKind.Absolute, out var address) || !Allowed(address, address))
        {
            status = "Check the browser URL and CSS.";
            return;
        }
        if (EffectiveUser() == 0)
        {
            status = "Run as a regular user. Chromium cannot start as root.";
            return;
        }
        var viewport = new ViewportSize
        {
            Width = Math.Clamp(width, 32, 1280),
            Height = Math.Clamp(height > 0 ? height : 360, 32, 720)
        };
        Completion = Task.Run(() => RunAsync(address, css ?? "", viewport, capture, stop.Token));
    }

    public static bool Allowed(Uri target, Uri origin) =>
        target.IsAbsoluteUri && origin.IsAbsoluteUri && target.Scheme is "http" or "https" && target.UserInfo.Length == 0 &&
        (origin.IsLoopback
            ? target.IsLoopback && target.Scheme == origin.Scheme && target.Host == origin.Host && target.Port == origin.Port
            : target.Scheme == "https" && !target.IsLoopback);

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
        bool acquired = false, launched = false;
        try
        {
            await slots.WaitAsync(cancellation);
            acquired = true;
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
            while (!cancellation.IsCancellationRequested)
            {
                long start = Stopwatch.GetTimestamp();
                if (!Allows(page.Url)) throw new InvalidDataException();
                byte[] png = await page.ScreenshotAsync(new() { OmitBackground = true, Type = ScreenshotType.Png })
                    .WaitAsync(cancellation);
                if (!Allows(page.Url) || png.Length > 6 * 1024 * 1024) throw new InvalidDataException();
                using var bitmap = SKBitmap.Decode(png, new SKImageInfo(viewport.Width, viewport.Height,
                    SKColorType.Bgra8888, SKAlphaType.Unpremul));
                if (bitmap == null || bitmap.Width != viewport.Width || bitmap.Height != viewport.Height)
                    throw new InvalidDataException();
                latest = ScreenFrame.FromBgra32(bitmap.Bytes, bitmap.Width, bitmap.Height, bitmap.RowBytes);
                status = "Receiving";
                var delay = TimeSpan.FromMilliseconds(capture.CaptureIntervalMs) - Stopwatch.GetElapsedTime(start);
                if (delay > TimeSpan.Zero) await Task.Delay(delay, cancellation);
            }
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            // Diagnostics from the browser may contain the private page URL.
            status = launched ? "Browser capture failed. Reload to retry."
                : !OperatingSystem.IsLinux() ? "Chromium could not start. Check the browser installation and sandbox."
                : "Chromium could not start. Check the browser installation and sandbox.";
        }
        finally
        {
            latest = null;
            if (cancellation.IsCancellationRequested) status = "Inactive";
            if (acquired) slots.Release();
        }
    }

    int disposed;
    public void Dispose() { if (Interlocked.Exchange(ref disposed, 1) != 0) return; stop.Cancel(); latest = null; _ = Completion.ContinueWith(_ => stop.Dispose(), TaskScheduler.Default); }
    public async ValueTask DisposeAsync() { Dispose(); await Completion.ConfigureAwait(false); }
}
#endif
