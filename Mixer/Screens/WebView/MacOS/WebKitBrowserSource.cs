using System.Runtime.InteropServices;

namespace HaishinKit.Mixer.Screens.WebView.MacOS;

// A source owns one WebKit view. Native UI objects live on the main
// queue; this worker only copies complete frames into the existing mixer format.
/// <summary>Captures a macOS WebKit view as immutable mixer frames.</summary>
/// <remarks>The host must run AppKit on its main thread. Capture is video-only, limited to four
/// concurrent sources and 1280 by 720 pixels. DisposeAsync requires a running main loop.</remarks>
public sealed class WebKitBrowserSource : IScreenRenderer
{
    readonly WebViewLifetime<WebKitBrowserSource> lifetime = new();
    public ScreenFrame? Latest => lifetime.Latest;
    public string Status => lifetime.Status;
    public Task Completion { get; } = Task.CompletedTask;
    public static int ActiveCount => OperatingSystem.IsMacOS() ? CountNative() : 0;

    public WebKitBrowserSource(string? url, string? css, int width, int height)
        : this(url, css, width, height, new()) { }

    public WebKitBrowserSource(string? url, string? css, int width, int height, WebViewCaptureOptions capture)
    {
        ArgumentNullException.ThrowIfNull(capture);
        capture.Validate();
        if (!OperatingSystem.IsMacOS()) throw new PlatformNotSupportedException("WebKit browser sources require macOS.");
        if (!WebViewOpenSettings.TryCreate(url, css, width, height, out var settings, out var error))
        {
            lifetime.Publish(null, error);
            return;
        }
        Completion = Task.Run(() => lifetime.RunAsync(
            token => Run(settings.Address.AbsoluteUri, settings.Css, settings.Width, settings.Height, capture, token)));
    }
    async Task Run(string url, string css, int width, int height, WebViewCaptureOptions capture, CancellationToken cancellation)
    {
        nint handle = 0;
        try
        {
            handle = capture.CaptureIntervalMs == WebViewCaptureOptions.DefaultIntervalMs && capture.PersistentProfileId == null
                ? CreateNative(url, css, width, height)
                : CreateConfiguredNative(url, css, width, height, capture.CaptureIntervalMs, capture.PersistentProfileId?.ToString("D"));
            if (handle == 0) throw new IOException();
            var frames = new BgraFrameCache(width, height, width * 4, ScreenFrame.FromPremultipliedBgra32);
            var bytes = new byte[width*height*4]; long sequence = 0;
            while (!cancellation.IsCancellationRequested)
            {
                int state = StateNative(handle);
                if (state is 2 or 3) throw new IOException();
                if (CopyNative(handle,bytes,bytes.Length,sequence,out long next) > 0)
                {
                    var frame = frames.GetFrame(bytes);
                    lifetime.Publish(frame, "Receiving");
                    sequence = next;
                }
                await Task.Delay(Math.Min(80, capture.CaptureIntervalMs), cancellation);
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception error) when (error is not OutOfMemoryException)
        { lifetime.Publish(null, "WebKit browser capture failed. Check the URL and reload."); }
        finally
        {
            if (handle != 0) FreeNative(handle);
        }
    }

    /// <summary>Begins shutdown without blocking AppKit's main thread.</summary>
    public void Dispose() => lifetime.RequestStop(Completion, preserveCompletedStatus: true);
    /// <summary>Closes the WebKit view. Await asynchronously while the AppKit main loop remains running.</summary>
    public async ValueTask DisposeAsync() { Dispose(); await Completion.ConfigureAwait(false); }

    /// <summary>Allows credential-free HTTPS between remote sites or HTTP(S) within one loopback origin.</summary>
    public static bool IsNavigationAllowed(Uri target, Uri origin) => WebViewNavigationPolicy.IsAllowed(target, origin);

    const string Library = "hkwebkit";
    [DllImport(Library, EntryPoint="hk_browser_create")] static extern nint CreateNative(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string url,[MarshalAs(UnmanagedType.LPUTF8Str)] string css,int width,int height);
    [DllImport(Library, EntryPoint="hk_browser_create_configured")] static extern nint CreateConfiguredNative(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string url, [MarshalAs(UnmanagedType.LPUTF8Str)] string css,
        int width, int height, int interval, [MarshalAs(UnmanagedType.LPUTF8Str)] string? profile);
    [DllImport(Library, EntryPoint="hk_browser_state")] static extern int StateNative(nint handle);
    [DllImport(Library, EntryPoint="hk_browser_copy_frame")] static extern int CopyNative(nint handle,[Out] byte[] bytes,int capacity,long after,out long sequence);
    [DllImport(Library, EntryPoint="hk_browser_free")] static extern void FreeNative(nint handle);
    [DllImport(Library, EntryPoint="hk_browser_active_count")] static extern int CountNative();
}
