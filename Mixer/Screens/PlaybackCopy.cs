namespace HaishinKit.Mixer.Screens;

// Keep this writable handle only until the first TryTake or GetFrame. Callers
// can keep the returned ScreenFrame (or either plane) indefinitely.
internal readonly struct PlaybackCopy
{
    readonly byte[] pixels;
    readonly byte[] alpha;
    internal readonly ScreenFrame Frame;

    PlaybackCopy(ScreenFrame source)
    {
        pixels = GC.AllocateUninitializedArray<byte>(source.Pixels.Length);
        alpha = source.Alpha.IsEmpty ? [] : GC.AllocateUninitializedArray<byte>(source.Alpha.Length);
        Frame = source with { Pixels = pixels, Alpha = alpha };
    }

    internal bool Matches(ScreenFrame source) =>
        Frame.Width == source.Width && Frame.Height == source.Height && Frame.Format == source.Format &&
        pixels.Length == source.Pixels.Length && alpha.Length == source.Alpha.Length;

    // Resolve both borrowed spans before writing. A failed readback or mask
    // accessor must leave even an unread screen picture intact.
    internal static PlaybackCopy Copy(ScreenFrame source, ReadOnlySpan<byte> pixels, ReadOnlySpan<byte> alpha,
        PlaybackCopy? writable)
    {
        var copy = writable is { } available && available.Matches(source) ? available : new PlaybackCopy(source);
        pixels.CopyTo(copy.pixels);
        alpha.CopyTo(copy.alpha);
        return copy;
    }
}
