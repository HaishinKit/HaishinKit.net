using System.Runtime.InteropServices;
using HaishinKit.Mixer.Audio;
using HaishinKit.Mixer.Video;
using HaishinKit.Mixer.Devices;
using HaishinKit.Mixer.Outputs;
using HaishinKit.Mixer;

var mixer = new MediaMixer(4, 2, null, new MixerAudioFormat(48000, 1));
var device = new MediaDevice("/dev/video0", "Synthetic output", MediaDeviceKind.VirtualCamera);
foreach (var invalid in new[]
{
    device with { Id = "/dev/video" }, device with { Id = "/dev/video1/../video0" },
    device with { Id = "/dev/video0\0" }, device with { Kind = MediaDeviceKind.Camera }
})
{
    try { _ = new V4L2VirtualCameraConnector(invalid); throw new InvalidOperationException("Accepted invalid output."); }
    catch (ArgumentException) { }
}

var format = new VirtualCameraVideoFormat(4, 2, 60);
var timeout = TimeSpan.FromSeconds(5);
if (!OperatingSystem.IsLinux())
{
    using var unavailable = new SemaphoreSlim(0, 1);
    await using var unsupported = new VirtualCameraOutput(format, new V4L2VirtualCameraConnector(device, unavailable));
    try { await unsupported.Ready.WaitAsync(timeout); throw new InvalidOperationException("Expected Linux only."); }
    catch (PlatformNotSupportedException) { }
    await unsupported.Completion.WaitAsync(timeout);
    Check(!unsupported.IsConnected && unsupported.LastError is PlatformNotSupportedException && unavailable.CurrentCount == 0);
    Console.WriteLine("PASS: invalid V4L2 devices and unsupported platform. Native loopback requires Linux.");
    return;
}

// Check the fake marker before opening anything, even if someone copied this DLL to another folder.
Check(Closes() == 0);
foreach (string id in new[] { "/dev/video1", "/dev/video2" })
{
    try
    {
        using var bad = VirtualCamera.Start(mixer, device with { Id = id });
        throw new InvalidOperationException("Accepted a different driver or padded NV12.");
    }
    catch (IOException) { }
}
Check(Closes() == 2);
byte[] pixels = [20, 21, 22, 23, 24, 25, 26, 27, 100, 110, 120, 130];
VideoLayer[] layers = [new VideoLayer(pixels, 4, 2, 0, 0, 4, 2)];
var destination = new byte[12];
void Render() => mixer.MixVideo(layers, destination, TimeSpan.Zero);

using (var camera = VirtualCamera.Start(mixer, device))
{
    mixer.MixAudio([], new short[480], TimeSpan.Zero);
    mixer.MixVideo(layers, destination);
    Check(Writes() == 0);
    Render();
    Render();
    Render();
    Check(camera.FramesWritten == 2 && camera.FramesDropped == 1 && camera.LastError is null);
}
Render();
Check(Writes() == 3 && Closes() == 3);

using (var camera = VirtualCamera.Start(mixer, device))
{
    Render();
    Render();
    Check(camera.FramesWritten == 0 && camera.FramesDropped == 1 && camera.LastError is not null);
    Check(Writes() == 4 && Closes() == 4);
}
Check(Closes() == 4);
Console.WriteLine("PASS virtual camera NV12, driver and stride rejection, EAGAIN, short write, disposal");

// The worker follows a submission with success, EAGAIN, success and a permanent short write.
using var lease = new SemaphoreSlim(1, 1);
await using (var bad = new VirtualCameraOutput(format, new V4L2VirtualCameraConnector(device with { Id = "/dev/video2" }, lease)))
{
    try { await bad.Ready.WaitAsync(timeout); throw new InvalidOperationException("Accepted padded NV12."); }
    catch (IOException) { }
    await bad.Completion.WaitAsync(timeout);
    Check(!bad.IsConnected && bad.LastError is IOException && lease.CurrentCount == 1);
}

var connector = new V4L2VirtualCameraConnector(device, lease);
await using (var output = VirtualCameraOutput.Start(mixer, connector, format.FrameRate))
{
    await output.Ready.WaitAsync(timeout);
    Check(output.IsConnected && output.Format == format);
    Render();
    await Wait(() => output.FramesWritten == 1);
    await Task.Delay(100);
    Check(output.FramesWritten == 1 && output.FramesDropped == 0);
    Render();
    await Wait(() => output.FramesDropped == 1);
    Check(output.IsConnected && output.LastError == null);
    Render();
    await Wait(() => output.FramesWritten == 2);
    Render();
    await output.Completion.WaitAsync(timeout);
    Check(output.LastError is IOException && !output.IsConnected && lease.CurrentCount == 1);
    Render();
    try { output.Write(pixels); throw new InvalidOperationException("Accepted a failed output."); }
    catch (IOException) { }
}
Check(Writes() == 8 && Closes() == 6);

await using var first = new VirtualCameraOutput(format, connector);
await first.Ready.WaitAsync(timeout);
var cancelled = new VirtualCameraOutput(format, new V4L2VirtualCameraConnector(device, lease));
await cancelled.DisposeAsync().AsTask().WaitAsync(timeout);
Check(cancelled.Ready.IsCanceled && cancelled.LastError == null);
await using var next = new VirtualCameraOutput(format, new V4L2VirtualCameraConnector(device, lease));
first.Dispose();
await next.Ready.WaitAsync(timeout);
Check(next.Write(pixels));
await Wait(() => next.FramesWritten == 1);
await next.DisposeAsync();
await first.Completion.WaitAsync(timeout);
Check(Writes() == 9 && Closes() == 8 && lease.CurrentCount == 1);
Console.WriteLine("PASS: shared V4L2 output, failed open, backpressure, worker failure, cancellation and restart");

using (var deadline = new CancellationTokenSource(timeout))
{
    var previous = connector.Open(format, deadline.Token);
    previous.Dispose();
    using var replacement = connector.Open(format, deadline.Token);
    previous.Dispose();
    Check(lease.CurrentCount == 0 && Closes() == 9);
    try { previous.Write(pixels, deadline.Token); throw new InvalidOperationException("Write after close succeeded."); }
    catch (ObjectDisposedException) { }
}
Check(lease.CurrentCount == 1 && Closes() == 10);
// The synchronous API can open a valid NV12 mode wider than VirtualCameraVideoFormat permits.
using (var wide = VirtualCamera.Start(new MediaMixer(4098, 2), device with { Id = "/dev/video3" }))
    Check(Closes() == 10);
Check(Closes() == 11);
Console.WriteLine("PASS: V4L2 direct lease reuse and synchronous wide frames");

async Task Wait(Func<bool> condition)
{
    using var wait = new CancellationTokenSource(timeout);
    while (!condition()) await Task.Delay(5, wait.Token);
}

static void Check(bool condition)
{
    if (!condition) throw new InvalidOperationException("Virtual camera validation failed.");
}

[DllImport("hkv4l2", EntryPoint = "hk_fake_closes")]
static extern int Closes();

[DllImport("hkv4l2", EntryPoint = "hk_fake_writes")]
static extern int Writes();
