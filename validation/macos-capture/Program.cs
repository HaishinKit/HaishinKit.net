using System.Reflection;
using System.Runtime.InteropServices;
using HaishinKit.Mixer.Devices;
using HaishinKit.Mixer.Screens;

if (!OperatingSystem.IsMacOS()) throw new PlatformNotSupportedException();
// Validate explicit hardware-test intent before enumerating or opening any device.
string? captureMode = null;
int? cameraIndex = null;
if (args.FirstOrDefault() == "--capture")
{
    captureMode = args.ElementAtOrDefault(1);
    if (captureMode is not ("camera" or "screen") ||
        (captureMode == "screen" ? args.Length != 2 : args.Length is < 2 or > 3))
        throw new ArgumentException("Use --capture screen or --capture camera [nonnegative-index].");
    if (args.Length == 3)
    {
        if (!int.TryParse(args[2], out int index) || index < 0)
            throw new ArgumentException("Camera index must be a nonnegative integer.");
        cameraIndex = index;
    }
}
else if (args.Length != 0 && !(args.Length == 2 && args[0] == "--stall"))
    throw new ArgumentException("Unknown validation arguments.");
var type = typeof(MediaDevices).Assembly.GetType("HaishinKit.Mixer.Devices.MacCapture")!;
MethodInfo Resolve(string name, int parameters) => type.GetMethods(BindingFlags.Static | BindingFlags.NonPublic)
    .Single(method => method.Name == name && method.GetParameters().Length == parameters);
object? Call(string name, params object?[] values) => Resolve(name, values.Length).Invoke(null, values);
_ = Resolve("ReadScreen", 4);
_ = Resolve("ReadScreen", 6);
// Exercise the post-first-frame watchdog with a synthetic clock: a camera stall fails,
// ongoing frames reset its elapsed time, and static screen content remains valid.
void ExpectTimeout(int mode, bool received, double seconds)
{
    try { Call("CheckFrameTimeout", mode, received, TimeSpan.FromSeconds(seconds)); }
    catch (TargetInvocationException error) when (error.InnerException is TimeoutException) { return; }
    throw new InvalidDataException("A source with no frames did not time out.");
}
ExpectTimeout(0, false, 10);
foreach (int screen in new[] { 1, 2 })
{
    Call("CheckFrameTimeout", screen, false, TimeSpan.FromMilliseconds(9_999));
    ExpectTimeout(screen, false, 10);
    Call("CheckFrameTimeout", screen, true, TimeSpan.FromHours(1));
}
Call("CheckFrameTimeout", 0, false, TimeSpan.FromSeconds(9));
foreach (double seconds in new[] { 0, 1, 4.9, 0, 1, 4.9 })
    Call("CheckFrameTimeout", 0, true, TimeSpan.FromSeconds(seconds));
ExpectTimeout(0, true, 5);
Console.WriteLine("PASS capture watchdog: initial timeout, camera post-frame stall/reset, idle screens");
if (args.FirstOrDefault() == "--stall")
{
    nint stub = NativeLibrary.Load(Path.GetFullPath(args[1]));
    NativeLibrary.SetDllImportResolver(typeof(MediaDevices).Assembly,
        (name, _, _) => name == "hkmaccapture" ? stub : 0);
    nint live = NativeLibrary.GetExport(stub, "live_frames");
    nint handles = NativeLibrary.GetExport(stub, "live_handles");
    nint next = NativeLibrary.GetExport(stub, "next_result");
    nint opens = NativeLibrary.GetExport(stub, "window_opens");
    var listed = (IReadOnlyList<MediaDevice>)Call("ListDevices")!;
    var refreshed = (IReadOnlyList<MediaDevice>)Call("RefreshScreens", true)!;
    if (listed.Count != 2 || listed[0] != refreshed.Single()) throw new InvalidDataException("Unexpected window metadata.");
    foreach (bool fixedSize in new[] { false, true })
    {
        void UnexpectedFrame(ScreenFrame _) => throw new InvalidDataException("Unexpected window frame.");
        await using var session = fixedSize ? MediaDeviceSession.Screen(UnexpectedFrame) : MediaDeviceSession.ScreenAtSourceSize(UnexpectedFrame);
        int before = Marshal.ReadInt32(opens);
        foreach (var unknown in new[] { listed[0] with { }, listed[1] })
        {
            await session.SwitchAsync(unknown);
            try { await session.Completion; throw new InvalidDataException("Accepted a window without a registered owner."); }
            catch (ArgumentException error) when (error.Message.Contains("libhkmaccapture.dylib")) { }
        }
        await session.SwitchAsync(listed[0]);
        try { await session.Completion; throw new InvalidDataException("Reopened a window owned by another process."); }
        catch (IOException) { }
        if (Marshal.ReadInt32(opens) != before + 1) throw new InvalidDataException("Unexpected window open count.");
    }
    Console.WriteLine("PASS both macOS screen sessions retain original owners and reject copies and legacy ownerless windows");

    void ReadStub(int mode, Action<ScreenFrame> receive, CancellationToken token, TimeProvider clock, ReadResult? result = null)
    {
        Marshal.WriteIntPtr(next, result == null ? 0 : Marshal.GetFunctionPointerForDelegate(result));
        try { Call("Read", mode, "synthetic-stall", 2, 2, 30, receive, token, clock); }
        finally
        {
            Marshal.WriteIntPtr(next, 0);
            GC.KeepAlive(result);
            if (Marshal.ReadInt32(live) != 0) throw new InvalidDataException("Unreleased native frame.");
            if (Marshal.ReadInt32(handles) != 0) throw new InvalidDataException("Unreleased capture handle.");
        }
    }

    foreach (int expected in new[] { 0, 2 })
    foreach (int late in new[] { 0, 1 })
    {
        var clock = new CaptureClock();
        int delivered = 0;
        try
        {
            ReadStub(0, _ =>
            {
                if (++delivered > expected) throw new InvalidDataException("Late macOS frame.");
                clock.Milliseconds += 12_000; // Exclude receiver work from the next wait.
            }, default, clock, () =>
            {
                int wait = delivered == 0 ? 10_000 : 5_000;
                clock.Milliseconds += wait + (delivered == expected ? late : -1);
                return 1;
            });
            throw new InvalidDataException("Missing camera timeout on frame arrival.");
        }
        catch (TargetInvocationException error) when (error.InnerException is TimeoutException) { }
        if (delivered != expected) throw new InvalidDataException("Incorrect frame count.");
    }
    Console.WriteLine("PASS late macOS camera samples dropped and released at both deadlines");

    foreach (int mode in new[] { 1, 2 }) // Direct screens at source size and fixed size.
    {
        foreach (var (arrival, result) in new[] { (10_000, 1), (10_001, 1), (10_000, 0) })
        {
            var clock = new CaptureClock();
            int polls = 0;
            try
            {
                ReadStub(mode, _ => throw new InvalidDataException($"Mode {mode} delivered a frame at {arrival} ms."),
                    default, clock, () =>
                    {
                        clock.Milliseconds = ++polls == 1 ? 9_999 : arrival;
                        return polls switch { 1 => 0, 2 => result, _ => -3 };
                    });
                throw new InvalidDataException("Missing screen startup timeout.");
            }
            catch (TargetInvocationException error) when (error.InnerException is TimeoutException && polls == 2) { }
        }

        // A first frame just inside the deadline ends the wait, even across a long idle poll.
        using var stop = new CancellationTokenSource();
        var idle = new CaptureClock();
        int reads = 0, delivered = 0;
        try
        {
            ReadStub(mode, _ => delivered++, stop.Token, idle, () =>
            {
                idle.Milliseconds += ++reads == 1 ? 9_999 : 60_000;
                if (reads == 4) stop.Cancel();
                return reads is 1 or 3 ? 1 : 0;
            });
            throw new InvalidDataException("Missing screen stop.");
        }
        catch (TargetInvocationException error) when (error.InnerException is OperationCanceledException) { }
        if (delivered != 2) throw new InvalidDataException("Expected two screen frames across a static interval.");

        // The bridge can time out rebuilding the desktop after the managed wait has ended.
        foreach (bool cancel in new[] { false, true })
        {
            using var rebuild = new CancellationTokenSource();
            int composites = 0;
            try
            {
                ReadStub(mode, _ => composites++, rebuild.Token, new CaptureClock(), () =>
                {
                    if (composites == 0) return 1;
                    if (cancel) rebuild.Cancel();
                    return -5;
                });
                throw new InvalidDataException("Missing desktop timeout or cancellation.");
            }
            catch (TargetInvocationException error) when (cancel && error.InnerException is OperationCanceledException) { }
            catch (TargetInvocationException error) when (!cancel && error.InnerException is TimeoutException) { }
            if (composites != 1) throw new InvalidDataException("Unexpected desktop frame count.");
        }
    }
    Console.WriteLine("PASS direct macOS screens: first-frame deadline, late frame release, idle recovery and desktop rebuild timeout");

    foreach (int mode in new[] { 0, 1, 2 })
    foreach (var (cancel, result) in new[] { (true, 1), (true, 0), (true, -3), (false, -3) })
    {
        using var stop = new CancellationTokenSource();
        var clock = new CaptureClock();
        try
        {
            ReadStub(mode, _ => throw new InvalidOperationException("Late capture frame."), stop.Token, clock,
                () => { clock.Milliseconds = 10_000; if (cancel) stop.Cancel(); return result; });
            throw new InvalidDataException("Missing capture stop or device loss.");
        }
        catch (TargetInvocationException error) when (cancel && error.InnerException is OperationCanceledException) { }
        catch (TargetInvocationException error) when (!cancel && error.InnerException is IOException) { }
    }
    Console.WriteLine("PASS macOS capture stop during a read and independent device loss");

    using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(9));
    int frames = 0;
    var elapsed = System.Diagnostics.Stopwatch.StartNew();
    try
    {
        ReadStub(0, _ => frames++, limit.Token, TimeProvider.System);
        throw new InvalidDataException("A stalled camera continued indefinitely.");
    }
    catch (TargetInvocationException error) when (error.InnerException is TimeoutException) { }
    if (frames != 1 || elapsed.Elapsed < TimeSpan.FromSeconds(5) || elapsed.Elapsed > TimeSpan.FromSeconds(8))
        throw new InvalidDataException($"Unexpected camera stall boundary: {frames} frames in {elapsed.Elapsed}.");
    Console.WriteLine("PASS synthetic native camera: one frame then timeout after five seconds");
    return;
}
var devices = (IReadOnlyList<MediaDevice>)Call("ListDevices")!;
foreach (var device in devices)
{
    if (string.IsNullOrEmpty(device.Name) || !device.Id.StartsWith(device.Kind == MediaDeviceKind.Camera ? "mac-camera:" : "mac-screen:"))
        throw new InvalidDataException("Malformed endpoint metadata.");

}
// These checks do not trigger TCC prompts.
Console.WriteLine($"Camera permission={type.GetProperty("CameraAccessGranted", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)}");
Console.WriteLine($"Screen permission={type.GetProperty("ScreenAccessGranted", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)}");
using var stopped = new CancellationTokenSource(); stopped.Cancel();
try
{
    Call("ReadCamera", "mac-camera:validation", 640, 360, 30, (Action<HaishinKit.Mixer.Screens.ScreenFrame>)(_ => throw new Exception("Unexpected frame")), stopped.Token);
    throw new Exception("Expected cancellation before permission request.");
}
catch (TargetInvocationException e) when (e.InnerException is OperationCanceledException) { }
Console.WriteLine("PASS macOS device metadata and pre-cancelled camera startup without permission request");

if (args.FirstOrDefault() == "--capture")
{
    bool screen = captureMode == "screen";
    string permission = screen ? "ScreenAccessGranted" : "CameraAccessGranted";
    if (!(bool)type.GetProperty(permission, BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!)
        throw new InvalidOperationException("Grant permission explicitly before this test; validation never requests it.");
    var cameras = devices.Where(d => d.Kind == MediaDeviceKind.Camera).ToArray();
    var device = screen ? devices.First(d => d.Id.StartsWith("mac-screen:display:")) :
        cameraIndex is int index ? cameras.ElementAtOrDefault(index) ?? throw new ArgumentOutOfRangeException("camera-index") :
        cameras.First(d => !d.Name.Contains("Virtual", StringComparison.OrdinalIgnoreCase));
    for (int attempt = 0; attempt < 2; attempt++)
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        int frames = 0, width = 0, height = 0;
        Action<HaishinKit.Mixer.Screens.ScreenFrame> receive = frame =>
        {
            if (frame.Width < 2 || frame.Height < 2 || frame.Pixels.Length != frame.Width * frame.Height * 3 / 2)
                throw new InvalidDataException("Invalid captured frame.");
            frames++; width = frame.Width; height = frame.Height;
        };
        var clock = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            var captureTask = Task.Factory.StartNew(() =>
            {
                if (screen) Call("ReadScreen", device, 15, receive, stop.Token);
                else Call("ReadCamera", device.Id, 640, 360, 15, receive, stop.Token);
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            NativeRunLoop.Wait(captureTask);
            throw new Exception("Expected cancellation.");
        }
        catch (TargetInvocationException e) when (e.InnerException is OperationCanceledException) { }
        if (frames == 0 || clock.Elapsed > TimeSpan.FromSeconds(10))
            throw new Exception($"Capture produced {frames} frames or stopped too slowly ({clock.Elapsed}).");
        Console.WriteLine($"PASS {(screen ? "screen" : "camera")} restart {attempt + 1}: {frames} frames at {width}x{height}, stopped in {clock.Elapsed.TotalSeconds:F2}s; no images saved");
    }
}

delegate int ReadResult();

sealed class CaptureClock : TimeProvider
{
    public long Milliseconds;
    public override long TimestampFrequency => 1000;
    public override long GetTimestamp() => Milliseconds;
}

static class NativeRunLoop
{
    private const string CoreFoundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    [System.Runtime.InteropServices.DllImport(CoreFoundation)]
    private static extern int CFRunLoopRunInMode(nint mode, double seconds, [System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.I1)] bool returnAfterSourceHandled);
    internal static void Wait(Task task)
    {
        nint library = System.Runtime.InteropServices.NativeLibrary.Load(CoreFoundation);
        try
        {
            nint mode = System.Runtime.InteropServices.Marshal.ReadIntPtr(System.Runtime.InteropServices.NativeLibrary.GetExport(library, "kCFRunLoopDefaultMode"));
            while (!task.IsCompleted) CFRunLoopRunInMode(mode, .02, true);
            task.GetAwaiter().GetResult();
        }
        finally { System.Runtime.InteropServices.NativeLibrary.Free(library); }
    }
}
