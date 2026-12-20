using HaishinKit.Mixer.Screens.Lottie;
#if WINDOWS
using HaishinKit.Mixer.Screens.WebView.Windows;
#else
using HaishinKit.Mixer.Screens.WebView.Linux;
#endif
using HaishinKit.Mixer.Screens;
using HaishinKit.Mixer.Screens.Pag;

static void Require(bool value, string error) { if (!value) throw new IOException(error); }
string json = """
{"v":"5.7.4","w":64,"h":64,"ip":0,"op":60,"fr":30,"layers":[
{"ty":1,"ind":1,"sw":32,"sh":32,"sc":"#ff0000","ip":0,"op":60,"st":0,
"ks":{"o":{"a":0,"k":100},"r":{"a":0,"k":0},"p":{"a":0,"k":[16,16,0]},"a":{"a":0,"k":[0,0,0]},"s":{"a":0,"k":[100,100,100]}}}]}
""";
var folder=Path.Combine(Path.GetTempPath(),"haishinkit-visual-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(folder);
try
{
    var defaults = new WebViewCaptureOptions();
    Require(defaults is { CaptureIntervalMs: 200, PersistentProfileId: null, UserDataFolder: null }, "Browser defaults changed");
    defaults.Validate();
#if WINDOWS
    bool supportsFolder = OperatingSystem.IsWindows(), supportsProfile = supportsFolder;
#else
    bool supportsFolder = OperatingSystem.IsLinux(), supportsProfile = supportsFolder || OperatingSystem.IsMacOSVersionAtLeast(14);
#endif
    Require(WebViewCaptureOptions.SupportsUserDataFolder == supportsFolder &&
        WebViewCaptureOptions.SupportsPersistentProfiles == supportsProfile, "Browser capabilities do not match the target");
    foreach (var invalidOptions in new[] { defaults with { CaptureIntervalMs = 15 },
        defaults with { CaptureIntervalMs = 10001 }, defaults with { PersistentProfileId = Guid.Empty } })
    {
        try { using var invalid = WebViewScreenObject.Open(invalidOptions, "", "", 64, 64); throw new IOException("Invalid capture options accepted"); }
        catch (ArgumentException) { }
    }
    var profileOptions = defaults with { CaptureIntervalMs = 16, PersistentProfileId = Guid.NewGuid() };
    if (WebViewCaptureOptions.SupportsPersistentProfiles) profileOptions.Validate();
    var customBrowser = profileOptions with { UserDataFolder = folder, CaptureIntervalMs = 10000 };
    if (WebViewCaptureOptions.SupportsUserDataFolder) customBrowser.Validate();
    else
    {
        try { customBrowser.Validate(); throw new IOException("Unsupported user data folder accepted"); }
        catch (PlatformNotSupportedException) { }
    }
    if (OperatingSystem.IsLinux())
    {
        try { (defaults with { UserDataFolder = folder }).Validate(); throw new IOException("Private Chromium storage was made persistent"); }
        catch (ArgumentException) { }
    }
    Console.WriteLine("PASS: browser interval bounds, isolated defaults and profile capabilities");
    Require(typeof(PagDecoder).Assembly == typeof(PagScreenObject).Assembly,
        "PAG preview and scene playback must both be available in the core SDK");
    // Invalid input must be rejected even on hosts without libpag.
    var badPag = Path.Combine(folder, "invalid.pag");
    File.WriteAllText(badPag, "invalid");
    try { using var invalid = new PagDecoder(badPag); throw new IOException("Invalid PAG header accepted"); }
    catch (InvalidDataException) { }
    try { using var invalid = PagScreenObject.Load(badPag, double.NaN); throw new IOException("Invalid output rate accepted"); }
    catch (ArgumentOutOfRangeException) { }

    var title = TextScreenObject.Render("Title\nLine", 128, 96, 24, 0x80FFFFFF);
    var alpha = title.Frame.Alpha.ToArray();
    Require(title.Value == "Title\nLine" && title.FontSize == 24 && title.Color == 0x80FFFFFF &&
        alpha.Length == 128 * 96 && alpha.Min() == 0 && alpha.Max() is > 100 and <= 128 &&
        alpha.Skip(32 * 128).Any(a => a != 0), "Text layout or ARGB alpha changed");
    var wrapped = TextScreenObject.Render("WWWWWWWWWW", 48, 96, 24);
    Require(wrapped.Frame.Alpha.Span[(48*40)..].ContainsAnyExcept((byte)0), "Text did not wrap");
    // Check the built-in path on hosts that have Japanese fonts, including mixed Latin and CJK.
    using var japanese = SkiaSharp.SKFontManager.Default.MatchCharacter('配');
    using var japaneseFont = new SkiaSharp.SKFont(japanese, 32);
    if (japanese != null && japaneseFont.ContainsGlyph('信'))
    {
        var left = TextScreenObject.Render("Live 配", 240, 64);
        var right = TextScreenObject.Render("Live 信", 240, 64);
        Require(!left.Frame.Alpha.Span.SequenceEqual(right.Frame.Alpha.Span),
            "Default text renderer used the same missing glyph for distinct Japanese characters");
        Console.WriteLine("PASS: mixed Latin and Japanese glyphs in the default renderer");
    }
    int renders = 0;
    var custom = new TextScreenObject(new ScreenText("タイトル"), text =>
    {
        renders++;
        Require(text.FontSize == 32 && text.Color == 0xFFFFFFFF, "Kotlin text defaults changed");
        return title.Frame;
    });
    var imagePath = Path.Combine(folder, "still.png");
    using (var bitmap = new SkiaSharp.SKBitmap(7, 5))
    {
        bitmap.Erase(SkiaSharp.SKColors.Transparent);
        bitmap.SetPixel(1, 1, new SkiaSharp.SKColor(255, 0, 0, 128));
        using var png = bitmap.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
        File.WriteAllBytes(imagePath, png.ToArray());
    }
    var still = ImageScreenObject.Load(imagePath);
    var cached = ImageScreenObject.Decode(ImageScreenObject.NormalizePng(imagePath));
    File.Delete(imagePath);
    Require(still.Width == 8 && still.Height == 6 && still.Frame.Alpha.Span[9] == 128 &&
        still.Frame.Alpha.Span[^1] == 0 && cached.Width == 6 && cached.Height == 4, "Image padding or alpha changed");
    var overlay = new Screen([
        custom.CreateScreenObject(Guid.NewGuid(), "Title", new ScreenPlacement(2, 4, 128, 96), 2),
        still.CreateScreenObject(Guid.NewGuid(), "Logo", new ScreenPlacement(0, 0, 64, 64, Fit: true), 1)
    ]);
    Require(overlay.VideoAt(0) is [{ Y: 8, DrawWidth: 64, DrawHeight: 48 }, { X: 2, Y: 4 }] &&
        overlay.VideoAt(1).Length == 2 && overlay.AudioAt(0, 128).IsEmpty && renders == 1 &&
        ReferenceEquals(still.GetFrame(1), still.GetFrame(2)), "Still layer placement, cache or audio changed");
    try { ImageScreenObject.Decode([1, 2, 3]); throw new IOException("Invalid image accepted"); }
    catch (InvalidDataException) { }
    Console.WriteLine("PASS: text layout, custom rendering, PNG decoding, alpha, placement and frame reuse");

    using (var bitmap = new SkiaSharp.SKBitmap(32, 32))
    {
        bitmap.Erase(new SkiaSharp.SKColor(255, 0, 0, 128));
        using var png = bitmap.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
        var embedded = json.Replace("\"layers\":[", "\"assets\":[{\"id\":\"img\",\"w\":32,\"h\":32,\"e\":1,\"p\":\"data:image/png;base64," +
            Convert.ToBase64String(png.ToArray()) + "\"}],\"layers\":[")
            .Replace("\"ty\":1,\"ind\":1,\"sw\":32,\"sh\":32,\"sc\":\"#ff0000\"", "\"ty\":2,\"ind\":1,\"refId\":\"img\"");
        foreach (string imageJson in new[] { embedded, embedded.Replace("image/", @"image\/") })
        {
            await using var animation = LottieScreenObject.Open(LottieAsset.Parse(imageJson));
            for (int i = 0; i < 250 && animation.Latest == null && !animation.Completion.IsCompleted; i++)
                await Task.Delay(20);
            var frame = animation.Latest ?? throw new IOException(animation.Status);
            int center = 32 * 64 + 32, uv = 64 * 64 + 16 * 64 + 32;
            Require(frame.Alpha.Span[0] == 0 && frame.Alpha.Span[center] == 128 &&
                frame.Pixels.Span[uv] < 110 && frame.Pixels.Span[uv + 1] > 220,
                "Embedded Lottie PNG lost its red pixels or alpha");
        }
        Console.WriteLine("PASS: embedded Lottie image color and transparency");
    }

    var asset=LottieAsset.Parse(json);
    Require(asset.Width==64 && asset.Height==64,"Lottie viewport changed");
    var narrow=LottieAsset.Parse(json.Replace("\"w\":64,\"h\":64","\"w\":3,\"h\":5"));
    var fit=narrow.Fit(new ScreenPlacement(0,0,100,100),true);
    Require(fit.Width==60 && fit.Height==100 && fit.X==20,"Rounded viewport changed composition aspect ratio");
    foreach (var (w, h) in new[] { (3, 5), (5, 3) })
    {
        var solid = LottieAsset.Parse(json.Replace("\"w\":64,\"h\":64", $"\"w\":{w},\"h\":{h}")
            .Replace("\"sw\":32,\"sh\":32", $"\"sw\":{w},\"sh\":{h}").Replace("[16,16,0]", "[0,0,0]"));
        await using var animation = LottieScreenObject.Open(solid);
        for (int i = 0; i < 250 && animation.Latest == null && !animation.Completion.IsCompleted; i++)
            await Task.Delay(20);
        var frame = animation.Latest ?? throw new IOException(animation.Status);
        Require(frame.Alpha.IsEmpty || !frame.Alpha.Span.ContainsAnyExcept((byte)255),
            $"Skottie added letterboxing to {w}x{h} before scene fitting");
        var item = animation.CreateScreenObject(Guid.NewGuid(), "Solid", new ScreenPlacement(0, 0, 100, 100, Fit: true));
        Require(item.Placement == new ScreenPlacement(50 - 10 * w, 50 - 10 * h, 20 * w, 20 * h),
            "Lottie did not preserve the original composition dimensions");
        var cover = animation.CreateScreenObject(Guid.NewGuid(), "Cover", ScreenPlacement.AspectFill(0, 0, 100, 100));
        var crop = new Screen([cover]).VideoAt(0)[0];
        var canvas = new byte[100 * 100 * 3 / 2];
        new HaishinKit.Mixer.Video.Nv12Compositor().Compose(100, 100,
            new Screen([cover with { CornerRadius = 20 }]).VideoAt(0), canvas);
        Require(canvas[0] == 16 && canvas[50] > 16, "Lottie lost the rounded aspect-fill viewport");
        Require(w < h ? crop is { X: 0, Y: -34, DrawWidth: 100, DrawHeight: 168 }
                      : crop is { X: -34, Y: 0, DrawWidth: 168, DrawHeight: 100 },
            "Lottie aspect-fill must crop using the composition ratio");
        var stretch = animation.CreateScreenObject(Guid.NewGuid(), "Stretch", new ScreenPlacement(0, 0, 100, 100));
        Require(new Screen([stretch]).VideoAt(0)[0] is { X: 0, Y: 0, DrawWidth: 100, DrawHeight: 100 },
            "Lottie changed explicit stretch bounds");
    }
    bool rejected=false;
    try { LottieAsset.Parse(json.Replace("\"layers\":[","\"assets\":[{\"p\":\"remote.png\",\"e\":0}],\"layers\":[")); } catch(InvalidDataException) { rejected=true; }
    Require(rejected,"External Lottie resource accepted");
    var path=Path.Combine(folder,"animation.json");File.WriteAllText(path,json);
    // All targets must render on a worker without a UI thread, browser or profile folder.
    var profile = Path.Combine(folder, "unused-profile");
    using var source = LottieScreenObject.Open(LottieAsset.Load(path), userDataFolder: profile);
    var sceneLayer = source.CreateScreenObject(Guid.NewGuid(), "Lottie", new ScreenPlacement(4, 6, 128, 64, Fit: true), 3);
    var scene = new Screen([sceneLayer]);
    Require(sceneLayer.Placement == new ScreenPlacement(36, 6, 64, 64) && sceneLayer.ZIndex == 3 &&
        scene.AudioAt(0, 128).IsEmpty, "Lottie placement or audio changed");
    try
    {
        for(int i=0;i<250 && source.Latest==null && !source.Completion.IsCompleted;i++) await Task.Delay(20);
        var frame=source.Latest ?? throw new IOException(source.Status);
        Require(frame.Width==64 && frame.Height==64 && !frame.Alpha.IsEmpty && frame.Alpha.Span[0]==0 && frame.Alpha.Span[32*64+32]>250,"Skottie alpha changed");
        Require(scene.VideoAt(0).Length == 1, "Lottie frame missing from scene");
        var saved=frame.Pixels.ToArray();
        for(int i=0;i<100 && ReferenceEquals(frame,source.Latest);i++) await Task.Delay(20);
        Require(!ReferenceEquals(frame,source.Latest) && frame.Pixels.Span.SequenceEqual(saved),"Skottie stopped or mutated an owned frame");
    }
    finally { await source.DisposeAsync(); }
    Require(scene.VideoAt(1).IsEmpty && source.Latest==null && source.Completion.IsCompleted,"Skottie worker retained after stop");
    Require(!Directory.Exists(profile), "Lottie opened a browser profile");
    var moving = LottieAsset.Parse(json.Replace("\"p\":{\"a\":0,\"k\":[16,16,0]}", """
        "p":{"a":1,"k":[{"t":0,"s":[0,16,0],"h":1},{"t":15,"s":[32,16,0],"h":1},
        {"t":30,"s":[0,16,0],"h":1},{"t":45,"s":[32,16,0],"h":1},{"t":60,"s":[0,16,0]}]}
        """));
    await using (var animation = LottieScreenObject.Open(moving))
    {
        bool left = false, right = false;
        for (int i = 0; i < 150 && !(left && right); i++)
        {
            await Task.Delay(20);
            if (animation.Latest is not { } frame) continue;
            left |= frame.Alpha.Span[32 * 64 + 16] == 255 && frame.Alpha.Span[32 * 64 + 48] == 0;
            right |= frame.Alpha.Span[32 * 64 + 16] == 0 && frame.Alpha.Span[32 * 64 + 48] == 255;
        }
        Require(left && right, "The Lottie timeline did not advance between keyframes");
    }
#if !WINDOWS
    var local=new Uri("http://127.0.0.1:8012/");var remote=new Uri("https://source.example/");
    Require(ChromiumSource.Allowed(local,local) && ChromiumSource.Allowed(remote,remote) && !ChromiumSource.Allowed(local,remote) && !ChromiumSource.Allowed(remote,local) && !ChromiumSource.Allowed(new Uri("http://127.0.0.1:8013/"),local) && !ChromiumSource.Allowed(new Uri("file:///tmp/fixture"),remote),"Chromium origin policy changed");
    if (OperatingSystem.IsMacOS() || OperatingSystem.IsLinux())
    {
        await using var browser = WebViewScreenObject.Open("file:///tmp/fixture", "", 64, 64);
        Require(browser.Completion.IsCompleted && browser.Latest == null, "Invalid URL started a browser");
    }
    await using(var invalid=new ChromiumSource("file:///tmp/fixture","",64,64)) Require(invalid.Completion.IsCompleted && invalid.Latest==null,"Rejected source started browser");
#else
    var local=new Uri("http://127.0.0.1:8012/");var remote=new Uri("https://source.example/");
    Require(WebView2BrowserLayer.IsAllowed(local,local) && !WebView2BrowserLayer.IsAllowed(local,remote) && !WebView2BrowserLayer.IsAllowed(new Uri("http://127.0.0.1:8013/"),local),"WebView2 origin policy changed");
    var localAsset=new WebView2BrowserLayer(asset);
    bool ownerRejected=false;
    try { WebView2BrowserSources.Open(localAsset); } catch(InvalidOperationException) { ownerRejected=true; }
    Require(ownerRejected,"Explicit WebView2 Lottie accepted opening without an STA UI context");
    ownerRejected=false;
    try { WebViewScreenObject.Open(local.AbsoluteUri, "", 64, 64); } catch(InvalidOperationException) { ownerRejected=true; }
    Require(ownerRejected,"WebView2 accepted opening without an STA UI context");
    Require(localAsset.Lottie!=null && localAsset.Width>=32 && localAsset.Height>=32,"WebView2 Lottie viewport changed");
    foreach(var name in new[]{"LottiePlayer.html","LottiePlayer.js","lottie_light.min.js"}) Require(typeof(WebView2BrowserSources).Assembly.GetManifestResourceStream(name)!=null,"Missing isolated Lottie player resource: "+name);
#endif
    Console.WriteLine("PASS: standalone SDK Lottie bounds/resource rejection, original aspect fit, Skottie motion/alpha/frame ownership/teardown and browser URL policy; no browser launched");
    if(args.Length>0)
    {
        var pagPath = Path.Combine(args[0], "SampleAlpha.pag");
        using var pag = new PagDecoder(pagPath, Path.Combine(folder, "PAG"));
        var first=pag.Next(0) ?? throw new IOException("No PAG frame");bool advanced=false;
        Require(first.Width <= 640 && first.Height <= 640 && pag.Next(0) == null, "PAG preview limit or duplicate suppression changed");
        for(int i=1;i<=24;i++) if(pag.Next(i/12d) is {} frame && !frame.Pixels.Span.SequenceEqual(first.Pixels.Span) && !frame.Alpha.IsEmpty && frame.Alpha.Span.ContainsAnyExcept((byte)255)) { advanced=true;break; }
        Require(advanced,"PAG alpha/motion changed");
        using var animation = PagScreenObject.Load(pagPath, 30);
        var layer = animation.CreateScreenObject(Guid.NewGuid(), "PAG", new ScreenPlacement(4, 6, 320, 180), 2);
        var screen = new Screen([layer]);
        var original = animation.GetFrame(0) ?? throw new IOException("No full-size PAG frame");
        Require(original.Width == animation.Width + (animation.Width & 1) &&
            original.Height == animation.Height + (animation.Height & 1) &&
            ReferenceEquals(original, animation.GetFrame(0)), "PAG dimensions or frame cache changed");
        var video = screen.VideoAt(0)[0];
        Require(video.X == 4 && video.Y == 6 && video.DrawWidth == 320 && video.DrawHeight == 180 &&
            video.Pixels.Equals(original.Pixels) && video.Alpha.Equals(original.Alpha), "PAG screen placement or frame changed");
        var savedPixels = original.Pixels.ToArray();
        Require(Enumerable.Range(1, 24).Any(i => animation.GetFrame(i * 3) is { } frame &&
            !frame.Pixels.Span.SequenceEqual(savedPixels) && frame.Alpha.Span.ContainsAnyExcept((byte)255)),
            "No full-size PAG motion or transparency");
        Require(original.Pixels.Span.SequenceEqual(savedPixels), "PAG modified an earlier frame");
        animation.Dispose();
        Require(animation.GetFrame(0) == null && screen.VideoAt(0).IsEmpty, "Disposed PAG layer still produced frames");

        var data = File.ReadAllBytes(pagPath);
        using var bounded = PagFrameSource.Open(data, 12, 4096, 128);
        var small = bounded.GetFrame(0);
        Require(small.Width <= 128 && small.Height <= 128, "PAG decode limit ignored");
        try { bounded.GetFrame(bounded.FrameCount); throw new IOException("Out-of-range frame accepted"); }
        catch (ArgumentOutOfRangeException) { }
        try { using var oversized = PagFrameSource.Open(data, 12, 1, 128); throw new IOException("Oversized PAG accepted"); }
        catch (InvalidDataException) { }
        Require(pag.Next(0) != null, "Disposing the screen object closed the preview decoder");
        pag.Dispose(); bool disposedRejected=false;
        try { pag.Next(0); } catch(ObjectDisposedException) { disposedRejected=true; }
        Require(disposedRejected,"PAG accepted reads after disposal");
        Console.WriteLine("PASS: SDK PAG screen placement, alpha/motion, caching, preview bounds and independent teardown");
    }
}
finally { Directory.Delete(folder,true); }
