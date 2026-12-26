using System.Diagnostics;
using HaishinKit.Mixer.Audio;

namespace HaishinKit.Mixer.Outputs;

/// <summary>Tightly packed limited-range BT.601 NV12 input supplied by the mixer.</summary>
public sealed record VirtualCameraVideoFormat
{
    public int Width { get; }
    public int Height { get; }
    public int FrameRate { get; }
    public int FrameBytes => checked(Width * Height * 3 / 2);
    public VirtualCameraVideoFormat(int width, int height, int frameRate = 30)
    {
        if (width < 2 || height < 2 || width > 4096 || height > 4096 || ((width | height) & 1) != 0 ||
            (long)width * height > 3840 * 2160) throw new ArgumentOutOfRangeException(nameof(width));
        if (frameRate is < 1 or > 60) throw new ArgumentOutOfRangeException(nameof(frameRate));
        Width = width; Height = height; FrameRate = frameRate;
    }
}

/// <summary>Opens a host-configured output endpoint on the SDK's worker, never on the mixer.</summary>
public interface IVirtualCameraConnector
{
    IVirtualCameraConnection Open(VirtualCameraVideoFormat format, CancellationToken cancellationToken);
}

/// <summary>A connection owned exclusively by the output worker.</summary>
public interface IVirtualCameraConnection : IDisposable
{
    bool RepeatLastFrame { get; }
    /// <summary>Consumes a worker-owned frame synchronously. Do not retain its memory. False means backpressure.</summary>
    bool Write(ReadOnlyMemory<byte> nv12, CancellationToken cancellationToken);
}

/// <summary>Nonblocking latest-frame output shared by Linux V4L2, macOS native bridges and Windows pipe sources.</summary>
public sealed class VirtualCameraOutput : IFormattedMediaMixerOutput, IDisposable, IAsyncDisposable
{
    readonly object gate = new();
    readonly AutoResetEvent wake = new(false);
    readonly CancellationTokenSource stop = new();
    readonly Task worker;
    byte[] latest;
    readonly TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly TaskCompletionSource released = new(TaskCreationOptions.RunContinuationsAsynchronously);
    int remainingUsers = 2; // The worker and the first caller of Dispose.
    bool fresh;
    int disposed, connected;
    long written, dropped;
    Exception? error;
    MediaMixer? mixer;
    public VirtualCameraVideoFormat Format { get; }
    public Task Ready => ready.Task;
    public Task Completion => worker;
    public bool IsConnected => Volatile.Read(ref connected) != 0;
    public Exception? LastError => Volatile.Read(ref error);
    public long FramesWritten => Interlocked.Read(ref written);
    public long FramesDropped => Interlocked.Read(ref dropped);

    public VirtualCameraOutput(VirtualCameraVideoFormat format, IVirtualCameraConnector connector)
    {
        ArgumentNullException.ThrowIfNull(format); ArgumentNullException.ThrowIfNull(connector);
        Format = format; latest = new byte[format.FrameBytes];
        worker = Task.Factory.StartNew(() => Run(connector), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }
    public static VirtualCameraOutput Start(MediaMixer mixer, IVirtualCameraConnector connector, int frameRate = 30)
    {
        ArgumentNullException.ThrowIfNull(mixer);
        var output = new VirtualCameraOutput(new(mixer.Width, mixer.Height, frameRate), connector) { mixer = mixer };
        mixer.RegisterOutput(output); return output;
    }
    /// <summary>Copies or drops a complete frame immediately; consumer I/O stays on the worker.</summary>
    public bool Write(ReadOnlySpan<byte> nv12)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        if (LastError is { } failure) throw new IOException("Virtual camera output failed.", failure);
        if (nv12.Length != Format.FrameBytes) throw new ArgumentException("Unexpected NV12 frame size.", nameof(nv12));
        if (!Monitor.TryEnter(gate)) { Interlocked.Increment(ref dropped); return false; }
        try
        {
            ObjectDisposedException.ThrowIf(disposed != 0, this);
            if (fresh) Interlocked.Increment(ref dropped);
            nv12.CopyTo(latest); fresh = true; wake.Set(); return true;
        }
        finally { Monitor.Exit(gate); }
    }
    void Run(IVirtualCameraConnector connector)
    {
        var token = stop.Token;
        try
        {
            using var connection = connector.Open(Format, token);
            token.ThrowIfCancellationRequested();
            Volatile.Write(ref connected, 1); ready.TrySetResult();
            var pixels = new byte[Format.FrameBytes]; bool haveFrame = false;
            long last = 0;
            WaitHandle[] waits = [token.WaitHandle, wake];
            while (true)
            {
                if (!haveFrame || !connection.RepeatLastFrame)
                    if (WaitHandle.WaitAny(waits) == 0) break;
                token.ThrowIfCancellationRequested();
                if (last != 0)
                {
                    var delay = TimeSpan.FromSeconds(1d / Format.FrameRate) - Stopwatch.GetElapsedTime(last);
                    if (delay > TimeSpan.Zero && token.WaitHandle.WaitOne(delay)) break;
                }
                lock (gate)
                {
                    if (disposed != 0) break;
                    if (fresh)
                    {
                        // Only return the previous buffer to producers once the synchronous write has finished.
                        (latest, pixels) = (pixels, latest);
                        fresh = false;
                        haveFrame = true;
                    }
                    else if (!haveFrame || !connection.RepeatLastFrame) continue;
                }
                if (connection.Write(pixels, token)) Interlocked.Increment(ref written);
                else Interlocked.Increment(ref dropped);
                last = Stopwatch.GetTimestamp();
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { ready.TrySetCanceled(); }
        catch (Exception failure) { Volatile.Write(ref error, failure); ready.TrySetException(failure); _ = ready.Task.Exception; }
        finally
        {
            Volatile.Write(ref connected, 0);
            ReleaseWaitHandles();
        }
    }
    void IMediaMixerOutput.OnVideo(TimeSpan time, ReadOnlySpan<byte> nv12, int width, int height)
    {
        if (width != Format.Width || height != Format.Height) throw new ArgumentException("Unexpected mixer dimensions.");
        if (Volatile.Read(ref disposed) != 0 || LastError != null) return;
        try { Write(nv12); }
        catch (IOException) when (LastError != null) { }
        catch (ObjectDisposedException) when (Volatile.Read(ref disposed) != 0) { }
    }
    void IFormattedMediaMixerOutput.OnAudio(TimeSpan time, ReadOnlySpan<short> pcm, MixerAudioFormat format) { }
    /// <summary>Detaches the output and requests cancellation without waiting for the worker.</summary>
    /// <exception cref="AggregateException">A cancellation callback failed. Cleanup still runs.</exception>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        mixer?.UnregisterOutput(this);
        mixer = null;
        // The worker waits on the token's handle, which is signalled before callbacks run.
        try { stop.Cancel(); }
        finally { ReleaseWaitHandles(); }
    }
    void ReleaseWaitHandles()
    {
        // The last of Run and Cancel to finish releases the handles directly.
        // A synchronous Completion observer may itself be waiting for cleanup.
        if (Interlocked.Decrement(ref remainingUsers) != 0) return;
        // A writer already inside the gate may still signal wake.
        lock (gate) wake.Dispose();
        stop.Dispose();
        released.SetResult();
    }
    /// <summary>Stops the worker and waits for cleanup, including when another caller requested the stop.</summary>
    /// <exception cref="AggregateException">A cancellation callback failed during this call. Cleanup has finished.</exception>
    public async ValueTask DisposeAsync()
    {
        try { Dispose(); }
        finally
        {
            await worker.ConfigureAwait(false);
            await released.Task.ConfigureAwait(false);
        }
    }
}
