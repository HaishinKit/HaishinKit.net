using HaishinKit.Interop.MediaFoundation;
using HaishinKit.Interop.Windows;

namespace HaishinKit.Codecs.MediaFoundation;

// Synchronous and asynchronous video MFTs share the same end-of-input commands.
internal struct MfVideoInput
{
    internal bool Drained { get; private set; }

    internal readonly void EnsureActive(nint transform, object owner)
    {
        ObjectDisposedException.ThrowIf(transform == 0, owner);
        if (Drained) throw new InvalidOperationException("The Media Foundation video encoder has been drained.");
    }

    internal bool BeginDrain(nint transform, object owner)
    {
        ObjectDisposedException.ThrowIf(transform == 0, owner);
        return BeginDrain(transform);
    }

    // Decoders can end input while waiting for an IDR or using a fallback.
    internal bool BeginDrain(nint transform)
    {
        if (Drained) return false;
        // A failed command or output read may already have consumed the end of stream.
        Drained = true;
        if (transform == 0) return true;
        Mf.Message(transform, 0x10000002); // MFT_MESSAGE_NOTIFY_END_OF_STREAM
        Mf.Message(transform, 1); // MFT_MESSAGE_COMMAND_DRAIN
        return true;
    }
}

// A decoder can release and recreate its transform without ending its lifetime.
internal struct MfVideoDecoderInput
{
    private MfVideoInput input;
    private bool disposed;

    internal readonly void EnsureActive(object owner)
    {
        ObjectDisposedException.ThrowIf(disposed, owner);
        if (input.Drained) throw new InvalidOperationException("Reset the drained decoder before providing input.");
    }

    internal bool BeginDrain(ComObject? transform, object owner)
    {
        ObjectDisposedException.ThrowIf(disposed, owner);
        return input.BeginDrain(transform?.Pointer ?? 0);
    }

    internal void Reset(object owner)
    {
        ObjectDisposedException.ThrowIf(disposed, owner);
        input = default;
    }

    internal bool TryDispose()
    {
        if (disposed) return false;
        disposed = true;
        return true;
    }
}
