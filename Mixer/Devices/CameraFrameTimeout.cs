namespace HaishinKit.Mixer.Devices;

// Measure the wait for a camera frame after setup or after the previous receiver returns.
internal static class CameraFrameTimeout
{
    internal static void Check(bool received, TimeSpan elapsed)
    {
        if (elapsed >= CaptureReadDeadline.Limit(received)) throw Failure(received);
    }

    internal static TimeoutException Failure(bool received) => new(received
        ? "The selected camera stopped producing video frames. Check whether it was disconnected, suspended or blocked by a hardware privacy control, then select it again."
        : "The selected camera produced no video frames. Check device availability and camera permissions.");
}
