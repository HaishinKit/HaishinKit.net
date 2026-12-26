using System.Diagnostics.CodeAnalysis;

namespace HaishinKit.Mixer.Screens.WebView;

internal readonly record struct WebViewOpenSettings(Uri Address, string Css, int Width, int Height)
{
    internal const int MaxWidth = 1280;
    internal const int MaxHeight = 720;
    internal const int MaxCssLength = 16384;

    internal static (int Width, int Height) Viewport(int width, int height) =>
        (Math.Clamp(width, 32, MaxWidth), Math.Clamp(height > 0 ? height : 360, 32, MaxHeight));

    // Chromium and WebKit count surrounding whitespace. WebView2's Open trims before
    // calling the public layer constructor, which validates the supplied string as-is.
    internal static Uri? ParseAddress(string url, bool trim) =>
        url.Length <= 4096 && Uri.TryCreate(trim ? url.Trim() : url, UriKind.Absolute, out var address) &&
        WebViewNavigationPolicy.IsAllowed(address, address) ? address : null;

    internal static bool TryCreate(string? url, string? css, int width, int height,
        out WebViewOpenSettings settings, [NotNullWhen(false)] out string? error)
    {
        settings = default;
        if (string.IsNullOrWhiteSpace(url))
        {
            error = "Enter a URL and reload.";
            return false;
        }
        if (css?.Length > MaxCssLength || ParseAddress(url, trim: true) is not { } address)
        {
            error = "Check the browser URL and CSS.";
            return false;
        }
        var size = Viewport(width, height);
        settings = new(address, css ?? "", size.Width, size.Height);
        error = null;
        return true;
    }
}
