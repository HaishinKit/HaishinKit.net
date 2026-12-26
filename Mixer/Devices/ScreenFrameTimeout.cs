namespace HaishinKit.Mixer.Devices;

// A screen can stay idle indefinitely once its first frame has arrived.
internal static class ScreenFrameTimeout
{
    internal static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);

    internal static void Check(TimeSpan elapsed, string message)
    {
        if (elapsed >= Limit) throw new TimeoutException(message);
    }
}
