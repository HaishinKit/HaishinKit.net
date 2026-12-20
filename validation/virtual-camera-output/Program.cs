using System.Collections.Concurrent;
using System.Diagnostics;
using HaishinKit.Mixer.Outputs;
using HaishinKit.Mixer;

static void Require(bool value, string error) { if (!value) throw new IOException(error); }
async Task Wait(Func<bool> condition)
{
    for (int i = 0; i < 300; i++) { if (condition()) return; await Task.Delay(10); }
    throw new IOException("Timed out waiting for SDK camera worker");
}
var format = new VirtualCameraVideoFormat(320, 240);
var sink = new Sink(); var connector = new Connector(sink);
await using (var output = new VirtualCameraOutput(format, connector))
{
    await output.Ready;
    var pixels = Enumerable.Repeat((byte)81, format.FrameBytes).ToArray();
    output.Write(pixels); await sink.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
    Array.Clear(pixels);
    await Task.Run(() => { for (int i = 0; i < 100; i++) { pixels.AsSpan().Fill((byte)(90+i)); output.Write(pixels); } }).WaitAsync(TimeSpan.FromSeconds(2));
    Require(!sink.Release.IsSet, "Consumer was not stalled during producer writes");
    sink.Release.Set();
    await Wait(() => sink.Frames.Count >= 2);
    Require(sink.Frames.First().All(x => x == 81), "Mixer input was retained instead of copied");
    Require(sink.Frames.Last().All(x => x == 189), "Latest frame did not replace stale queued frames");
    Require(output.FramesDropped > 0, "Superseded frames were not counted");
    bool rejected = false; try { output.Write(new byte[1]); } catch (ArgumentException) { rejected = true; }
    Require(rejected, "Invalid frame size accepted");
}
Require(sink.Disposed, "Connection was not closed");
Console.WriteLine("PASS: copied frame ownership, nonblocking stalled consumer, bounded latest-frame replacement, drops and teardown");

var repeat = new Sink { RepeatLastFrame = true }; repeat.Release.Set();
await using (var output = new VirtualCameraOutput(format, new Connector(repeat)))
{
    output.Write(new byte[format.FrameBytes]);
    await Wait(() => repeat.Times.Count >= 5);
    var times = repeat.Times.Take(5).ToArray();
    Require(Stopwatch.GetElapsedTime(times[0], times[^1]).TotalMilliseconds >= 100, "Output exceeded its frame-rate limit");
}
Console.WriteLine("PASS: continuous-frame backends repeat the last frame at the configured maximum rate");

var failed = new Sink { Failure = true }; failed.Release.Set();
var broken = new VirtualCameraOutput(format, new Connector(failed));
broken.Write(new byte[format.FrameBytes]); await broken.Completion.WaitAsync(TimeSpan.FromSeconds(3));
Require(broken.LastError != null && !broken.IsConnected, "Connection error was not reported");
bool threw = false; try { broken.Write(new byte[format.FrameBytes]); } catch (IOException) { threw = true; }
Require(threw, "Permanent output error did not propagate on write");
await broken.DisposeAsync();
var unavailable = new VirtualCameraOutput(format, new FailingConnector());
try { await unavailable.Ready; throw new IOException("Open failure did not fault Ready"); } catch (InvalidOperationException) { }
await unavailable.DisposeAsync();
Console.WriteLine("PASS: asynchronous open/write failure reporting and completion");

int opened = 0, closed = 0, active = 0, maxActive = 0;
var native = new NativeVirtualCameraConnector(_ => { opened++; maxActive = Math.Max(maxActive, ++active); return opened; },
    (_, bytes) => 0, _ => { closed++; active--; });
var first = new VirtualCameraOutput(format, native); await first.Ready;
var second = new VirtualCameraOutput(format, native);
await Task.Delay(50); Require(!second.Ready.IsCompleted, "Native producer lease was not exclusive");
var cancelled = new VirtualCameraOutput(format, native); await cancelled.DisposeAsync();
Require(opened == 1 && cancelled.LastError == null, "Cancellation while waiting opened another native producer");
await first.DisposeAsync(); await second.Ready.WaitAsync(TimeSpan.FromSeconds(3)); await second.DisposeAsync();
Require(opened == 2 && closed == 2 && maxActive == 1, "Native restart overlapped producers or lost close");
first.Dispose(); second.Dispose();
bool disposed = false; try { first.Write(new byte[format.FrameBytes]); } catch (ObjectDisposedException) { disposed = true; }
Require(disposed, "Disposed output accepted frames");
Console.WriteLine("PASS: shared native ABI connector, exclusive OFF/ON lease, pending-start cancellation and idempotent disposal");

// A failed registered camera must not prevent delivery to other mixer outputs.
var mixer = new MediaMixer(format.Width, format.Height, null);
var counter = new Counter(); mixer.RegisterOutput(counter);
var cameraFailure = new Sink { Failure = true }; cameraFailure.Release.Set();
var registered = VirtualCameraOutput.Start(mixer, new Connector(cameraFailure));
var canvas = new byte[format.FrameBytes];
mixer.MixVideo([], canvas, TimeSpan.Zero);
await registered.Completion.WaitAsync(TimeSpan.FromSeconds(3));
mixer.MixVideo([], canvas, TimeSpan.FromMilliseconds(33));
await registered.DisposeAsync();
mixer.MixVideo([], canvas, TimeSpan.FromMilliseconds(66));
Require(counter.Frames == 3, "Camera failure interrupted other mixer outputs");
Console.WriteLine("PASS: mixer registration, failure isolation and automatic unregistration on disposal");

sealed class FailingConnector : IVirtualCameraConnector
{
    public IVirtualCameraConnection Open(VirtualCameraVideoFormat format, CancellationToken token) => throw new InvalidOperationException("Synthetic unavailable camera");
}
sealed class Connector(Sink sink) : IVirtualCameraConnector
{
    public IVirtualCameraConnection Open(VirtualCameraVideoFormat format, CancellationToken token) => sink;
}
sealed class Sink : IVirtualCameraConnection
{
    public bool RepeatLastFrame { get; init; }
    public bool Failure { get; init; }
    public readonly ManualResetEventSlim Release = new();
    public readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public readonly ConcurrentQueue<byte[]> Frames = new();
    public readonly ConcurrentQueue<long> Times = new();
    public bool Disposed;
    public bool Write(ReadOnlyMemory<byte> nv12, CancellationToken token)
    {
        Entered.TrySetResult(); Release.Wait(token);
        if (Failure) throw new IOException("Synthetic consumer failure");
        Frames.Enqueue(nv12.ToArray()); Times.Enqueue(Stopwatch.GetTimestamp()); return true;
    }
    public void Dispose() { Disposed = true; Release.Dispose(); }
}

sealed class Counter : IMediaMixerOutput
{
    public int Frames;
    public void OnVideo(TimeSpan time, ReadOnlySpan<byte> pixels, int width, int height) => Frames++;
    public void OnAudio(TimeSpan time, ReadOnlySpan<short> pcm, int rate) { }
}
