using HaishinKit.Mixer.Devices;
using HaishinKit.Mixer.Screens;
using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;

static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
static void ExpectUnselected(VideoInputPool pool, MediaDevice device)
{
    try { pool.TryRead(device, out _, out _); }
    catch (ArgumentException) { return; }
    throw new Exception("Unselected input accepted.");
}
static ScreenFrame WaitForFrame(VideoInputPool pool, MediaDevice device)
{
    ScreenFrame? frame = null;
    Check(SpinWait.SpinUntil(() => pool.TryRead(device, out frame, out _) && frame != null, 2000), "pooled frame missing");
    return frame!;
}
static void ExpectDisconnect(VideoInputPool pool, MediaDevice device)
{
    // The worker can fail during the first read. Only the first failure carries the error.
    Exception? error = null;
    Check(SpinWait.SpinUntil(() => !pool.TryRead(device, out _, out error), 2000) && error is IOException,
        "missing disconnect error");
}
var opened = new ConcurrentDictionary<string,int>();
var closed = new ConcurrentDictionary<string,int>();
var lastOpened = new ConcurrentDictionary<string, MediaDevice>();
MediaDevice? disconnectedWindow = null;
bool offline = true;
int active = 0, peak = 0;
VideoInputTrack Create() => new(2, 2, 30, (kind, receive) => MediaDeviceSession.Video(kind, receive, (device, callback, token) =>
{
    lastOpened[device.Id] = device;
    opened.AddOrUpdate(device.Id, 1, (_, x) => x+1);
    var count = Interlocked.Increment(ref active); peak = Math.Max(peak, count);
    try
    {
        if ((device.Id == "bad" && offline) || ReferenceEquals(device, disconnectedWindow))
            throw new IOException("synthetic disconnect");
        callback(new ScreenFrame(new byte[6], 2, 2));
        token.WaitHandle.WaitOne();
    }
    finally { Interlocked.Decrement(ref active); closed.AddOrUpdate(device.Id, 1, (_,x) => x+1); }
}));
var a = new MediaDevice("a", "A", MediaDeviceKind.Camera);
var renamed = a with { Name = "Renamed" };
var otherCase = a with { Id = "A" };
var sameIdScreen = a with { Kind = MediaDeviceKind.Screen };
Check(a != renamed && a == (a with { }), "public record equality changed");
var b = new MediaDevice("b", "B", MediaDeviceKind.Screen);
var portal = new MediaDevice("portal", "Portal", MediaDeviceKind.Screen);
var bad = new MediaDevice("bad", "Bad", MediaDeviceKind.Camera);
using (var track = Create())
{
    Check(SpinWait.SpinUntil(() => track.Read(a) != null, 2000), "frame missing");
    var frame = track.Read(a);
    Check(ReferenceEquals(track.Read(renamed), frame) && opened["a"] == 1 && active == 1 && closed.IsEmpty,
        "renaming restarted the primary or dropped its frame");
    Check(SpinWait.SpinUntil(() => track.Read(sameIdScreen) != null, 2000) && opened["a"] == 2 && closed["a"] == 1,
        "switching kinds with the same ID kept the camera");
    track.Read(b);
    Check(closed.GetValueOrDefault("a") == 2, "old capture not released before switch");
    Check(SpinWait.SpinUntil(() => track.Read(b) != null, 2000), "screen missing");
    track.Read(null);
    Check(active == 0 && track.Read(null) == null, "stop retained capture/frame");
    track.Dispose(); track.Dispose();
    try { track.Read(a); throw new Exception("read after dispose accepted"); } catch (ObjectDisposedException) { }
}
Check(peak == 1, "overlapping track capture");
opened.Clear(); closed.Clear();
using (var pool = new VideoInputPool(Create))
{
    pool.Select([a, a, renamed]);
    var frame = WaitForFrame(pool, renamed);
    Check(ReferenceEquals(lastOpened["a"], a), "alias overrode selected device");
    Check(pool.TryRead(a, out var shared, out _) && ReferenceEquals(frame, shared), "duplicate lost frame");
    var membership = new[] { renamed, renamed }; pool.Select(membership);
    membership[0]=b; membership[1]=b;
    pool.Reconnect(a);
    Check(pool.TryRead(a, out shared, out _) && ReferenceEquals(frame, shared) && opened["a"] == 1 && closed.IsEmpty,
        "rename, reconnect or caller mutation interrupted shared capture");
    for (int i = 0; i < 100; i++) pool.TryRead(a, out _, out _);
    long before = GC.GetAllocatedBytesForCurrentThread();
    for (int i = 0; i < 1000; i++) pool.TryRead(a, out _, out _);
    Check(GC.GetAllocatedBytesForCurrentThread() == before, "reading an alias allocated per frame");
    pool.Select(membership);
    Check(closed["a"]==1,"mutated membership not reconciled");
    WaitForFrame(pool, b);
    var primary = b with { Name = "Primary" };
    pool.Select([b], primary);
    Check(closed["b"]==1,"primary capture not released");
    ExpectUnselected(pool, b);
    ExpectUnselected(pool, primary);
    pool.Select([a, sameIdScreen, otherCase]);
    var cameraFrame = WaitForFrame(pool, a);
    Check(!ReferenceEquals(cameraFrame, WaitForFrame(pool, sameIdScreen)) &&
        !ReferenceEquals(cameraFrame, WaitForFrame(pool, otherCase)) && active == 3, "kind or case collision");
    pool.Select([a, sameIdScreen, otherCase], renamed);
    Check(active == 2, "primary promotion released unrelated devices");
    ExpectUnselected(pool, a);
    foreach (var picker in new[] { portal, new MediaDevice("portal:multiple", "Monitors", MediaDeviceKind.Screen) })
    {
        pool.Select([picker]);
        var initial = WaitForFrame(pool, picker);
        var updated = picker with { Name = "New picker label" };
        pool.Select([updated]);
        pool.RetryFailed(picker);
        Check(ReferenceEquals(WaitForFrame(pool, updated), initial) && !closed.ContainsKey(picker.Id),
            "rename or retry interrupted healthy portal");
        pool.Reconnect(picker); Check(closed[picker.Id]==1,"portal not reopened");
        Check(!ReferenceEquals(WaitForFrame(pool, picker), initial) && opened[picker.Id] == 2 &&
            ReferenceEquals(lastOpened[picker.Id], updated), "portal retry did not use latest selection");
    }
    pool.Select([bad]);
    ExpectDisconnect(pool, bad);
    var badAlias = bad with { Name = "Offline" };
    pool.Select([badAlias]);
    Check(!pool.TryRead(badAlias, out var missing, out var repeated) && missing == null && repeated == null &&
        opened["bad"] == 1, "rename lost cached failure");
    pool.RetryFailed(bad);
    ExpectDisconnect(pool, bad);
    Check(opened["bad"] == 2 && ReferenceEquals(lastOpened["bad"], badAlias), "failure retry missing");
    pool.Reconnect(bad);
    ExpectDisconnect(pool, badAlias);
    Check(opened["bad"] == 3, "failure reconnect missing");
    pool.Select([]);
    offline = false;
    pool.Select([bad]);
    WaitForFrame(pool, badAlias);
    Check(opened["bad"] == 4 && ReferenceEquals(lastOpened["bad"], bad), "removal did not clear failure");
    pool.Clear(); Check(active==0,"clear leaked capture");
}
Check(active==0,"capture leaked");
Console.WriteLine("PASS synthetic switching, rename and duplicate sharing, zero steady-state read allocations, primary release, portal reconnect and failure retry.");

int faultyActive = 0, started = 0;
VideoInputTrack Faulty() => new(2,2,30,(kind, receive) => MediaDeviceSession.Video(kind,receive,(device,callback,token) =>
{
    Interlocked.Increment(ref faultyActive);
    try
    {
        var registration = token.Register(() => throw new IOException("cleanup callback failed"));
        callback(new ScreenFrame(new byte[6],2,2));
        Interlocked.Increment(ref started);
        token.WaitHandle.WaitOne();
    }
    finally { Interlocked.Decrement(ref faultyActive); }
}));
var cleanupPool = new VideoInputPool(Faulty);
cleanupPool.Select(new[]{a,b}); cleanupPool.TryRead(a,out _,out _); cleanupPool.TryRead(b,out _,out _);
Check(SpinWait.SpinUntil(()=>started==2,2000),"cleanup fixtures did not start");
try { cleanupPool.Clear(); throw new Exception("cleanup error missing"); } catch(AggregateException) { }
Check(faultyActive == 0, "Clear returned before all capture workers exited");
cleanupPool.Dispose(); cleanupPool.Dispose();
Console.WriteLine("PASS: a failing cleanup still releases every selected capture");

// Keep the frame local out of the stack that checks collection after disposal.
[MethodImpl(MethodImplOptions.NoInlining)]
static WeakReference CaptureFrame(VideoInputTrack track, MediaDevice device)
{
    Check(SpinWait.SpinUntil(() => track.Read(device) != null, 2000), "capture did not start");
    return new WeakReference(track.Read(device));
}
foreach (var device in new[] { a, b })
{
    using var track = Faulty();
    var frame = CaptureFrame(track, device);
    try { track.Dispose(); throw new Exception("missing disposal failure"); }
    catch (AggregateException) { }
    track.Dispose();
    GC.Collect();
    Check(!frame.IsAlive, $"disposed {device.Kind} track retained its frame");
    GC.KeepAlive(track);
}
Console.WriteLine("PASS: failed disposal releases the last camera and screen frames.");

foreach (var device in new[] { a, b })
foreach (bool switchDevice in new[] { false, true })
foreach (bool workerFails in new[] { false, true })
{
    var stopError = new IOException("stop callback failed");
    var oldFrame = new ScreenFrame(new byte[6], 2, 2);
    var newFrame = new ScreenFrame(new byte[6], 2, 2);
    int attempts = 0;
    using var publish = new ManualResetEventSlim();
    using var track = new VideoInputTrack(sessionFactory: (kind, receive) =>
        MediaDeviceSession.Video(kind, receive, (input, deliver, token) =>
        {
            Check(input == device, "failed switch started the replacement");
            if (Interlocked.Increment(ref attempts) == 1)
            {
                token.Register(() => throw stopError);
                deliver(oldFrame);
                token.WaitHandle.WaitOne();
                if (workerFails) throw new IOException("capture cleanup failed");
                return;
            }
            publish.Wait(token);
            deliver(newFrame);
        }));
    Check(SpinWait.SpinUntil(() => ReferenceEquals(track.Read(device), oldFrame), 2000), "initial frame missing");
    MediaDevice? next = switchDevice ? (device == a ? b : a) : null;
    try { track.Read(next); throw new Exception("missing stop failure"); }
    catch (AggregateException error) when (error.Flatten().InnerExceptions is [var cause] && cause == stopError) { }
    Check(track.Read(device) == null, "reselection returned a stale frame");
    publish.Set();
    Check(SpinWait.SpinUntil(() => ReferenceEquals(track.Read(device), newFrame), 2000) && attempts == 2,
        "reselection did not restart capture exactly once");
}
Console.WriteLine("PASS: camera and screen restart without stale frames after failed stops and switches.");

using var stall = new ManualResetEventSlim();
MediaDeviceSession? camera = null;
var first = new ScreenFrame(new byte[6], 2, 2);
var replacement = new ScreenFrame(new byte[6], 2, 2);
using (var track = new VideoInputTrack(2, 2, 1, (kind, receive) =>
{
    var session = MediaDeviceSession.Video(kind, receive, (_, deliver, token) =>
    {
        if (kind == MediaDeviceKind.Screen) { token.WaitHandle.WaitOne(); return; }
        if (stall.IsSet) { deliver(replacement); return; } // A single-frame host renderer.
        deliver(first);
        stall.Wait(token);
        throw new TimeoutException("Synthetic camera stall.");
    });
    if (kind == MediaDeviceKind.Camera) camera = session;
    return session;
}))
{
    Check(SpinWait.SpinUntil(() => ReferenceEquals(track.Read(a), first), 2000), "first frame missing");
    stall.Set();
    Check(SpinWait.SpinUntil(() => camera!.Completion.IsFaulted, 2000), "camera stall missing");
    try { track.Read(renamed); throw new Exception("stale camera frame returned or failure lost on rename"); }
    catch (TimeoutException) { }
    Check(track.Read(b) == null, "screen retained camera frame");
    track.Read(a);
    Check(SpinWait.SpinUntil(() => camera!.Completion.IsCompletedSuccessfully, 2000)
        && ReferenceEquals(track.Read(a), replacement), "single-frame camera restart failed");
}
Console.WriteLine("PASS camera stall propagation, switch and single-frame host restart.");

// Populate the backend's registry without enumerating or opening any real windows.
static MediaDevice RegisterWindow(MediaDevice device, uint handle = 1, uint pid = 2)
{
#if WINDOWS
    var backend = typeof(MediaDevice).Assembly.GetType("HaishinKit.Mixer.Devices.WindowsGraphicsCapture.WindowsScreenCapture", true)!;
    const string field = "windows";
    object[] arguments = [(nint)handle, pid, device.Name];
#else
    var backend = typeof(X11WindowCapture);
    const string field = "targets";
    object[] arguments = [handle, pid, false];
#endif
    var registry = backend.GetField(field, BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
    var target = Activator.CreateInstance(registry.GetType().GetGenericArguments()[1], arguments);
    registry.GetType().GetMethod("Add")!.Invoke(registry, [device, target]);
    return device;
}

static MediaDevice MacWindow(string title, object? pid)
{
    var entry = new Dictionary<string, object> { ["id"] = "mac-screen:window:21", ["name"] = title, ["kind"] = "screen" };
    if (pid != null) entry["ownerPid"] = pid;
    var backend = typeof(MediaDevice).Assembly.GetType("HaishinKit.Mixer.Devices.MacCapture", true)!;
    return (MediaDevice)backend.GetMethod("ReadDevice", BindingFlags.Static | BindingFlags.NonPublic)!
        .Invoke(null, [JsonSerializer.SerializeToElement(entry)])!;
}

var registered = RegisterWindow(new MediaDevice("window:test", "Title", MediaDeviceKind.Screen));
var others = new List<MediaDevice>
{
    registered with { }, // Value-equal copy without a backend registration.
    RegisterWindow(registered with { }, handle: 3),
    RegisterWindow(registered with { }, pid: 4)
};
#if !WINDOWS
others.Add(X11WindowCapture.Unavailable(registered));
#endif
var mac = MacWindow("Title", 42);
var reused = MacWindow("Title", 43);
Check(mac == reused && mac.Id == "mac-screen:window:21", "macOS owner changed public identity");
var macOthers = new List<MediaDevice>
{
    mac with { }, reused, MacWindow("Title", null), MacWindow("Title", 0), MacWindow("Title", -1),
    MacWindow("Title", "42"), MacWindow("Title", uint.MaxValue)
};
foreach (var (window, retitled, replacements) in new[]
{
    (registered, RegisterWindow(registered with { Name = "New title" }), others),
    (mac, MacWindow("New title", 42), macOthers)
})
foreach (var replacementWindow in replacements)
{
    opened.Clear(); closed.Clear();
    using var track = Create();
    Check(SpinWait.SpinUntil(() => track.Read(window) != null, 2000), "window frame missing");
    var frame = track.Read(window);
    Check(ReferenceEquals(track.Read(retitled), frame) && opened[window.Id] == 1, "title change restarted window");
    Check(!ReferenceEquals(track.Read(replacementWindow), frame) && closed[window.Id] == 1,
        "different window received prior frame");
    track.Read(null);

    using var pool = new VideoInputPool(Create);
    pool.Select([retitled]);
    var shared = WaitForFrame(pool, window);
    Check(ReferenceEquals(lastOpened[window.Id], retitled), "pool ignored registered selection");
    pool.Select([window]);
    Check(ReferenceEquals(WaitForFrame(pool, window), shared), "window refresh interrupted capture");
    ExpectUnselected(pool, replacementWindow);
    pool.Select([replacementWindow]);
    Check(active == 0, "window replacement retained capture");
    ExpectUnselected(pool, window);
    disconnectedWindow = replacementWindow;
    ExpectDisconnect(pool, replacementWindow);
    Check(ReferenceEquals(lastOpened[window.Id], replacementWindow), "pool used stale window");
    pool.Select([window]);
    Check(!ReferenceEquals(WaitForFrame(pool, window), shared), "window recovery retained a stale frame");
}
Console.WriteLine("PASS window registration, title changes, copies, macOS owner checks and target replacement.");
