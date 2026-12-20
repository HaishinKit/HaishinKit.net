using HaishinKit.Mixer.Devices;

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
