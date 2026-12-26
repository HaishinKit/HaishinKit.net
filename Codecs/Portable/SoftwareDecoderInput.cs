namespace HaishinKit.Codecs;

// Shared as source by the software providers. Return to the initial state only
// after Reset has successfully opened the replacement decoder.
internal struct SoftwareDecoderInput
{
    private enum State : byte { Active, Drained, Disposed }
    private State state;

    internal readonly void EnsureOpen(object owner) =>
        ObjectDisposedException.ThrowIf(state == State.Disposed, owner);

    internal readonly void EnsureActive(object owner)
    {
        EnsureOpen(owner);
        if (state == State.Drained) throw new InvalidOperationException("Reset the drained decoder before providing input.");
    }

    internal bool BeginDrain(object owner)
    {
        EnsureOpen(owner);
        if (state == State.Drained) return false;
        // A native flush can fail or synchronously deliver output that resets the decoder.
        state = State.Drained;
        return true;
    }

    internal bool TryDispose()
    {
        if (state == State.Disposed) return false;
        state = State.Disposed;
        return true;
    }
}
