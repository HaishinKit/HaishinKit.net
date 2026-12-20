namespace HaishinKit.Interop.Windows;

/// <summary>Owns one COM interface reference. Dispose on the appropriate apartment.</summary>
internal sealed class ComObject(nint pointer) : IDisposable
{
    private nint owned = pointer;
    public nint Pointer => owned;

    public void Dispose() => ComInterop.Release(Interlocked.Exchange(ref owned, 0));
}
