using System.IO.Pipes;
using HaishinKit.Mixer.Outputs;
string name = "HaishinKit.Camera.Test." + Guid.NewGuid().ToString("N");
if (!OperatingSystem.IsWindows())
{
    using var unavailable = new SemaphoreSlim(0, 1);
    var unsupported = new WindowsPipeVirtualCameraConnector(name, 640, 480, lease: unavailable);
    try { unsupported.Open(new(640, 480), new CancellationToken(true)); throw new IOException("Expected Windows only"); }
    catch (PlatformNotSupportedException) { }
    if (unavailable.CurrentCount != 0) throw new IOException("Unsupported platform disturbed the lease");
    Console.WriteLine("PASS: Windows platform check precedes lease acquisition. SKIP: named pipe tests require Windows.");
    return;
}
int started = 0, stopped = 0;
var connector = new WindowsPipeVirtualCameraConnector(name, 1280, 720, () => { started++; return new Activation(() => stopped++); });
var output = new VirtualCameraOutput(new(640, 480), connector);
try
{
    await output.Ready;
    var pixels = new byte[640 * 480 * 3 / 2]; pixels.AsSpan(0,640*480).Fill(81); pixels.AsSpan(640*480).Fill(128);
    output.Write(pixels); Array.Clear(pixels);
    for (int run = 0; run < 2; run++)
    {
        using var reader = new NamedPipeClientStream(".", name, PipeDirection.In, PipeOptions.Asynchronous);
        await reader.ConnectAsync(5000);
        var frame = new byte[1280 * 720 * 3 / 2];
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await reader.ReadExactlyAsync(frame, timeout.Token);
        if (frame[360*1280+640] != 81 || frame[360*1280+20] != 16 || frame[^1] != 128)
            throw new IOException("NV12 transfer, owned input or aspect-fit black bars failed");
        await Task.Delay(100); // Leave a pending writer to exercise cancellation/reconnect.
    }
    using var stalled = new NamedPipeClientStream(".", name, PipeDirection.In, PipeOptions.Asynchronous);
    await stalled.ConnectAsync(5000);
    await Task.Run(() => { for (int i = 0; i < 100; i++) output.Write(pixels); }).WaitAsync(TimeSpan.FromSeconds(2));
}
finally { await output.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)); }
if (started != 1 || stopped != 1 || output.IsConnected) throw new IOException("Activation lifecycle leaked");
Console.WriteLine("PASS: SDK Windows per-user pipe, 720p NV12 aspect fit, reconnect, repeat, stalled reader cancellation and host activation teardown; no camera registration");

using var lease = new SemaphoreSlim(1, 1);
using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
var format = new VirtualCameraVideoFormat(640, 480);
var failedActivation = new IOException("Synthetic activation failure");
var failedStop = new IOException("Synthetic deactivation failure");
int attempts = 0, closes = 0;
var retry = new WindowsPipeVirtualCameraConnector(name, 640, 480, () =>
{
    if (lease.CurrentCount != 0) throw new IOException("Activation ran without the lease");
    if (++attempts == 1) throw failedActivation;
    return new Activation(() =>
    {
        if (lease.CurrentCount != 0) throw new IOException("Lease released before deactivation");
        // The previous one-instance server must already be gone.
        using var probe = new NamedPipeServerStream(name, PipeDirection.Out, 1);
        if (++closes == 1) throw failedStop;
    });
}, lease);
try { retry.Open(format, deadline.Token); throw new IOException("Activation failure was lost"); }
catch (IOException error) when (error == failedActivation) { }
if (lease.CurrentCount != 1) throw new IOException("Activation failure leaked the lease");
var previous = retry.Open(format, deadline.Token);
try { previous.Dispose(); throw new IOException("Deactivation failure was lost"); }
catch (IOException error) when (error == failedStop) { }
if (lease.CurrentCount != 1) throw new IOException("Deactivation failure leaked the lease");
using (var replacement = retry.Open(format, deadline.Token))
{
    previous.Dispose();
    if (lease.CurrentCount != 0 || closes != 1) throw new IOException("Old connection released the replacement");
}
if (lease.CurrentCount != 1 || closes != 2) throw new IOException("Replacement leaked the lease");
Console.WriteLine("PASS: failed Windows activation, pipe close before deactivation and lease reuse after failure");

sealed class Activation(Action close) : IDisposable { public void Dispose() => close(); }
