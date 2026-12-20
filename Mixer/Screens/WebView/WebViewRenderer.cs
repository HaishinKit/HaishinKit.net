#if WINDOWS
using HaishinKit.Mixer.Screens.WebView.Windows;
#else
using HaishinKit.Mixer.Screens.WebView.Linux;
using HaishinKit.Mixer.Screens.WebView.MacOS;
#endif

namespace HaishinKit.Mixer.Screens;

/// <summary>Opens the platform browser supplied by the optional VisualSources assembly.</summary>
public static class WebViewScreenObjectExtensions
{
    extension(WebViewScreenObject)
    {
        /// <remarks>The legacy folder argument only applies to WebView2. All sessions here remain private.</remarks>
        public static WebViewScreenObject Open(string? url, string? css, int width, int height, string? userDataFolder = null)
            => OpenCore(new WebViewCaptureOptions { UserDataFolder = OperatingSystem.IsWindows() ? userDataFolder : null },
                url, css, width, height);

        /// <remarks>On Windows open on an STA UI thread. Keep the UI loop running during disposal.</remarks>
        public static WebViewScreenObject Open(WebViewCaptureOptions options, string? url, string? css, int width, int height)
        {
            ArgumentNullException.ThrowIfNull(options);
            options.Validate();
            return OpenCore(options, url, css, width, height);
        }
    }

    static WebViewScreenObject OpenCore(WebViewCaptureOptions options, string? url, string? css, int width, int height)
    {
#if WINDOWS
        var layer = new WebView2BrowserLayer(url?.Trim() ?? "", css ?? "",
            Math.Clamp(width, 32, WebView2BrowserLayer.MaxWidth),
            Math.Clamp(height > 0 ? height : 360, 32, WebView2BrowserLayer.MaxHeight));
        return new(WebView2BrowserSources.OpenConfigured(layer, options));
#else
        if (OperatingSystem.IsMacOS()) return new(new WebKitBrowserSource(url, css, width, height, options));
        if (OperatingSystem.IsLinux()) return new(new ChromiumSource(url, css, width, height, options));
        throw new PlatformNotSupportedException("WebView2 requires the net10.0-windows target.");
#endif
    }
}
