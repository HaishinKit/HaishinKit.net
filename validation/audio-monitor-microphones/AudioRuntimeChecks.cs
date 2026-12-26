using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using HaishinKit.Mixer.Audio;
using HaishinKit.Mixer.Devices;

static partial class AudioRuntimeChecks
{
    static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    static void Check(bool ok, [CallerLineNumber] int line = 0)
    {
        if (!ok) throw new InvalidOperationException($"Audio runtime check failed on line {line}.");
    }

    static async Task ExpectFailure(Task worker, Exception original)
    {
        try { await worker.WaitAsync(Timeout); }
        catch (Exception error) when (ReferenceEquals(error, original)) { return; }
        throw new InvalidOperationException("Expected the original audio worker exception.");
    }

    internal static async Task Run()
    {
        await Microphone();
        await MicrophoneTimeouts();
        MicrophoneBuffers();
        PcmRing();
        SpeakerStops();
        await SpeakerDisconnects();
        await Monitor();
        await MonitorBuffers();
        await StopFailures();
        Console.WriteLine("PASS: microphone and speaker error identity, silence, cancellation, retry, switching and release.");
#if !WINDOWS
        if (OperatingSystem.IsMacOS()) await MissingMacBridge();
#endif
    }

    // Use a host microphone renderer with the production track's lazy start and retry logic.
    [UnsafeAccessor(UnsafeAccessorKind.Constructor)]
    static extern MicrophoneInputTrack CreateTrack(MediaDevice device, PcmInputBuffer? input,
        Func<Action<short[]>, MediaDeviceSession> sessionFactory);

    static async Task Microphone()
    {
        var mic = new MediaDevice("fixture:mic", "Fixture", MediaDeviceKind.Microphone);
        var pcm = new short[2];
        using var invalid = new MicrophoneInputTrack(mic with { Id = "" });
        Check(!invalid.Read(pcm, false) && invalid.Failed && invalid.LastError is ArgumentException);

        var failure = new IOException("Microphone removed", new InvalidOperationException("Synthetic driver error"));
        using var disconnect = new ManualResetEventSlim();
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var restarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int attempts = 0;
        MediaDeviceSession? current = null;
        using var track = CreateTrack(mic, null, receive =>
        {
            bool first = ++attempts == 1;
            return current = MediaDeviceSession.Microphone(receive, (_, push, token) =>
            {
                if (first)
                {
                    push([0, 0]);
                    ready.SetResult();
                    disconnect.Wait(token);
                    push([10, 10]);
                    throw failure;
                }
                restarted.SetResult();
                token.WaitHandle.WaitOne();
                token.ThrowIfCancellationRequested();
            });
        });
        Check(attempts == 0 && track.Read(pcm, false));
        await ready.Task.WaitAsync(Timeout);
        Check(track.Read(pcm, true) && track.Read(pcm, false) && pcm is [0, 0] && track.LastError == null);
        Task failed = current!.Completion;
        disconnect.Set();
        await ExpectFailure(failed, failure);
        Check(ReferenceEquals(track.LastError, failure) && !track.Failed);
        Check(!track.Read(pcm, false) && track.Failed && ReferenceEquals(track.LastError, failure));
        track.Stop();
        Check(!track.Read(pcm, false) && attempts == 1 && ReferenceEquals(track.LastError, failure));
        track.Failed = false;
        Check(track.Read(pcm, false) && pcm is [0, 0] && attempts == 2 && track.LastError == null);
        await restarted.Task.WaitAsync(Timeout);
        Task running = current.Completion;
        track.Stop();
        Check(running.IsCompletedSuccessfully && !track.Failed && track.LastError == null);

        using var ended = CreateTrack(mic, null, receive =>
            current = MediaDeviceSession.Microphone(receive, (_, _, _) => { }));
        ended.Read(pcm, false);
        await current.Completion.WaitAsync(Timeout);
        Check(!ended.Read(pcm, false) && ended.Failed && ended.LastError is IOException);
    }

    static async Task Monitor()
    {
        var speaker = new MediaDevice("fixture:speaker", "Fixture", MediaDeviceKind.Speaker);
        // An aggregate thrown by the renderer is itself the original exception.
        var failure = new AggregateException("Renderer failure", new IOException("Synthetic device failure"));
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var monitor = new AudioMonitorOutput((device, next, token) =>
        {
            if (device == speaker)
            {
                Check(next(token) is [0, 0]);
                throw failure;
            }
            waiting.SetResult();
            next(token);
            throw new InvalidOperationException("Stale PCM reached the replacement renderer.");
        });
        await monitor.SetAsync(speaker);
        Task failed = monitor.Completion;
        monitor.Push([0, 0]);
        await ExpectFailure(failed, failure);
        Check(ReferenceEquals(monitor.LastError, failure));
        monitor.Push([5, 5]);
        await monitor.SetAsync(speaker with { Id = "fixture:second" }).WaitAsync(Timeout);
        await waiting.Task.WaitAsync(Timeout);
        Task running = monitor.Completion;
        Check(monitor.LastError == null && !running.IsCompleted);
        await monitor.SetAsync(null).WaitAsync(Timeout);
        Check(running.IsCompletedSuccessfully && monitor.LastError == null && !monitor.Enabled);
        await monitor.SetAsync(speaker);
        monitor.Push([0, 0]);
        Task retried = monitor.Completion;
        await ExpectFailure(retried, failure);
        await monitor.DisposeAsync();
        Check(monitor.LastError == null && !monitor.Enabled && retried.IsFaulted && failed.IsFaulted);
    }

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "NextSpeakerBlock")]
    static extern short[] NextSpeakerBlock(AudioMonitorOutput monitor, CancellationToken token);

    static async Task MonitorBuffers()
    {
        // Pull on the test thread using the built-in speaker's provider without opening a device.
        await using var monitor = new AudioMonitorOutput((_, _, stop) => stop.WaitHandle.WaitOne(), queueCapacity: 2);
        await monitor.SetAsync(new("fixture:buffers", "Fixture", MediaDeviceKind.Speaker));
        using var timeout = new CancellationTokenSource(Timeout);
        var pcm = new short[1920];
        void RoundTrip(int i)
        {
            pcm[0] = (short)i;
            monitor.Push(pcm);
            pcm[0] = -1;
            var block = NextSpeakerBlock(monitor, timeout.Token);
            Check(block.Length == pcm.Length && block[0] == i);
        }
        for (int i = 0; i < 128; i++) RoundTrip(i);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1024; i++) RoundTrip(i);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Check(allocated < 1024 * 32);

        monitor.Push([-1, -1]);
        var playing = NextSpeakerBlock(monitor, timeout.Token);
        Parallel.For(1, 1000, i => monitor.Push([(short)i, (short)i]));
        Check(playing is [-1, -1]);
        var first = NextSpeakerBlock(monitor, timeout.Token);
        short value = first[0];
        Check(first is [_, _] && first[1] == value);
        var second = NextSpeakerBlock(monitor, timeout.Token);
        Check(second is [_, _] && second[0] != value && second[0] == second[1]);
        Console.WriteLine($"PASS: monitor retained in-flight PCM across concurrent drops, {allocated} bytes per 1024 speaker round trips.");
    }

    static async Task MissingMacBridge()
    {
        var missing = new DllNotFoundException("Synthetic missing macOS audio bridge");
        NativeLibrary.SetDllImportResolver(typeof(MediaDeviceSession).Assembly,
            (name, _, _) => name == "hkmacaudio" ? throw missing : 0);
        await using var monitor = new AudioMonitorOutput();
        foreach (string id in new[] { "default:mac", "mac-audio-out:fixture" })
        {
            await monitor.SetAsync(new(id, "Fixture", MediaDeviceKind.Speaker));
            try { await monitor.Completion.WaitAsync(Timeout); }
            catch (IOException error) when (ReferenceEquals(error.InnerException, missing))
            {
                Check(ReferenceEquals(monitor.LastError, error));
                continue;
            }
            throw new InvalidOperationException("Lost the macOS bridge error.");
        }
        Console.WriteLine("PASS: default and selected macOS speaker preserve the original bridge failure.");
    }
}
