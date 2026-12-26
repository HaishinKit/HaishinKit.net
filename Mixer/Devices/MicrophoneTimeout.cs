using System.Runtime.InteropServices;

namespace HaishinKit.Mixer.Devices;

// Run on the capture worker after opening the device and configuring its PCM output.
internal static class MicrophoneTimeout
{
    // Enough for 4096 PCM16 stereo frames or the equivalent native conversion buffer.
    internal const int MaximumRetainedBytes = 16 * 1024;

    // CoreAudio and PipeWire transfer exactly 20 ms on success. Only a synchronous
    // mixer copy may borrow this worker's array. Public callbacks own each block.
    internal static void ReadBlocks(Action<short[]> receive, CancellationToken cancellation,
        Func<short[], bool> transfer, Action interrupt, TimeProvider? clock, CancellationToken disconnected,
        bool reuseBuffer)
    {
        void Capture(Action<short[]> deliver)
        {
            var scratch = reuseBuffer ? new short[960 * 2] : null;
            while (!cancellation.IsCancellationRequested && !disconnected.IsCancellationRequested)
            {
                var pcm = scratch ?? new short[960 * 2];
                if (!transfer(pcm) || cancellation.IsCancellationRequested || disconnected.IsCancellationRequested) return;
                deliver(pcm);
            }
        }

        if (clock == null) Capture(receive);
        else Read(receive, cancellation, Capture, interrupt, clock, disconnected);
    }

    internal static void Read(Action<short[]> receive, CancellationToken cancellation,
        Action<Action<short[]>> read, Action interrupt, TimeProvider clock, CancellationToken disconnected = default) =>
        ReadCore(receive, cancellation, read, interrupt, clock, static pcm => pcm.Length != 0, disconnected);

    // Variable-size transfers borrow just the valid prefix of the worker's storage.
    internal static void ReadCore<T>(Action<T> receive, CancellationToken cancellation,
        Action<Action<T>> read, Action interrupt, TimeProvider clock, Func<T, bool> hasData,
        CancellationToken disconnected = default) where T : allows ref struct
    {
        Exception? interruptError = null;
        var deadline = new CaptureReadDeadline(clock, cancellation, () =>
        {
            // Never let an interrupt failure escape a timer thread. Report it on the worker.
            try { interrupt(); }
            catch (Exception error) { interruptError = error; }
        }, disconnected);

        void Deliver(T pcm)
        {
            bool arrived = hasData(pcm);
            if (deadline.CheckArrival(arrived) != CaptureReadDeadline.Arrival.OnTime)
                throw new OperationCanceledException();
            if (!arrived) return;
            receive(pcm);
            deadline.Arm(true);
        }

        try
        {
            deadline.Arm(false);
            read(Deliver);
        }
        catch (Exception error) when (error is OperationCanceledException or COMException)
        {
            // A timed-out native read can return normally or throw during shutdown.
            if (!deadline.Expired) throw;
        }
        finally { deadline.Dispose(); }
        cancellation.ThrowIfCancellationRequested();
        disconnected.ThrowIfCancellationRequested();
        if (deadline.Expired) throw new TimeoutException(deadline.Received
            ? "The selected microphone stopped producing audio. Check the device and select it again."
            : "The selected microphone produced no audio. Check device availability and microphone permissions.", interruptError);
    }
}
