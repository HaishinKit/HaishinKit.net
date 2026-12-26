using HaishinKit.Mixer.Devices;
using HaishinKit.Mixer.Screens;
using System.Reflection;

var read = typeof(V4L2Camera).GetMethod("ReadFrames", BindingFlags.Static | BindingFlags.NonPublic)!
    .CreateDelegate<Action<string, int, int, bool, Func<byte[], int>, Action<ScreenFrame>, CancellationToken, TimeProvider>>();
foreach (int frames in new[] { 0, 3 })
{
    var clock = new CameraClock();
    var captured = new List<ScreenFrame>();
    int polls = 0;
    int Poll(byte[] pixels)
    {
        clock.Milliseconds += 100;
        if (++polls > 100) throw new IOException("Polling continued beyond the deadline.");
        if (captured.Count == frames || polls != (captured.Count == 0 ? 99 : 49)) return 0;
        polls = 0;
        Array.Fill(pixels, (byte)128);
        return 1;
    }
    Expect<TimeoutException>(() => read("fixture", 2, 2, false, Poll, frame =>
    {
        captured.Add(frame);
        clock.Milliseconds += 12_000; // Exclude a slow receiver from the next frame wait.
    }, default, clock));
    if (polls != (frames == 0 ? 100 : 50) || captured.Count != frames ||
        captured.Select(f => f.Pixels).Distinct().Count() != frames)
        throw new IOException("Unexpected V4L2 timeout, frame count or ownership.");
}
foreach (int frames in new[] { 0, 2 })
foreach (int late in new[] { 0, 1 })
{
    var clock = new CameraClock();
    int delivered = 0;
    Expect<TimeoutException>(() => read("fixture", 2, 2, false, _ =>
    {
        int limit = delivered == 0 ? 10_000 : 5_000;
        clock.Milliseconds += limit + (delivered == frames ? late : -1);
        return 1;
    }, _ =>
    {
        if (++delivered > frames) throw new IOException("Late V4L2 frame.");
        clock.Milliseconds += 12_000;
    }, default, clock));
    if (delivered != frames) throw new IOException("Missing V4L2 frame before deadline.");
}
foreach (int result in new[] { 0, 1, -5 })
using (var stop = new CancellationTokenSource())
{
    var clock = new CameraClock();
    Expect<OperationCanceledException>(() => read("fixture", 2, 2, false, _ =>
    {
        clock.Milliseconds += 10_000;
        stop.Cancel();
        return result;
    }, _ => throw new IOException("Late frame."), stop.Token, clock));
}
Expect<IOException>(() => read("fixture", 2, 2, false, _ => -5, _ => { }, default, new CameraClock()));
Console.WriteLine("PASS V4L2 synthetic polling, identical low-rate frames, deadlines, cancellation and read failure.");
if (args is ["--synthetic"]) return;

const string missing = "/dev/video999999999";
var devices = V4L2Camera.ListDevices();
if (devices.Any(device => device.Kind != MediaDeviceKind.Camera || string.IsNullOrWhiteSpace(device.Name)) ||
    devices.Select(device => device.Id).Distinct().Count() != devices.Count)
    throw new InvalidOperationException("Unexpected camera list.");

void Capture(string path, int width = 640, int height = 480, int fps = 30,
    CancellationToken cancellation = default) =>
    V4L2Camera.Read(path, width, height, fps, _ => throw new Exception("Unexpected capture."), cancellation);

Expect<OperationCanceledException>(() => Capture(missing, cancellation: new CancellationToken(true)));
Expect<ArgumentException>(() => Capture("/dev/video1/not-a-device"));
Expect<ArgumentException>(() => Capture("/dev/video"));
Expect<ArgumentOutOfRangeException>(() => Capture(missing, width: 641));
Expect<ArgumentOutOfRangeException>(() => Capture(missing, height: 0));
Expect<ArgumentOutOfRangeException>(() => Capture(missing, fps: 0));
Expect<IOException>(() => Capture(missing));

Console.WriteLine($"V4L2 enumeration ({devices.Count} cameras), invalid inputs, cancellation and missing device passed.");

static void Expect<T>(Action test) where T : Exception
{
    try { test(); }
    catch (T) { return; }
    throw new InvalidOperationException($"Expected {typeof(T).Name}.");
}

sealed class CameraClock : TimeProvider
{
    public long Milliseconds;
    public override long TimestampFrequency => 1000;
    public override long GetTimestamp() => Milliseconds;
}
