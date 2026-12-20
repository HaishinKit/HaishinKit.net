using HaishinKit.Mixer.Screens;
using HaishinKit.Mixer.Screens.WebView.MacOS;
var local = new Uri("http://127.0.0.1:8012/overlay");
var remote = new Uri("https://overlay.example/");
bool Allowed(string value, Uri origin) => WebKitBrowserSource.IsNavigationAllowed(new Uri(value, UriKind.RelativeOrAbsolute), origin);
if (!Allowed(local.AbsoluteUri, local) || !Allowed(remote.AbsoluteUri, remote) ||
    Allowed("http://127.0.0.1:8013/", local) || Allowed("https://127.0.0.1:8012/", local) ||
    Allowed("http://localhost:8012/", local) || Allowed(remote.AbsoluteUri, local) || Allowed(local.AbsoluteUri, remote) ||
    Allowed("file:///tmp/fixture", remote) || Allowed("http://overlay.example/", remote) ||
    Allowed("https://user@overlay.example/", remote) || Allowed("relative", remote)) throw new IOException("WebKit source origin policy changed");
if (OperatingSystem.IsMacOS())
{
    foreach (var value in new[] { "", "file:///tmp/fixture", "http://overlay.example/" })
    {
        var source = new WebViewScreenObject(new WebKitBrowserSource(value, "", 64, 64));
        if (!source.Completion.IsCompleted || source.Latest != null) throw new IOException("Invalid source started capture");
        source.Dispose(); source.Dispose(); await source.DisposeAsync();
    }
}
else
{
    try { using var source = new WebKitBrowserSource(remote.AbsoluteUri, "", 64, 64); throw new IOException("WebKit started on unsupported OS"); }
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
