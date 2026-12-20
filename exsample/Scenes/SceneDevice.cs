using HaishinKit.Mixer.Devices;
using HaishinKit.Mixer.Screens;

namespace RtmpMonitor;

// Only the UI switches devices. A new selection invalidates the old callbacks immediately.
internal sealed class SceneDevice
{
    private readonly SemaphoreSlim gate = new(1);
    private MediaDeviceSession? session;
    private int generation;
    private volatile Feed? feed;

    public ScreenFrame? Frame => feed?.Frame;

    public async Task SwitchAsync(MediaDevice? device, Action? failed)
    {
        int attempt = ++generation;
        feed = null;
        await gate.WaitAsync();
        try
        {
            if (attempt != generation) return;
            if (session != null) await session.DisposeAsync();
            session = null;
            if (attempt != generation || device == null) return;
            var current = new Feed();
            session = device.Kind switch
            {
#if WINDOWS
                MediaDeviceKind.Camera => MediaDeviceSession.Camera(frame => current.Frame = frame, 1280, 720),
#else
                MediaDeviceKind.Camera => MediaDeviceSession.Camera(frame => current.Frame = frame),
#endif
                MediaDeviceKind.Screen => MediaDeviceSession.Screen(frame => current.Frame = frame),
                _ => MediaDeviceSession.Microphone(current.Add)
            };
            await session.SwitchAsync(device);
            if (attempt != generation) return;
            feed = current;
            _ = ObserveAsync(session.Completion, attempt, failed);
        }
        catch (Exception) { if (attempt == generation) failed?.Invoke(); }
        finally { gate.Release(); }
    }

    private async Task ObserveAsync(Task completion, int attempt, Action? failed)
    {
        try { await completion; }
        catch (Exception) { /* Surface device loss through the same UI state as end of capture. */ }
        if (attempt != generation) return;
        feed = null;
        failed?.Invoke();
    }

    public void Read(Span<short> stereo)
    {
        if (feed is { } current) current.Read(stereo);
        else stereo.Clear();
    }

    private sealed class Feed
    {
        public volatile ScreenFrame? Frame;
        private readonly short[] buffer = new short[4800 * 2]; // Keep at most 100 ms of stereo PCM.
        private int count;

        public void Add(short[] samples)
        {
            lock (buffer)
            {
                int incoming = Math.Min(samples.Length, buffer.Length);
                int keep = Math.Min(count, buffer.Length - incoming);
                if (keep < count) Array.Copy(buffer, count - keep, buffer, 0, keep);
                samples.AsSpan(samples.Length - incoming).CopyTo(buffer.AsSpan(keep));
                count = keep + incoming;
            }
        }

        public void Read(Span<short> stereo)
        {
            lock (buffer)
            {
                int take = Math.Min(stereo.Length, count);
                buffer.AsSpan(0, take).CopyTo(stereo);
                stereo[take..].Clear();
                count -= take;
                Array.Copy(buffer, take, buffer, 0, count);
            }
        }
    }
}
