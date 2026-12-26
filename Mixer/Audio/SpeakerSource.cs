using System.Runtime.ExceptionServices;

namespace HaishinKit.Mixer.Audio;

// A blocking PCM provider must not prevent the device owner from servicing its
// native stream. Request exactly one block at a time, with no per-block tasks.
internal sealed class SpeakerSource : IDisposable
{
    readonly CancellationTokenSource stop = new();
    readonly AutoResetEvent request = new(false), ready = new(false);
    readonly WaitHandle[] waits;
    readonly CancellationToken cancellation;
    readonly int intervalMilliseconds;
    readonly Action poll;
    readonly Task worker;
    short[]? samples;
    ExceptionDispatchInfo? failure;

    // Providers supply complete stereo frames. Each backend chooses its own native write size.
    internal static void ValidateBlock(short[]? samples, string provider)
    {
        if (samples is null || samples.Length == 0 || (samples.Length & 1) != 0)
            throw new ArgumentException("Expected non-empty interleaved stereo PCM16.", provider);
    }

    // CancelAsync marks the session before the provider or native device is notified.
    static bool Stopped(CancellationToken session, CancellationToken provider) =>
        session.IsCancellationRequested || provider.IsCancellationRequested;

    // Playback can finish before CancelAsync reaches the provider. Keep that
    // notification on the session's dispatch path, including callback errors.
    internal static IDisposable LinkDevice(CancellationToken session, bool playback, out CancellationTokenSource device)
    {
        if (!playback || !session.CanBeCanceled)
            return device = CancellationTokenSource.CreateLinkedTokenSource(session);
        device = new();
        return new PlaybackLink(session, device);
    }

    private sealed class PlaybackLink : IDisposable
    {
        readonly CancellationToken session;
        readonly CancellationTokenSource device;
        readonly CancellationTokenRegistration registration;
        int owners = 2; // The stream and the parent's cancellation callback.

        internal PlaybackLink(CancellationToken session, CancellationTokenSource device)
        {
            this.session = session;
            this.device = device;
            registration = session.UnsafeRegister(static state => ((PlaybackLink)state!).Cancel(), this);
        }

        void Cancel()
        {
            try { device.Cancel(); }
            finally { Release(); }
        }

        void Release()
        {
            if (Interlocked.Decrement(ref owners) == 0) device.Dispose();
        }

        public void Dispose()
        {
            // Never wait for a parent callback that may itself be waiting for Play.
            if (!session.IsCancellationRequested && registration.Unregister()) Release();
            Release();
        }
    }

    // Native close joins disconnect calls, but provider callbacks must run outside
    // the native lock. Keep the first dispatch even if the bridge signals again.
    internal sealed class DeviceDisconnect(CancellationToken session, bool playback, CancellationTokenSource device)
    {
        int notified;
        volatile Task notification = Task.CompletedTask;

        internal CancellationToken Token => device.Token;
        bool PlaybackFailed => playback && Volatile.Read(ref notified) != 0;

        internal void Notify()
        {
            // A stop already in progress owns the provider callbacks and their errors.
            if (playback && session.IsCancellationRequested) return;
            if (Interlocked.Exchange(ref notified, 1) == 0) notification = device.CancelAsync();
        }

        internal void WaitAfterClose()
        {
            // Only a playback disconnect has a primary speaker failure to preserve.
            try { notification.GetAwaiter().GetResult(); }
            catch (AggregateException) when (playback) { }
        }

        internal void ThrowDisconnected(string message)
        {
            // A later session stop cannot undo a speaker failure during shutdown.
            if (!PlaybackFailed) session.ThrowIfCancellationRequested();
            throw new IOException(message);
        }

        // CoreAudio and PipeWire can block on the device owner thread. Offsets
        // count interleaved samples but native write lengths count stereo frames.
        internal void RunBlocking(Func<CancellationToken, short[]> next, string backend,
            Func<short[], int, int, int, int> write, int maxFrames = int.MaxValue)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxFrames);
            int timeoutMs = SpeakerWriteTimeout.Milliseconds;
            var token = Token;
            while (!Stopped(session, token))
            {
                short[] pcm;
                // A disconnect can interrupt a pending provider. Leave native write
                // errors and provider failures on an explicit stop intact.
                try { pcm = next(token); }
                catch (Exception error) when (PlaybackFailed && error is IOException or OperationCanceledException) { return; }
                if (Stopped(session, token)) return;
                ValidateBlock(pcm, nameof(next));
                for (int offset = 0; offset < pcm.Length && !Stopped(session, token);)
                {
                    int frames = Math.Min(maxFrames, (pcm.Length - offset) / 2);
                    int result;
                    try { result = write(pcm, offset, frames, timeoutMs); }
                    catch (EntryPointNotFoundException) when (timeoutMs != 0)
                    {
                        // Recheck stop before retrying this chunk on an older bridge.
                        timeoutMs = 0;
                        continue;
                    }
                    if (!SpeakerWriteTimeout.CheckTransfer(result, backend, session, token)) return;
                    offset += frames * 2;
                }
            }
        }
    }

    internal SpeakerSource(Func<CancellationToken, short[]> next, CancellationToken cancellation,
        int intervalMilliseconds, Action poll)
    {
        this.cancellation = cancellation;
        this.intervalMilliseconds = intervalMilliseconds;
        this.poll = poll;
        waits = [cancellation.WaitHandle, ready];
        worker = Task.Factory.StartNew(() =>
        {
            try
            {
                while (true)
                {
                    request.WaitOne();
                    var token = stop.Token;
                    if (Stopped(cancellation, token)) return;
                    samples = next(token);
                    ready.Set();
                }
            }
            catch (Exception error)
            {
                failure = ExceptionDispatchInfo.Capture(error);
                ready.Set();
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    // Poll and write on the native owner thread. A stop can arrive in either wait.
    internal void Run(Action<short[]> write)
    {
        try
        {
            while (!cancellation.IsCancellationRequested)
            {
                request.Set();
                while (WaitHandle.WaitAny(waits, intervalMilliseconds) == WaitHandle.WaitTimeout)
                    poll();
                cancellation.ThrowIfCancellationRequested();
                failure?.Throw();
                write(samples!);
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }

        // Cancellation callbacks can outlive the call that supplied the last block.
        var callbackFailure = StopWorker();
        if (failure?.SourceException is not OperationCanceledException) failure?.Throw();
        callbackFailure?.Throw();
        cancellation.ThrowIfCancellationRequested();
    }

    ExceptionDispatchInfo? StopWorker()
    {
        ExceptionDispatchInfo? callbackFailure = null;
        try { stop.Cancel(); }
        catch (AggregateException error) { callbackFailure = ExceptionDispatchInfo.Capture(error); }
        request.Set();
        worker.GetAwaiter().GetResult();
        return callbackFailure;
    }

    public void Dispose()
    {
        // A native stream error must survive secondary failures during teardown.
        if (!stop.IsCancellationRequested) StopWorker();
        request.Dispose();
        ready.Dispose();
        stop.Dispose();
    }
}
