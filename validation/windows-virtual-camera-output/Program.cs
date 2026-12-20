using System.IO.Pipes;
using HaishinKit.Mixer.Outputs;
if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Run on Windows; this test does not register a camera.");
string name = "HaishinKit.Camera.Test." + Guid.NewGuid().ToString("N");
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
sealed class Activation(Action close) : IDisposable { public void Dispose() => close(); }
