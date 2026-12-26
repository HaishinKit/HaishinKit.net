namespace HaishinKit.Mixer.Screens.WebView;

// One output per capture. A reusable WebView2 layer can switch to a new output
// while the previous controller is still finishing on its owner thread.
internal sealed class WebViewOutput(string status)
{
    internal volatile ScreenFrame? Latest;
    internal volatile string Status = status;
}

// Each backend has its own four slots. One lifetime belongs to one source, including
// the time spent waiting for an older source to finish native shutdown.
internal sealed class WebViewLifetime<TSource>(WebViewOutput? output = null)
{
    internal const int MaxSources = 4;
    static readonly SemaphoreSlim slots = new(MaxSources, MaxSources);
    readonly CancellationTokenSource stop = new();
    readonly WebViewOutput output = output ?? new("Loading…");
    int disposeRequested;

    internal bool IsStopping => Volatile.Read(ref disposeRequested) != 0;
    internal ScreenFrame? Latest => output.Latest;
    internal string Status => output.Status;

    // Keep a caller-provided frame visible until the first navigation starts.
    internal void PublishStatus(string status)
    {
        lock (output)
        {
            if (!IsStopping) output.Status = status;
        }
    }

    // Call only after decoding and conversion. Stop and publication serialize
    // just the final writes, while the mixer can sample without taking a lock.
    internal void Publish(ScreenFrame? frame, string status)
    {
        lock (output)
        {
            if (IsStopping) return;
            output.Latest = frame;
            output.Status = status;
        }
    }

    internal async Task RunAsync(Func<CancellationToken, Task> capture)
    {
        bool acquired = false;
        try
        {
            // WebView2 must resume on the opening STA, including after a queued wait.
            await slots.WaitAsync(stop.Token);
            acquired = true;
            if (!IsStopping) await capture(stop.Token);
        }
        catch (OperationCanceledException) when (!acquired && stop.IsCancellationRequested) { }
        finally
        {
            // The capture task includes native cleanup, which can itself fail.
            output.Latest = null;
            if (acquired) slots.Release();
        }
    }

    internal bool RequestStop(Task completion, bool preserveCompletedStatus = false)
    {
        lock (output)
        {
            if (IsStopping) return false;
            Volatile.Write(ref disposeRequested, 1);
            output.Latest = null;
            if (!preserveCompletedStatus || !completion.IsCompleted) output.Status = "Inactive";
        }
        // Cancellation may run arbitrary callbacks, including native shutdown.
        stop.Cancel();
        _ = completion.ContinueWith(_ => stop.Dispose(), TaskScheduler.Default);
        return true;
    }
}
