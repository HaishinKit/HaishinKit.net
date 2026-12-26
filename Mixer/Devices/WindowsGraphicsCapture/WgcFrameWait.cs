namespace HaishinKit.Mixer.Devices.WindowsGraphicsCapture;

// The capture worker needs a complete canvas. All monitors, including replacements
// after a layout change, share the wait that began with the first WGC session.
internal sealed class WgcFrameWait(TimeProvider clock, CancellationToken token)
{
    private long? started, resized;
    private bool received;
    internal CancellationToken Token { get; } = token;

    internal void Start() => started ??= clock.GetTimestamp();

    internal void Check()
    {
        Token.ThrowIfCancellationRequested();
        if (started is long since)
            ScreenFrameTimeout.Check(clock.GetElapsedTime(since), "Windows Graphics Capture did not deliver a frame.");
    }

    internal void Complete()
    {
        received = true;
        started = resized = null;
    }

    internal void WindowResized()
    {
        resized = clock.GetTimestamp();
        // Only a window that has already delivered a frame gets a fresh resize wait.
        if (received) started = resized;
    }

    internal bool TryRestart()
    {
        if (resized is not long since || clock.GetElapsedTime(since) <= TimeSpan.FromMilliseconds(300))
            return false;
        Check();
        resized = null;
        return true;
    }
}
