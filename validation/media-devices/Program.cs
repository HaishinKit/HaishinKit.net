using HaishinKit.Mixer.Devices;

var devices = MediaDevices.ListDevices();
if (devices.Any(d => string.IsNullOrWhiteSpace(d.Id) || string.IsNullOrWhiteSpace(d.Name)) ||
    devices.DistinctBy(d => (d.Kind, d.Id)).Count() != devices.Count)
    throw new Exception("Device identifiers must be unique per kind and have labels.");
foreach (var kind in Enum.GetValues<MediaDeviceKind>())
    Console.WriteLine($"{kind}: {devices.Count(d => d.Kind == kind)}");

await using var video = MediaDeviceSession.Camera(_ => throw new Exception("Unexpected frame"));
await using var mic = MediaDeviceSession.Microphone(_ => throw new Exception("Unexpected audio"));
await using var output = MediaDeviceSession.Speaker(_ => throw new Exception("Unexpected playback"));
var invalid = new MediaDevice("invalid:device", "Invalid", MediaDeviceKind.Camera);
await Expect<ArgumentException>(video.SwitchAsync(invalid with { Kind = MediaDeviceKind.Microphone }));
foreach (var (session, kind) in new[] { (video, MediaDeviceKind.Camera), (mic, MediaDeviceKind.Microphone),
                                      (output, MediaDeviceKind.Speaker) })
{
    await session.SwitchAsync(invalid with { Kind = kind });
    await Expect<ArgumentException>(session.Completion);
    await Task.WhenAll(session.SwitchAsync(null), session.SwitchAsync(null));
    await session.DisposeAsync();
    await session.DisposeAsync();
    await Expect<ObjectDisposedException>(session.SwitchAsync(null));
}
Console.WriteLine("Device discovery, worker failure, concurrent stop and disposal passed.");

static async Task Expect<T>(Task task) where T : Exception
{
    try { await task.WaitAsync(TimeSpan.FromSeconds(5)); }
    catch (T) { return; }
    throw new Exception($"Expected {typeof(T).Name}.");
}
