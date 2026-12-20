namespace HaishinKit.Codecs;

// Audio and video statistics share one sequence, including encoders without a native instance ID.
internal static class EncoderGeneration
{
    private static long next;
    internal static long Next() => Interlocked.Increment(ref next);
}
