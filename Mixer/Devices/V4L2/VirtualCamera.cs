using HaishinKit.Mixer.Audio;
using HaishinKit.Mixer.Outputs;

namespace HaishinKit.Mixer.Devices;

/// <summary>Publishes timed mixer frames to a Linux v4l2loopback output. Audio is ignored.</summary>
/// <remarks>This compatibility API writes synchronously and reports counters immediately.
/// Use <see cref="VirtualCameraOutput"/> with <see cref="V4L2VirtualCameraConnector"/> for worker delivery.</remarks>
public sealed class VirtualCamera : IFormattedMediaMixerOutput, IDisposable
{
    private readonly MediaMixer mixer;
    private readonly V4L2VirtualCameraConnector.Connection connection;
    private bool disposed;
    private readonly object gate = new();
    private long written, dropped;
    private IOException? error;

    private VirtualCamera(MediaMixer mixer, MediaDevice device, V4L2VirtualCameraConnector.Connection connection)
    {
        this.mixer = mixer;
        Device = device;
        this.connection = connection;
    }

    public MediaDevice Device { get; }
    public long FramesWritten => Interlocked.Read(ref written);
    public long FramesDropped => Interlocked.Read(ref dropped);

    /// <summary>A permanent write failure stops this output without interrupting other mixer outputs.</summary>
    public IOException? LastError => Volatile.Read(ref error);

    /// <summary>Lists writable loopback nodes. Start negotiates the specific NV12 format and dimensions.</summary>
    public static IReadOnlyList<MediaDevice> ListDevices() => V4L2VirtualCameraConnector.ListDevices();

    /// <summary>Registers a nonblocking NV12 output until disposed. Busy devices drop frames.</summary>
    public static VirtualCamera Start(MediaMixer mixer, MediaDevice device)
    {
        V4L2VirtualCameraConnector.RequireLinux();
        ArgumentNullException.ThrowIfNull(mixer);
        var connection = new V4L2VirtualCameraConnector(device).Open(mixer.Width, mixer.Height, CancellationToken.None);
        try
        {
            var camera = new VirtualCamera(mixer, device, connection);
            mixer.RegisterOutput(camera);
            return camera;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    void IMediaMixerOutput.OnVideo(TimeSpan presentationTime, ReadOnlySpan<byte> nv12, int width, int height)
    {
        if (width != mixer.Width || height != mixer.Height || nv12.Length != mixer.VideoFrameBytes)
            throw new ArgumentException("Expected one NV12 frame matching the mixer.", nameof(nv12));

        if (!Monitor.TryEnter(gate))
        {
            Interlocked.Increment(ref dropped);
            return;
        }
        try
        {
            if (disposed) return;
            if (connection.WriteFrame(nv12)) Interlocked.Increment(ref written);
            else Interlocked.Increment(ref dropped);
        }
        catch (IOException failure)
        {
            Interlocked.Increment(ref dropped);
            Volatile.Write(ref error, failure);
            Dispose();
        }
        finally
        {
            Monitor.Exit(gate);
        }
    }

    void IFormattedMediaMixerOutput.OnAudio(TimeSpan presentationTime, ReadOnlySpan<short> samples, MixerAudioFormat format) { }

    public void Dispose()
    {
        mixer.UnregisterOutput(this);
        lock (gate)
        {
            disposed = true;
            connection.Dispose();
        }
    }
}
