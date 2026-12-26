using HaishinKit.Mixer.Screens;
using HaishinKit.Mixer.Screens.WebView.MacOS;

WebViewNavigationCheck.Run(WebKitBrowserSource.IsNavigationAllowed);
WebViewLifetimeCheck.Run();
if (OperatingSystem.IsMacOS())
{
    foreach (var value in new[] { "", "file:///tmp/fixture", "http://overlay.example/" })
    {
        var webKit = new WebKitBrowserSource(value, "", 64, 64);
        var error = webKit.Status;
        var source = new WebViewScreenObject(webKit);
        if (!source.Completion.IsCompleted || source.Latest != null) throw new IOException("Invalid source started capture");
        source.Dispose(); source.Dispose(); await source.DisposeAsync();
        if (webKit.Status != error || source.Status != "Inactive")
            throw new IOException("WebKit disposal changed the input error or wrapper status");
    }
}
else
{
    try { using var source = new WebKitBrowserSource("https://overlay.example/", "", 64, 64); throw new IOException("WebKit started on unsupported OS"); }
    catch (PlatformNotSupportedException) { }
}
Console.WriteLine("PASS: SDK WebKit origin policy, rejected source completion and repeated asynchronous disposal");

var renderer = new TestRenderer();
var browser = new WebViewScreenObject(renderer);
var placement = new ScreenPlacement(2, 4, 64, 32);
var layer = browser.CreateScreenObject(Guid.NewGuid(), "Browser", placement, 7);
var scene = new Screen([layer]);
if (!scene.VideoAt(0).IsEmpty || !scene.AudioAt(0, 128).IsEmpty || layer.ZIndex != 7)
    throw new IOException("Browser rendered before its first frame or supplied audio");
renderer.Latest = new ScreenFrame(new byte[6], 2, 2);
if (scene.VideoAt(1) is not [{ X: 2, Y: 4, DrawWidth: 64, DrawHeight: 32 }] ||
    !ReferenceEquals(browser.GetFrame(2), renderer.Latest) || browser.Status != renderer.Status)
    throw new IOException("Browser placement or latest frame changed");
browser.Dispose();
var shutdown = browser.DisposeAsync();
if (shutdown.IsCompleted || !scene.VideoAt(3).IsEmpty || renderer.Stops != 1)
    throw new IOException("Browser retained a frame or completed before renderer shutdown");
renderer.Stopped.SetResult();
await shutdown;
Console.WriteLine("PASS: WebViewScreenObject video-only placement, latest frame and asynchronous shutdown");

sealed class TestRenderer : IScreenRenderer
{
    public ScreenFrame? Latest { get; set; }
    public string Status => "Receiving";
    public int Stops { get; private set; }
    public TaskCompletionSource Stopped { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public Task Completion => Stopped.Task;
    public void Dispose() => Stops++;
    public async ValueTask DisposeAsync() { Dispose(); await Completion; }
}
