namespace HaishinKit.Codecs;

// Advance only for decoded pictures, before the output callback, which may
// reset the decoder. Host and GPU pictures share the same output timeline.
internal struct DecodedFrameDuration
{
    internal const long NominalTicks = TimeSpan.TicksPerSecond / 30;
    private long? previousPts;

    // DXGI can supply an authoritative sample duration. VideoToolbox supplies
    // a fallback that may be nominal even when output PTS show a different rate.
    internal TimeSpan Next(TimeSpan pts, long sampleTicks = 0, long fallbackTicks = 0)
    {
        Int128 elapsed = (Int128)pts.Ticks - previousPts.GetValueOrDefault(pts.Ticks);
        previousPts = pts.Ticks;
        if (sampleTicks > 0) return TimeSpan.FromTicks(sampleTicks);
        if (elapsed > 0 && elapsed <= 250 * TimeSpan.TicksPerMillisecond) return TimeSpan.FromTicks((long)elapsed);
        return TimeSpan.FromTicks(fallbackTicks > 0 ? fallbackTicks : NominalTicks);
    }
}
