using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using HaishinKit.Mixer.Audio;
using HaishinKit.Mixer.Devices;

static partial class AudioRuntimeChecks
{
    static async Task StopFailures()
    {
        await MicrophoneStopFailure();
        foreach (var change in Enum.GetValues<TrackChange>()) MixerStopFailure(change);
        await MonitorStopFailure(dispose: false);
        await MonitorStopFailure(dispose: true);
        Console.WriteLine("PASS: throwing audio stop callbacks, worker release, track ownership, PCM discard and retry.");
    }

    static async Task MicrophoneStopFailure()
    {
        var mic = new MediaDevice("fixture:stop", "Mic", MediaDeviceKind.Microphone);
        var callback = new IOException("Microphone cancellation failed");
        var capture = new IOException("Microphone lost");
        var pcm = new short[2];
        int attempts = 0;
        using var fail = new ManualResetEventSlim();
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        MediaDeviceSession? current = null;
        using var track = CreateTrack(mic, null, receive =>
        {
            int attempt = ++attempts;
            return current = MediaDeviceSession.Microphone(receive, (_, push, token) =>
            {
                if (attempt <= 2) token.Register(() => throw callback);
                if (attempt == 1)
                {
                    fail.Wait(token);
                    push([11, 11]);
                    throw capture;
                }
                if (attempt == 2) ready.SetResult();
                token.WaitHandle.WaitOne();
                if (attempt == 2) push([22, 22]);
            });
        });
        Check(track.Read(pcm, false));
        fail.Set();
        await ExpectFailure(current!.Completion, capture);
        Check(!track.Read(pcm, false) && track.Failed && ReferenceEquals(track.LastError, capture));
        Check(!track.Read(pcm, false) && attempts == 1);
        track.Failed = false;
        Check(track.Read(pcm, false) && pcm is [0, 0] && attempts == 2 && track.LastError == null);
        await ready.Task.WaitAsync(Timeout);
        Task running = current.Completion;
        try { track.Stop(); throw new IOException("Lost microphone stop error."); }
        catch (AggregateException error) when (error.InnerException == callback) { }
        Check(running.IsCompletedSuccessfully && !track.Failed && track.LastError == null);
        Check(track.Read(pcm, false) && pcm is [0, 0] && attempts == 3);
    }

    enum TrackChange { Stop, Remove, Primary }

    static void MixerStopFailure(TrackChange change)
    {
        var mic = new MediaDevice("fixture:shared", "Mic", MediaDeviceKind.Microphone);
        var firstError = new IOException("First stop failed");
        var secondError = new IOException("Second stop failed");
        using var ready = new CountdownEvent(3);
        var exited = new bool[3];
        MicrophoneInputTrack Make(int index) => CreateTrack(index < 2 ? mic : mic with { Id = "other" }, null,
            receive => MediaDeviceSession.Microphone(receive, (_, _, token) =>
            {
                if (index == 0) token.Register(() => throw firstError);
                if (index == 1 && change == TrackChange.Remove) token.Register(() => throw secondError);
                ready.Signal();
                exited[index] = token.WaitHandle.WaitOne(Timeout);
            }));
        using var first = Make(0);
        using var second = Make(1);
        using var other = Make(2);
        var removedBuffer = new PcmInputBuffer();
        using var removed = new MicrophoneInputTrack(mic, removedBuffer);
        var addedBuffer = new PcmInputBuffer();
        using var added = new MicrophoneInputTrack(mic, addedBuffer);
        using var mixer = new MultiMicrophoneMixer();
        var pcm = new short[2];
        mixer.Mix([first, second, other, removed], pcm, 100, false);
        Check(ready.Wait(Timeout));
        removedBuffer.Append([3, 3]);
        addedBuffer.Append([4, 4]);
        try
        {
            if (change == TrackChange.Stop) mixer.Stop();
            else if (change == TrackChange.Primary) mixer.ReleasePrimary(mic);
            else mixer.Mix([other, added], pcm, 100, false);
            throw new IOException("Lost mixer stop error.");
        }
        catch (AggregateException error)
        {
            Check(error.InnerException == firstError);
            if (change == TrackChange.Remove) Check(error.Flatten().InnerExceptions.SequenceEqual([firstError, secondError]));
        }
        Check(exited[0] && exited[1] && exited[2] == (change == TrackChange.Stop));
        removedBuffer.Read(pcm);
        Check(pcm is [0, 0]);
        // A failed transition must not adopt new inputs or keep ownership of removed inputs.
        removedBuffer.Append([5, 5]);
        mixer.Stop();
        Check(exited[2]);
        removedBuffer.Read(pcm);
        if (change != TrackChange.Primary) Check(pcm is [5, 5]);
        addedBuffer.Read(pcm);
        Check(pcm is [4, 4]);
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "blocks")]
    static extern ref BlockingCollection<short[]> Blocks(AudioMonitorOutput monitor);

    static async Task MonitorStopFailure(bool dispose)
    {
        var speaker = new MediaDevice("fixture:stop", "Speaker", MediaDeviceKind.Speaker);
        var replacement = speaker with { Id = "next" };
        var callback = new IOException("Speaker cancellation failed");
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var heard = new TaskCompletionSource<short[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var monitor = new AudioMonitorOutput((device, next, token) =>
        {
            if (device == speaker)
            {
                token.Register(() => throw callback);
                ready.SetResult();
            }
            else heard.SetResult(next(token));
            token.WaitHandle.WaitOne();
        });
        await monitor.SetAsync(speaker);
        await ready.Task.WaitAsync(Timeout);
        Task worker = monitor.Completion;
        monitor.Push([1, 1]);
        var queue = Blocks(monitor);
        Check(queue.Count == 1);
        try
        {
            await (dispose ? monitor.DisposeAsync().AsTask() : monitor.SetAsync(replacement)).WaitAsync(Timeout);
            throw new IOException("Lost monitor stop error.");
        }
        catch (AggregateException error) when (error.InnerException == callback) { }
        Check(worker.IsCompletedSuccessfully && !monitor.Enabled && monitor.LastError == null);
        Check(monitor.Completion.IsCompletedSuccessfully && !heard.Task.IsCompleted);
        if (dispose)
        {
            try { _ = queue.Count; throw new IOException("Monitor queue not disposed."); }
            catch (ObjectDisposedException) { }
            await monitor.DisposeAsync();
        }
        else
        {
            Check(queue.Count == 0);
            await monitor.SetAsync(replacement);
            monitor.Push([2, 2]);
            Check(await heard.Task.WaitAsync(Timeout) is [2, 2]);
        }
    }
}
