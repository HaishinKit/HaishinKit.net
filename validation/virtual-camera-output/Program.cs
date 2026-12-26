using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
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
    await Task.Run(() =>
    {
        for (int i = 0; i < 100; i++)
        {
            pixels.AsSpan().Fill((byte)(90 + i));
            Require(output.Write(pixels), "A stalled consumer blocked the producer");
        }
        Array.Clear(pixels);
    }).WaitAsync(TimeSpan.FromSeconds(2));
    Require(!sink.Release.IsSet, "Consumer was not stalled during producer writes");
    sink.Release.Set();
    await Wait(() => output.FramesWritten == 2);
    pixels.AsSpan().Fill(42);
    Require(output.Write(pixels), "Fresh frame was not accepted after the stall");
    await Wait(() => output.FramesWritten == 3);
    var frames = sink.Frames.ToArray();
    Require(frames[0].Pixels.All(x => x == 81), "Consumer frame was overwritten during Write");
    Require(frames[1].Pixels.All(x => x == 189), "Latest input was not copied or did not replace stale queued frames");
    Require(frames[2].Pixels.All(x => x == 42), "Reused buffer did not receive the next frame");
    Require(frames[0].Buffer != frames[1].Buffer && frames[2].Buffer == frames[0].Buffer,
        "Fresh frames did not alternate between two reusable buffers");
    Require(output.FramesDropped == 99, "Superseded frames were not counted exactly once");
    bool rejected = false; try { output.Write(new byte[1]); } catch (ArgumentException) { rejected = true; }
    Require(rejected, "Invalid frame size accepted");
}
Require(sink.Disposed, "Connection was not closed");
Console.WriteLine("PASS: copied frame ownership, stalled consumer, two alternating buffers, latest-frame replacement, drops and teardown");

var repeat = new Sink { RepeatLastFrame = true, RejectFirstFrame = true }; repeat.Release.Set();
await using (var output = new VirtualCameraOutput(format, new Connector(repeat)))
{
    output.Write(Enumerable.Repeat((byte)73, format.FrameBytes).ToArray());
    await Wait(() => output.FramesWritten >= 4);
    var frames = repeat.Frames.Take(5).ToArray();
    Require(output.FramesDropped == 1, "Backpressure was not counted as one drop");
    Require(frames.All(frame => frame.Buffer == frames[0].Buffer && frame.Pixels.All(x => x == 73)),
        "Repeated frames did not reuse the current buffer after backpressure");
    Require(Stopwatch.GetElapsedTime(frames[0].Time, frames[^1].Time).TotalMilliseconds >= 100, "Output exceeded its frame-rate limit");
}
Console.WriteLine("PASS: continuous-frame backends repeat the last buffer after backpressure at the configured maximum rate");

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

// Direct callers can retry immediately after a failed open or close, sharing the same producer lease.
using (var lease = new SemaphoreSlim(1, 1))
using (var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
{
    var openFailure = new IOException("Synthetic open failure");
    var closeFailure = new IOException("Synthetic close failure");
    int attempts = 0, closes = 0, writeResult = 0;
    var backend = new NativeVirtualCameraConnector(_ =>
    {
        Require(lease.CurrentCount == 0, "Open ran without the lease");
        if (++attempts == 1) throw openFailure;
        return attempts;
    }, (_, _) => writeResult, _ =>
    {
        Require(lease.CurrentCount == 0, "Released the lease before close");
        if (++closes == 1) throw closeFailure;
    }, lease);
    try { backend.Open(format, deadline.Token); throw new IOException("Lost the open failure"); }
    catch (IOException e) when (e == openFailure) { }
    Require(lease.CurrentCount == 1 && closes == 0, "Failed open leaked a lease or closed an invalid handle");
    var previous = backend.Open(format, deadline.Token);
    try { backend.Open(format, new CancellationToken(true)); throw new IOException("Cancelled open succeeded"); }
    catch (OperationCanceledException) { }
    Require(lease.CurrentCount == 0 && attempts == 2, "Cancelled open disturbed the active producer");
    try { previous.Dispose(); throw new IOException("Lost the close failure"); }
    catch (IOException e) when (e == closeFailure) { }
    Require(lease.CurrentCount == 1, "Failed close leaked the lease");
    using (var replacement = backend.Open(format, deadline.Token))
    {
        previous.Dispose();
        Require(lease.CurrentCount == 0 && closes == 1, "Repeated dispose released another producer's lease");
        var pixels = new byte[format.FrameBytes];
        try { previous.Write(pixels, deadline.Token); throw new IOException("Write after close succeeded"); }
        catch (ObjectDisposedException) { }
        Require(replacement.Write(pixels, deadline.Token), "Native success was reported as a drop");
        writeResult = 1;
        Require(!replacement.Write(pixels, deadline.Token), "Native backpressure was ignored");
        writeResult = -1;
        try { replacement.Write(pixels, deadline.Token); throw new InvalidOperationException("Native write failure was lost"); }
        catch (IOException) { }
        Require(lease.CurrentCount == 0, "Write failure released a live connection");
    }
    Require(lease.CurrentCount == 1 && closes == 2, "Replacement did not close exactly once");
}
Console.WriteLine("PASS: native open and close exceptions, cancelled acquisition, immediate lease reuse and write results");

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

// Keep close blocked until we have checked both the non-joining and the joining stop contracts.
foreach (bool sync in new[] { true, false })
{
    var timeout = TimeSpan.FromSeconds(5);
    using var lease = new SemaphoreSlim(1, 1);
    using var release = new ManualResetEventSlim();
    var closing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var closeFailure = new IOException("Synthetic close failure");
    int closes = 0;
    var backend = new NativeVirtualCameraConnector(_ => 1, (_, _) => 0, _ =>
    {
        closes++;
        closing.SetResult();
        if (!release.Wait(timeout)) throw new TimeoutException("Close was never released");
        if (sync) throw closeFailure;
    }, lease);
    var throwing = new ThrowingCancellation(backend);
    var output = VirtualCameraOutput.Start(mixer, throwing);
    await output.Ready.WaitAsync(timeout);
    var handle = throwing.Token.WaitHandle.SafeWaitHandle;
    // Register before Dispose. A synchronous Completion observer must not block
    // the cleanup it is joining behind itself on the same worker.
    var joined = output.Completion.ContinueWith(_ => output.DisposeAsync().AsTask().Wait(timeout),
        CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    Task stopping, repeated;
    try
    {
        if (sync)
        {
            try { output.Dispose(); throw new IOException("Dispose lost the cancellation failure"); }
            catch (AggregateException e) when (e.InnerExceptions is [var failure] && failure == throwing.Failure) { }
            stopping = output.Completion;
        }
        else stopping = output.DisposeAsync().AsTask();
        await closing.Task.WaitAsync(timeout);
        repeated = output.DisposeAsync().AsTask();
        Require(!stopping.IsCompleted && !repeated.IsCompleted, "Stop completed before close finished");
        Require(!handle.IsClosed && lease.CurrentCount == 0, "Shutdown released resources during close");
    }
    finally { release.Set(); }
    Require(await joined.WaitAsync(timeout + timeout), "Completion observer blocked virtual camera cleanup");
    if (!sync)
    {
        try { await stopping.WaitAsync(timeout); throw new IOException("DisposeAsync lost the cancellation failure"); }
        catch (AggregateException e) when (e.InnerExceptions is [var failure] && failure == throwing.Failure) { }
    }
    await repeated.WaitAsync(timeout);
    Require(handle.IsClosed && lease.CurrentCount == 1 && closes == 1, "Shutdown leaked the token or connection");
    Require(output.Completion.IsCompletedSuccessfully && !output.IsConnected &&
        output.LastError == (sync ? closeFailure : null), "Cancellation failure obscured the worker result");
    output.Dispose();
}
Console.WriteLine("PASS: throwing cancellation callbacks, concurrent disposal, native close and release");

sealed class ThrowingCancellation(IVirtualCameraConnector backend) : IVirtualCameraConnector
{
    public readonly InvalidOperationException Failure = new("Synthetic stop failure");
    public CancellationToken Token { get; private set; }
    public IVirtualCameraConnection Open(VirtualCameraVideoFormat format, CancellationToken token)
    {
        Token = token;
        token.Register(() => throw Failure);
        return backend.Open(format, token);
    }
}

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
    // Compare buffer identities without retaining the worker's memory beyond Write.
    readonly ConditionalWeakTable<byte[], object> identities = new();
    public bool RepeatLastFrame { get; init; }
    public bool RejectFirstFrame { get; init; }
    public bool Failure { get; init; }
    public readonly ManualResetEventSlim Release = new();
    public readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public readonly ConcurrentQueue<(byte[] Pixels, object Buffer, long Time)> Frames = new();
    public bool Disposed;
    public bool Write(ReadOnlyMemory<byte> nv12, CancellationToken token)
    {
        Entered.TrySetResult(); Release.Wait(token);
        if (Failure) throw new IOException("Synthetic consumer failure");
        if (!MemoryMarshal.TryGetArray(nv12, out var segment)) throw new IOException("Expected array-backed camera frame");
        Frames.Enqueue((nv12.ToArray(), identities.GetOrCreateValue(segment.Array!), Stopwatch.GetTimestamp()));
        return !RejectFirstFrame || Frames.Count > 1;
    }
    public void Dispose() { Disposed = true; Release.Dispose(); }
}

sealed class Counter : IMediaMixerOutput
{
    public int Frames;
    public void OnVideo(TimeSpan time, ReadOnlySpan<byte> pixels, int width, int height) => Frames++;
    public void OnAudio(TimeSpan time, ReadOnlySpan<short> pcm, int rate) { }
}
