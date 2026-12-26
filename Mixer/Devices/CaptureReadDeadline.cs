namespace HaishinKit.Mixer.Devices;

// One timer per blocking capture loop. Only the worker arms it and accepts data.
internal sealed class CaptureReadDeadline : IDisposable
{
    internal enum Arrival { OnTime, Late, Interrupted }

    private readonly object gate = new();
    private readonly TimeProvider clock;
    private readonly ITimer timer;
    private readonly CancellationToken cancellation, disconnected;
    private readonly Action interrupt;
    private long started;
    private bool waiting, expired;

    internal CaptureReadDeadline(TimeProvider clock, CancellationToken cancellation, Action interrupt,
        CancellationToken disconnected = default)
    {
        this.clock = clock;
        this.cancellation = cancellation;
        this.interrupt = interrupt;
        this.disconnected = disconnected;
        timer = clock.CreateTimer(Expire, null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    internal static TimeSpan Limit(bool received) => TimeSpan.FromSeconds(received ? 5 : 10);
    internal bool Received { get; private set; }
    internal bool Expired { get { lock (gate) return expired; } }

    // Start after device setup or after the previous receiver has returned.
    internal void Arm(bool received)
    {
        lock (gate)
        {
            Received = received;
            started = clock.GetTimestamp();
            waiting = true;
            timer.Change(Limit(received), Timeout.InfiniteTimeSpan);
        }
    }

    internal Arrival CheckArrival(bool hasData = true)
    {
        lock (gate)
        {
            // CancelAsync can mark the session before notifying the linked device.
            cancellation.ThrowIfCancellationRequested();
            disconnected.ThrowIfCancellationRequested();
            if (expired) return Arrival.Interrupted;
            // A sample can arrive after the deadline but before the timer callback.
            if (clock.GetElapsedTime(started) >= Limit(Received))
            {
                waiting = false;
                expired = true;
                return Arrival.Late;
            }
            if (hasData) waiting = false;
            return Arrival.OnTime;
        }
    }

    private void Expire(object? state)
    {
        lock (gate)
        {
            if (!waiting || cancellation.IsCancellationRequested || disconnected.IsCancellationRequested) return;
            // Change cannot withdraw a callback already queued for an earlier read.
            var remaining = Limit(Received) - clock.GetElapsedTime(started);
            if (remaining > TimeSpan.Zero)
            {
                timer.Change(TimeSpan.FromMilliseconds(Math.Ceiling(remaining.TotalMilliseconds)), Timeout.InfiniteTimeSpan);
                return;
            }
            waiting = false;
            expired = true;
        }
        interrupt();
    }

    public void Dispose()
    {
        lock (gate) waiting = false;
        // Drain any interrupt still accessing the device before releasing its handle.
        timer.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }
}
