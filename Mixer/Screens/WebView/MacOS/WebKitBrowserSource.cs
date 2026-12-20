using System.Runtime.InteropServices;

namespace HaishinKit.Mixer.Screens.WebView.MacOS;

// A source owns one WebKit view. Native UI objects live on the main
// queue; this worker only copies complete frames into the existing mixer format.
/// <summary>Captures a macOS WebKit view as immutable mixer frames.</summary>
/// <remarks>The host must run AppKit on its main thread. Capture is video-only, limited to four
/// concurrent sources and 1280 by 720 pixels. DisposeAsync requires a running main loop.</remarks>
public sealed class WebKitBrowserSource : IScreenRenderer
{
    static readonly SemaphoreSlim slots = new(4);
    readonly CancellationTokenSource stop = new();
    volatile ScreenFrame? latest;
    volatile string status = "Loading…";
    public ScreenFrame? Latest => latest;
    public string Status => status;
    public Task Completion { get; } = Task.CompletedTask;
    public static int ActiveCount => OperatingSystem.IsMacOS() ? CountNative() : 0;

    public WebKitBrowserSource(string? url, string? css, int width, int height)
        : this(url, css, width, height, new()) { }

    public WebKitBrowserSource(string? url, string? css, int width, int height, WebViewCaptureOptions capture)
    {
        ArgumentNullException.ThrowIfNull(capture);
        capture.Validate();
        if (!OperatingSystem.IsMacOS()) throw new PlatformNotSupportedException("WebKit browser sources require macOS.");
        if (string.IsNullOrWhiteSpace(url)) { status = "Enter a URL and reload."; return; }
        if (url.Length > 4096 || css?.Length > 16384 ||
            !Uri.TryCreate(url.Trim(), UriKind.Absolute, out var address) || !IsNavigationAllowed(address, address))
        { status = "Check the browser URL and CSS."; return; }
        width = Math.Clamp(width,32,1280); height = Math.Clamp(height > 0 ? height : 360,32,720);
        Completion = Task.Run(() => Run(address.AbsoluteUri, css ?? "", width, height, capture));
    }
    async Task Run(string url, string css, int width, int height, WebViewCaptureOptions capture)
    {
        nint handle = 0; bool acquired = false;
        try
        {
            await slots.WaitAsync(stop.Token); acquired = true;
            stop.Token.ThrowIfCancellationRequested();
            handle = capture.CaptureIntervalMs == WebViewCaptureOptions.DefaultIntervalMs && capture.PersistentProfileId == null
                ? CreateNative(url, css, width, height)
                : CreateConfiguredNative(url, css, width, height, capture.CaptureIntervalMs, capture.PersistentProfileId?.ToString("D"));
            if (handle == 0) throw new IOException();
            var bytes = new byte[width*height*4]; long sequence = 0;
            while (!stop.IsCancellationRequested)
            {
                int state = StateNative(handle);
                if (state is 2 or 3) throw new IOException();
                if (CopyNative(handle,bytes,bytes.Length,sequence,out long next) > 0)
                {
                    // CGContext snapshots contain premultiplied BGRA; the mixer expects straight alpha.
                    for (int i=0;i<bytes.Length;i+=4)
                    {
                        int alpha=bytes[i+3];
                        if (alpha is 0 or 255) continue;
                        for (int channel=0;channel<3;channel++) bytes[i+channel]=(byte)Math.Min(255,(bytes[i+channel]*255+alpha/2)/alpha);
                    }
                    latest = ScreenFrame.FromBgra32(bytes,width,height,width*4);
                    sequence = next; status = "Receiving";
                }
                await Task.Delay(Math.Min(80, capture.CaptureIntervalMs), stop.Token);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (Exception error) when (error is not OutOfMemoryException)
        { status = "WebKit browser capture failed. Check the URL and reload."; }
        finally
        {
            latest = null;
            if (handle != 0) FreeNative(handle);
            if (acquired) slots.Release();
            if (stop.IsCancellationRequested) status = "Inactive";
        }
    }
    int disposed;
    /// <summary>Begins shutdown without blocking AppKit's main thread.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        stop.Cancel(); latest = null;
        _ = Completion.ContinueWith(_ => stop.Dispose(), TaskScheduler.Default);
    }
    /// <summary>Closes the WebKit view. Await asynchronously while the AppKit main loop remains running.</summary>
    public async ValueTask DisposeAsync() { Dispose(); await Completion.ConfigureAwait(false); }

    /// <summary>Allows HTTPS remote origins, or HTTP(S) loopback requests within one exact origin.</summary>
    public static bool IsNavigationAllowed(Uri target, Uri origin)
    {
        ArgumentNullException.ThrowIfNull(target); ArgumentNullException.ThrowIfNull(origin);
        return target.IsAbsoluteUri && origin.IsAbsoluteUri && target.Scheme is "http" or "https" &&
            target.UserInfo.Length == 0 && origin.UserInfo.Length == 0 &&
            (origin.IsLoopback
                ? target.IsLoopback && target.Scheme == origin.Scheme && target.Host == origin.Host && target.Port == origin.Port
                : target.Scheme == "https" && !target.IsLoopback);
    }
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
