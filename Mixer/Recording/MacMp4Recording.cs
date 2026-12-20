using System.Runtime.InteropServices;
using HaishinKit.Mixer.Audio;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace HaishinKit.Mixer.Recording;

/// <summary>Records timestamped SDR NV12 video and optional 48 kHz stereo PCM16 as H.264/AAC MP4 on macOS.</summary>
/// <remarks>Create, write and dispose on one worker thread. Supply nonnegative, increasing video timestamps
/// and nonoverlapping audio timestamps on a shared clock starting at zero. Interleave video/audio callbacks.
/// Inputs are copied into bounded queues before returning (up to two seconds per track, video also capped at 64 MiB
/// except for a minimum of two frames). A full queue waits up to 10 seconds, then fails rather than dropping media.
/// Dispose finalizes a healthy recording synchronously (up to 30 seconds); every enabled track must have samples.
/// The destination must not exist. Failed or abandoned recordings remove their temporary file instead of publishing it.
/// Requires the architecture-matched libhkmp4.dylib and macOS 27.2 or later. Does not own or register with a mixer.</remarks>
public sealed class MacMp4Recording : IFormattedMediaMixerOutput, IDisposable, IAbortableRecording
{
    bool saved;
    bool IAbortableRecording.Saved => saved;
    void IAbortableRecording.Abort() => failed = true;

    void IFormattedMediaMixerOutput.OnAudio(TimeSpan time, ReadOnlySpan<short> pcm, MixerAudioFormat format)
    {
        if (format.Channels != 2) throw new ArgumentException("AVAssetWriter requires stereo PCM.");
        OnAudio(time, pcm, format.SampleRate);
    }

    private const string Library = "hkmp4";
    private readonly int thread = Environment.CurrentManagedThreadId;
    private readonly int width, height;
    private readonly bool includeAudio;
    private readonly RecordingHandle handle;
    private readonly byte[] error = new byte[2048];
    private bool failed, disposed;

    internal static void ValidateEncoding(int width, int height, int frameRate, int videoBitrate, int audioBitrate)
    {
        if (width is < 2 or > 4096 || height is < 2 or > 4096 || (width & 1) != 0 || (height & 1) != 0)
            throw new ArgumentException("Expected even dimensions from 2 through 4096.");
        if (frameRate is < 1 or > 240) throw new ArgumentOutOfRangeException(nameof(frameRate));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(videoBitrate);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(audioBitrate);
    }

    /// <summary>Creates a new MP4 recorder. Video encoding uses AVAssetWriter; audio, when enabled, is AAC-LC.</summary>
    /// <param name="path">New destination file; its parent directory must exist.</param>
    /// <param name="width">Even video width, 2–4096 pixels.</param>
    /// <param name="height">Even video height, 2–4096 pixels.</param>
    /// <param name="frameRate">Expected video rate, 1–240 frames per second.</param>
    /// <param name="videoBitrate">Positive target H.264 bitrate in bits per second.</param>
    /// <param name="audioBitrate">Positive target AAC bitrate in bits per second.</param>
    /// <param name="includeAudio">False creates a video-only MP4 with no audio track.</param>
    /// <exception cref="PlatformNotSupportedException">The host is not macOS 27.2 or later.</exception>
    /// <exception cref="ArgumentException">The path, dimensions, rate or bitrate is invalid.</exception>
    /// <exception cref="IOException">The destination exists or AVAssetWriter cannot initialize.</exception>
    public MacMp4Recording(string path, int width, int height, int frameRate = 30,
        int videoBitrate = 1_800_000, int audioBitrate = 128_000, bool includeAudio = true)
    {
        if (!OperatingSystem.IsMacOSVersionAtLeast(27, 2)) throw new PlatformNotSupportedException("MP4 recording requires macOS 27.2+.");
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ValidateEncoding(width, height, frameRate, videoBitrate, audioBitrate);
        this.width = width; this.height = height; this.includeAudio = includeAudio;
        Check(Open(Path.GetFullPath(path), width, height, frameRate, videoBitrate, audioBitrate,
            includeAudio ? 1 : 0, out nint raw, error, error.Length));
        handle = new RecordingHandle(raw);
        if (handle.IsInvalid) throw new IOException("AVAssetWriter did not create a recording.");
    }

    /// <summary>Copies one packed limited-range BT.601 NV12 frame with a strictly increasing nonnegative timestamp.</summary>
    /// <param name="presentationTime">Timestamp in the recording's shared timeline.</param>
    /// <param name="nv12">Exactly width × height × 3 / 2 bytes.</param>
    /// <param name="width">The configured width in pixels.</param>
    /// <param name="height">The configured height in pixels.</param>
    public unsafe void OnVideo(TimeSpan presentationTime, ReadOnlySpan<byte> nv12, int width, int height)
    {
        Guard();
        if (width != this.width || height != this.height || nv12.Length != width * height * 3 / 2 || presentationTime < TimeSpan.Zero)
            throw new ArgumentException("Expected the configured NV12 geometry and a nonnegative timestamp.");
        fixed (byte* data = nv12) Write(Video(handle, data, presentationTime.Ticks, error, error.Length));
    }

    /// <summary>Copies interleaved stereo PCM16. Enabled audio is required; overlapping timestamps are rejected.</summary>
    /// <param name="presentationTime">Time of the first sample on the shared timeline.</param>
    /// <param name="stereo">Between 1 and 48000 frames, two interleaved samples per frame.</param>
    /// <param name="sampleRate">Must be 48000 Hz.</param>
    public unsafe void OnAudio(TimeSpan presentationTime, ReadOnlySpan<short> stereo, int sampleRate)
    {
        Guard();
        if (!includeAudio) throw new InvalidOperationException("This recording has no audio track.");
        if (sampleRate != 48000 || stereo.Length is < 2 or > 96000 || (stereo.Length & 1) != 0 || presentationTime < TimeSpan.Zero)
            throw new ArgumentException("Expected 1–48000 stereo PCM16 frames at 48 kHz with a nonnegative timestamp.");
        fixed (short* data = stereo) Write(Audio(handle, data, stereo.Length / 2, presentationTime.Ticks, error, error.Length));
    }

    private void Guard()
    {
        if (Environment.CurrentManagedThreadId != thread) throw new InvalidOperationException("Use the recorder on its owning thread.");
        ObjectDisposedException.ThrowIf(disposed, this);
        if (failed) throw new InvalidOperationException("The recording has failed.");
    }
    private void Write(int result)
    {
        if (result == 0) return;
        failed = true;
        Check(result);
    }
    private void Check(int result)
    {
        if (result == 0) return;
        int length = Array.IndexOf(error, (byte)0);
        throw new IOException("MP4 recording failed: " + Encoding.UTF8.GetString(error, 0, length >= 0 ? length : error.Length));
    }

    /// <summary>Finalizes all selected tracks and publishes the new file, or discards a failed recording.</summary>
    /// <exception cref="IOException">Finalization fails, times out or an enabled track has no samples.</exception>
    public void Dispose()
    {
        if (disposed) return;
        if (Environment.CurrentManagedThreadId != thread) throw new InvalidOperationException("Dispose the recorder on its owning thread.");
        disposed = true;
        try
        {
            if (!failed)
            {
                Check(Finish(handle, error, error.Length));
                saved = true;
            }
        }
        finally { handle.Dispose(); }
    }

    private sealed class RecordingHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        internal RecordingHandle(nint raw) : base(true) { SetHandle(raw); }
        // Native release cancels unfinished recordings; it never finalizes on the GC thread.
        protected override bool ReleaseHandle() { Release(handle); return true; }
    }

    [DllImport(Library, EntryPoint = "hk_mp4_open")]
    private static extern int Open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int width, int height,
        int fps, int videoBitrate, int audioBitrate, int audio, out nint handle, [Out] byte[] error, int capacity);
    [DllImport(Library, EntryPoint = "hk_mp4_video")]
    private static extern unsafe int Video(RecordingHandle handle, byte* pixels, long pts, [Out] byte[] error, int capacity);
    [DllImport(Library, EntryPoint = "hk_mp4_audio")]
    private static extern unsafe int Audio(RecordingHandle handle, short* samples, int frames, long pts, [Out] byte[] error, int capacity);
    [DllImport(Library, EntryPoint = "hk_mp4_finish")]
    private static extern int Finish(RecordingHandle handle, [Out] byte[] error, int capacity);
    [DllImport(Library, EntryPoint = "hk_mp4_release")]
    private static extern void Release(nint handle);
}
