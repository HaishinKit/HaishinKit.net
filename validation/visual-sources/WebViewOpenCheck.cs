using HaishinKit.Mixer.Screens;
using HaishinKit.Mixer.Screens.WebView;
#if WINDOWS
using HaishinKit.Mixer.Screens.WebView.Windows;
#else
using HaishinKit.Mixer.Screens.WebView.Linux;
#endif

static class WebViewOpenCheck
{
    public static void Run()
    {
        const string local = "http://127.0.0.1:8012/";
        string url = local.PadRight(4096, 'a');
        string css = new(' ', 16384);
#if !TEST_All
        // Exercise valid inputs without starting a browser. Package tests use only the public API.
        foreach (var (width, height, expectedWidth, expectedHeight) in new[]
        {
            (-1, 0, 32, 360), (1, -1, 32, 360), (31, 1, 32, 32),
            (321, 123, 321, 123), (1281, 721, 1280, 720)
        })
        {
            if (!WebViewOpenSettings.TryCreate("  " + local + "\t", null, width, height, out var settings, out _) ||
                settings.Address.OriginalString != local || settings.Css != "" ||
                settings.Width != expectedWidth || settings.Height != expectedHeight)
                throw new IOException($"WebView normalization changed for {width}x{height}");
        }
        if (!WebViewOpenSettings.TryCreate(url, css, 64, 64, out var limit, out _) ||
            limit.Address.OriginalString != url || limit.Css != css)
            throw new IOException("Browser input at the URL or CSS limit was rejected or changed");
#endif
#if WINDOWS
        const string invalidUrl = "Enter an HTTPS URL or a loopback HTTP URL for local testing.";
        const string invalidCss = "Custom CSS is limited to 16,384 characters.";
        const string invalidSize = "Browser width must be 2–1280 and height must be 2–720.";
        var raw = new WebView2BrowserLayer(" " + local + " ", css, 2, 2);
        if (raw.Address.OriginalString != " " + local + " " || raw.Css != css)
            throw new IOException("The WebView2 layer constructor changed its URL or CSS");
        if (raw is not { Width: 2, Height: 2 } ||
            new WebView2BrowserLayer(local, "", 1280, 720) is not { Width: 1280, Height: 720 })
            throw new IOException("WebView2 layer dimensions were clamped");
        // Construct managed views without starting a controller. A retiring view must
        // neither clear the replacement's output nor read its frames after disposal.
        var frame = new ScreenFrame(new byte[6], 2, 2);
        raw.SetFrame(frame);
        raw.SetStatus("Prepared");
        using (var previous = new WebView2BrowserSources.View(raw))
        {
            if (!ReferenceEquals(previous.Latest, frame) || previous.Status != "Prepared")
                throw new IOException("WebView2 view lost the layer's initial output");
            using var current = new WebView2BrowserSources.View(raw);
            if (current.Latest != null || current.Status != "Waiting to Load")
                throw new IOException("Reopened WebView2 layer inherited an old capture");
            raw.SetFrame(frame);
            raw.SetStatus("Receiving");
            previous.Dispose();
            if (previous.Latest != null || previous.Status != "Inactive" ||
                !ReferenceEquals(current.Latest, frame) || current.Status != "Receiving" ||
                !ReferenceEquals(raw.GetFrame(0), frame) || raw.Status != "Receiving")
                throw new IOException("A previous WebView2 view interfered with a reused layer");
        }
        if (raw.GetFrame(0) != null || raw.Status != "Inactive")
            throw new IOException("WebView2 layer retained a disposed view's output");
        Reject(() => new WebView2BrowserLayer(" " + url, css + " ", 1, 1), invalidUrl);
        Reject(() => new WebView2BrowserLayer(url, css + " ", 1, 1), invalidCss);
        foreach (var (width, height) in new[] { (1, 2), (2, 1), (1281, 2), (2, 721) })
            Reject(() => new WebView2BrowserLayer(local, "", width, height), invalidSize);
        Reject(() => WebViewScreenObject.Open(null, null, 64, 64), invalidUrl);
        Reject(() => WebViewScreenObject.Open("file:///tmp/fixture", "", 64, 64), invalidUrl);
        Reject(() => WebViewScreenObject.Open(url + "a", null, 64, 64), invalidUrl);
        Reject(() => WebViewScreenObject.Open(local, css + " ", 64, 64), invalidCss);
        // The Open factory trims first and clamps the viewport before checking for an STA context.
        try
        {
            using var browser = WebViewScreenObject.Open(" " + url + " ", null, -1, 721);
            throw new IOException("WebView2 accepted opening without an STA UI context");
        }
        catch (InvalidOperationException) { }

        static void Reject(Action open, string message)
        {
            try { open(); throw new IOException("Invalid WebView2 settings were accepted"); }
            catch (ArgumentException error) when (error.Message == message) { }
        }
#else
        const string missing = "Enter a URL and reload.";
        const string invalid = "Check the browser URL and CSS.";
        (string? Url, string? Css, string Status)[] cases =
        [
            (null, null, missing), (" \t", css + " ", missing), ("file:///tmp/fixture", "", invalid),
            (" " + url, null, invalid), (url + "a", null, invalid), (local, css + " ", invalid)
        ];
        foreach (var (address, style, expected) in cases)
        {
            using var source = new ChromiumSource(address, style, 64, 64);
            if (source.Status != expected || !source.Completion.IsCompletedSuccessfully || source.Latest != null)
                throw new IOException("Invalid Chromium input started capture or changed status");
            source.Dispose();
            if (source.Status != expected) throw new IOException("Disposal lost the Chromium input error");
            if (OperatingSystem.IsMacOS() || OperatingSystem.IsLinux())
            {
                using var browser = WebViewScreenObject.Open(address, style, 64, 64);
                if (browser.Status != expected || !browser.Completion.IsCompletedSuccessfully || browser.Latest != null)
                    throw new IOException("Invalid browser input started capture or changed status");
            }
        }
#endif
        Console.WriteLine("PASS: WebView URL, CSS and startup validation");
    }
}
