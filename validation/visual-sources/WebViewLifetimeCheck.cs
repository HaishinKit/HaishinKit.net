using System.Collections.Concurrent;
using HaishinKit.Mixer.Screens;
using HaishinKit.Mixer.Screens.WebView;

static class WebViewLifetimeCheck
{
    sealed class Browser;
    sealed class OtherBrowser;

    // Simulate a UI thread without starting a browser or a native event loop.
    sealed class OwnerContext : SynchronizationContext
    {
        readonly BlockingCollection<Action> pending = new();
        public override void Post(SendOrPostCallback callback, object? state) => pending.Add(() => callback(state));

        internal void Pump(Task task)
        {
            while (!task.IsCompleted)
            {
                if (!pending.TryTake(out var next, 5000)) throw new TimeoutException("Browser slot wait stalled");
                next();
            }
            task.GetAwaiter().GetResult();
        }
    }

    public static void Run()
    {
        var previous = SynchronizationContext.Current;
        var owner = new OwnerContext();
        try
        {
            SynchronizationContext.SetSynchronizationContext(owner);
            owner.Pump(CheckAsync());
            owner.Pump(CheckPublicationAsync());
        }
        finally { SynchronizationContext.SetSynchronizationContext(previous); }
        Console.WriteLine("PASS: independent WebView limits, cancellation, owner context, failed cleanup and late publication");
    }

    static async Task CheckPublicationAsync()
    {
        var frame = new ScreenFrame(new byte[6], 2, 2);
        foreach (var status in new[] { "Receiving", "Playing" })
        {
            var output = new WebViewOutput("Prepared") { Latest = frame };
            var source = new WebViewLifetime<Browser>(output);
            var converted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var completion = source.RunAsync(async token =>
            {
                source.PublishStatus("Starting…");
                if (!ReferenceEquals(source.Latest, frame) || source.Status != "Starting…")
                    throw new IOException("Browser startup lost the prepared frame");
                source.Publish(frame, status);
                token.ThrowIfCancellationRequested();
                // Stop on another thread after the capture check but before conversion finishes.
                await converted.Task;
                source.PublishStatus("Starting…");
                CheckInactive();
                source.Publish(frame, status);
                CheckInactive();
                source.Publish(null, "Loading…");
                CheckInactive();
            });
            if (!ReferenceEquals(source.Latest, frame) || source.Status != status)
                throw new IOException("Active capture did not publish its frame");
            await Task.Run(() => source.RequestStop(completion));
            CheckInactive();
            converted.SetResult();
            await completion;
            CheckInactive();

            void CheckInactive()
            {
                if (source.Latest != null || source.Status != "Inactive" ||
                    output.Latest != null || output.Status != "Inactive")
                    throw new IOException("Stopped capture republished a frame or status");
            }
        }

        var failed = new WebViewLifetime<Browser>();
        failed.Publish(null, "Startup failed");
        failed.RequestStop(Task.CompletedTask, preserveCompletedStatus: true);
        failed.Publish(frame, "Receiving");
        if (failed.Latest != null || failed.Status != "Startup failed")
            throw new IOException("Disposal lost a completed browser error");
    }

    static async Task CheckAsync()
    {
        var owner = SynchronizationContext.Current;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int active = 0;
        var holders = Enumerable.Range(0, 3).Select(_ => new WebViewLifetime<Browser>().RunAsync(token =>
        {
            active++;
            return release.Task;
        })).ToArray();
        var closing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fourth = new WebViewLifetime<Browser>();
        var completion = fourth.RunAsync(async token =>
        {
            active++;
            try { await Task.Delay(Timeout.Infinite, token); }
            finally
            {
                closing.SetResult();
                await finish.Task;
                throw new InvalidOperationException("Native cleanup failed");
            }
        });
        if (active != 4 || !new WebViewLifetime<OtherBrowser>().RunAsync(_ => Task.CompletedTask).IsCompletedSuccessfully)
            throw new IOException("WebView limits were reduced or shared across backends");

        var cancelled = new WebViewLifetime<Browser>();
        var waiting = cancelled.RunAsync(_ => throw new IOException("Cancelled waiter entered capture"));
        if (waiting.IsCompleted || !cancelled.RequestStop(waiting) || cancelled.RequestStop(waiting))
            throw new IOException("Waiting WebView did not stop exactly once");
        await waiting;
        if (cancelled.Status != "Inactive") throw new IOException("Waiting WebView did not become inactive");

        var next = new WebViewLifetime<Browser>().RunAsync(_ =>
        {
            if (SynchronizationContext.Current != owner) throw new IOException("WebView left its owner context");
            return Task.CompletedTask;
        });
        if (!fourth.RequestStop(completion) || fourth.RequestStop(completion))
            throw new IOException("Active WebView stopped twice");
        await closing.Task;
        if (next.IsCompleted || completion.IsCompleted)
            throw new IOException("A WebView slot was returned before cleanup ended");
        finish.SetResult();
        try { await completion; throw new IOException("Lost native cleanup failure"); }
        catch (InvalidOperationException error) when (error.Message == "Native cleanup failed") { }
        await next;

        // Three slots remain occupied. A synchronous startup failure must return the fourth.
        var failed = new WebViewLifetime<Browser>().RunAsync(_ => throw new FormatException());
        try { await failed; throw new IOException("Lost startup failure"); }
        catch (FormatException) { }
        await new WebViewLifetime<Browser>().RunAsync(_ => Task.CompletedTask);
        release.SetResult();
        await Task.WhenAll(holders);
    }
}
