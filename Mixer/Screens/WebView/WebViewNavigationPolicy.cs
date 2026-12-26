namespace HaishinKit.Mixer.Screens.WebView;

internal static class WebViewNavigationPolicy
{
    internal static bool IsAllowed(Uri target, Uri origin)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(origin);
        if (!target.IsAbsoluteUri || !origin.IsAbsoluteUri ||
            target.UserInfo.Length != 0 || origin.UserInfo.Length != 0)
            return false;

        if (!origin.IsLoopback)
            return origin.Scheme == "https" && target.Scheme == "https" && !target.IsLoopback;

        return origin.Scheme is "http" or "https" && target.IsLoopback &&
            target.Scheme == origin.Scheme && target.Host == origin.Host && target.Port == origin.Port;
    }
}
