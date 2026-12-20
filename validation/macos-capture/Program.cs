using System.Reflection;
using HaishinKit.Mixer.Devices;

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
if (args.FirstOrDefault() == "--stall")
{
    nint stub = System.Runtime.InteropServices.NativeLibrary.Load(Path.GetFullPath(args[1]));
    System.Runtime.InteropServices.NativeLibrary.SetDllImportResolver(typeof(MediaDevices).Assembly,
        (name, _, _) => name == "hkmaccapture" ? stub : 0);
    using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(9));
    int frames = 0;
    var elapsed = System.Diagnostics.Stopwatch.StartNew();
    try
    {
        Call("Read", 0, "synthetic-stall", 2, 2, 30,
            (Action<HaishinKit.Mixer.Screens.ScreenFrame>)(_ => frames++), limit.Token);
        throw new InvalidDataException("A stalled camera continued indefinitely.");
    }
    catch (TargetInvocationException error) when (error.InnerException is TimeoutException) { }
    if (frames != 1 || elapsed.Elapsed < TimeSpan.FromSeconds(5) || elapsed.Elapsed > TimeSpan.FromSeconds(8))
        throw new InvalidDataException($"Unexpected camera stall boundary: {frames} frames in {elapsed.Elapsed}.");
    Console.WriteLine("PASS synthetic native camera: one frame then timeout after five seconds");
    return;
}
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
ExpectTimeout(0, false, 11);
ExpectTimeout(1, false, 11);
ExpectTimeout(2, false, 11);
Call("CheckFrameTimeout", 0, false, TimeSpan.FromSeconds(9));
foreach (double seconds in new[] { 0, 1, 4.9, 0, 1, 4.9 })
    Call("CheckFrameTimeout", 0, true, TimeSpan.FromSeconds(seconds));
ExpectTimeout(0, true, 5.1);
Call("CheckFrameTimeout", 1, true, TimeSpan.FromHours(1));
Call("CheckFrameTimeout", 2, true, TimeSpan.FromHours(1));
Console.WriteLine("PASS capture watchdog: initial timeout, camera post-frame stall/reset, idle screens");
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
                if (screen) Call("ReadScreen", device.Id, 15, receive, stop.Token);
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
