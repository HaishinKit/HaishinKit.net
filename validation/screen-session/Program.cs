using System.Reflection;
using HaishinKit.Mixer.Devices;
using HaishinKit.Mixer.Screens;
using HaishinKit.Mixer.Video;

#if WINDOWS
if (args is ["--fixture", var title]) { WindowFixture.Show(title); return; }
if (args is ["--window-low-fps"]) { await WindowFixture.RunAsync(1); return; }
if (args is ["--window"]) { await WindowFixture.RunAsync(); return; }
#endif

var choices = new[]
{
    ("win:desktop", ScreenTargetKind.Desktop), ("x11", ScreenTargetKind.Desktop),
    ("win:display:1", ScreenTargetKind.Display), ("x11:display:DP-1", ScreenTargetKind.Display),
    ("mac-screen:desktop", ScreenTargetKind.Desktop), ("mac-screen:display:2", ScreenTargetKind.Display), ("window:abc", ScreenTargetKind.Window),
    ("mac-screen:window:3", ScreenTargetKind.Window), ("portal", ScreenTargetKind.Picker),
    ("portal:multiple", ScreenTargetKind.MultipleDisplayPicker), ("other", ScreenTargetKind.None)
};
foreach (var (id, kind) in choices)
{
    var screen = new MediaDevice(id, id, MediaDeviceKind.Screen);
    if (screen.ScreenTarget != kind || (screen with { Kind = MediaDeviceKind.Camera }).ScreenTarget != ScreenTargetKind.None)
        throw new Exception($"Incorrect target type for {id}.");
}
if (MediaDevices.GetScreenTargets([]) != ScreenTargetKind.None ||
    MediaDevices.GetScreenTargets([new("x11", "", MediaDeviceKind.Screen), new("x11:display:DP-1", "", MediaDeviceKind.Screen),
        new("window:abc", "", MediaDeviceKind.Camera)]) != (ScreenTargetKind.Desktop | ScreenTargetKind.Display))
    throw new Exception("Screen capabilities must reflect just the current snapshot.");

foreach (int limit in new[] { 0, 1, 3, 8194 })
{
    try { await using var bad = MediaDeviceSession.ScreenAtSourceSize(_ => {}, 30, limit); }
    catch (ArgumentOutOfRangeException) { continue; }
    throw new Exception("Invalid source size limit accepted.");
}
var fit = typeof(MediaDeviceSession).GetMethod("FitScreen", BindingFlags.Static | BindingFlags.NonPublic)!
    .CreateDelegate<Func<ScreenFrame, int, ScreenFrame>>();
foreach (var (w, h, limit, outW, outH) in new[]
{
    (8192, 8, 8192, 8192, 8), (8194, 8, 8192, 8192, 8), (16, 16384, 8192, 8, 8192),
    (640, 360, 8192, 640, 360), (640, 360, 320, 320, 180), (2048, 2, 128, 128, 2)
})
{
    var data = new byte[w * h * 3 / 2];
    data.AsSpan(0, w * h).Fill(100);
    data.AsSpan(w * h).Fill(128);
    var frame = new ScreenFrame(data, w, h) { Format = VideoLayerFormat.Nv12SrgbBt601 };
    var result = fit(frame, limit);
    if (result.Width != outW || result.Height != outH || result.Format != frame.Format ||
        ReferenceEquals(frame, result) != (w == outW && h == outH) ||
        result.Pixels.Span[..(outW * outH)].IndexOfAnyExcept((byte)100) >= 0 ||
        result.Pixels.Span[(outW * outH)..].IndexOfAnyExcept((byte)128) >= 0)
        throw new Exception("Screen fit did not preserve bounds, pixels or format.");
}

var merge = typeof(MediaDevices).GetMethod("MergeScreenChoices", BindingFlags.NonPublic | BindingFlags.Static)!
    .CreateDelegate<Func<IReadOnlyList<MediaDevice>, MediaDevice[], IReadOnlyList<MediaDevice>?, IReadOnlyList<MediaDevice>?, ScreenRefreshResult>>();
var desktop = new MediaDevice("x11", "Desktop", MediaDeviceKind.Screen);
var display = new MediaDevice("x11:display:DP-1", "Display", MediaDeviceKind.Screen);
var window = new MediaDevice("window:id", "Window", MediaDeviceKind.Screen);
MediaDevice[] prior = [desktop, display, window];
foreach (var failed in new[] { ScreenTargetKind.None, ScreenTargetKind.Display, ScreenTargetKind.Window,
    ScreenTargetKind.Display | ScreenTargetKind.Window })
{
    var result = merge([desktop], prior, failed.HasFlag(ScreenTargetKind.Display) ? null : [],
        failed.HasFlag(ScreenTargetKind.Window) ? null : []);
    if (result.FailedTargets != failed || result.Screens == null ||
        !result.Screens.SequenceEqual(prior.Where(d => d == desktop || failed.HasFlag(d.ScreenTarget)), ReferenceEqualityComparer.Instance))
        throw new Exception("Failed optional scans must retain only their own previous choices.");
}
var screens = await MediaDevices.ListScreensAsync();
var refreshed = await MediaDevices.RefreshScreensAsync(screens);
if (refreshed.Screens == null || refreshed.Screens.Any(d => d.Kind != MediaDeviceKind.Screen))
    throw new Exception("Screen refresh failed.");
bool macScreen = OperatingSystem.IsMacOS() && (args is ["--display"] or ["--desktop"]);
if (macScreen &&
    MediaDevices.TryRefreshScreens()?.Any(d => d.ScreenTarget == ScreenTargetKind.Display) != true)
    throw new Exception("Could not refresh the macOS display list.");
if (screens.Any(d => d.Kind != MediaDeviceKind.Screen || d.ScreenTarget == ScreenTargetKind.None || string.IsNullOrWhiteSpace(d.Name)) ||
    screens.DistinctBy(d => d.Id).Count() != screens.Count) throw new Exception("Invalid screen list.");
#if WINDOWS
if (screens.Count > 0 && !screens.Any(d => d.Id == "win:desktop")) throw new Exception("Missing desktop.");
#endif
foreach (var (w,h,fps) in new[] { (0,360,30), (640,359,30), (640,360,0), (8194,360,30), (640,8194,30) })
{
    try { await using var bad = MediaDeviceSession.Screen(_ => {}, w,h,fps); }
    catch (ArgumentOutOfRangeException) { continue; }
    throw new Exception("Invalid configuration accepted.");
}
foreach (bool sourceSize in new[] { true, false })
{
    try
    {
        await using var bad = sourceSize ? MediaDeviceSession.ScreenAtSourceSize(_ => {}, 0)
            : MediaDeviceSession.Screen(_ => {}, 0);
    }
    catch (ArgumentOutOfRangeException) { continue; }
    throw new Exception("Invalid screen frame rate accepted.");
}
var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
await using var session = MediaDeviceSession.Screen(frame =>
{
    var expected = macScreen
        ? VideoLayerFormat.Nv12Bt601 : VideoLayerFormat.Nv12SrgbBt601;
    if (frame.Width != 320 || frame.Height != 180 ||
        frame.Format != expected || frame.Pixels.Length != frame.Width * frame.Height * 3 / 2)
        throw new Exception("Invalid NV12 frame.");
    ready.TrySetResult();
}, 320, 180, 15);
var stale = new MediaDevice("window:expired", "Expired", MediaDeviceKind.Screen);
await Expect<ArgumentException>(session.SwitchAsync(stale with { Kind = MediaDeviceKind.Camera }));
await session.SwitchAsync(stale);
await Expect<ArgumentException>(session.Completion);
await Task.WhenAll(session.SwitchAsync(null), session.SwitchAsync(null));
if (args is ["--desktop"] or ["--display"])
{
    var kind = args[0] == "--display" ? ScreenTargetKind.Display : ScreenTargetKind.Desktop;
    var selected = screens.First(d => d.ScreenTarget == kind);
    await session.SwitchAsync(selected);
    await await Task.WhenAny(ready.Task, session.Completion).WaitAsync(TimeSpan.FromSeconds(5));
    if (!ready.Task.IsCompletedSuccessfully) throw new Exception("No frame.");
    await session.SwitchAsync(null);
    if (OperatingSystem.IsMacOS() && kind == ScreenTargetKind.Desktop)
    {
        var sourceReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var source = MediaDeviceSession.ScreenAtSourceSize(frame =>
        {
            if (frame.Width is < 2 or > 8192 || frame.Height is < 2 or > 8192 ||
                frame.Pixels.Length != frame.Width * frame.Height * 3 / 2 || frame.Format != VideoLayerFormat.Nv12Bt601)
                throw new Exception("Invalid source-sized desktop frame.");
            Console.WriteLine($"macOS desktop {frame.Width}x{frame.Height}, {screens.Count(d => d.ScreenTarget == ScreenTargetKind.Display)} display(s).");
            sourceReady.TrySetResult();
        }, 15);
        await source.SwitchAsync(selected);
        await await Task.WhenAny(sourceReady.Task, source.Completion).WaitAsync(TimeSpan.FromSeconds(10));
        if (!sourceReady.Task.IsCompletedSuccessfully) throw new Exception("No source-sized desktop frame.");
    }
    if (kind == ScreenTargetKind.Display && (OperatingSystem.IsWindows() || OperatingSystem.IsLinux()))
    {
        // A missing monitor must never silently switch to the whole desktop.
        await session.SwitchAsync(selected with { Id = selected.Id + Guid.NewGuid().ToString("N") });
        await Expect<IOException>(session.Completion);
    }
    Console.WriteLine($"{kind} frame received.");
}
await session.DisposeAsync();
await session.DisposeAsync();
await Expect<ObjectDisposedException>(session.SwitchAsync(null));
Console.WriteLine("Screen enumeration, options, stale targets, stop and disposal passed.");

static async Task Expect<T>(Task task) where T : Exception
{
    try { await task.WaitAsync(TimeSpan.FromSeconds(5)); }
    catch (T) { return; }
    throw new Exception($"Expected {typeof(T).Name}");
}
