// Compile the SDK's WgcSource against synthetic WinRT and D3D operations. All
// captures run serially. The fixture never loads a Windows DLL or reads a screen.
using HaishinKit.Mixer.Devices.WindowsGraphicsCapture;
using Size = HaishinKit.Mixer.Devices.WindowsGraphicsCapture.WgcInterop.Size;

namespace HaishinKit.Interop.Windows
{
    internal static class ComInterop
    {
        internal static void Release(nint handle) => WgcInterop.Close(handle);
    }
}

namespace HaishinKit.Mixer.Devices.WindowsGraphicsCapture
{
    internal static class WgcInterop
    {
        internal readonly record struct Size(int Width, int Height);
        internal sealed class Closed { internal bool Stopped; }

        private static readonly Dictionary<nint, Size> handles = [];
        private static nint next;
        internal static readonly Queue<Size> Frames = [];
        internal static Closed Window = null!;
        internal static Action? OnPoll;
        internal static int Starts;

        internal static nint Allocate(Size size = default)
        {
            handles.Add(++next, size);
            return next;
        }

        internal static void Close(nint handle)
        {
            if (handle != 0 && !handles.Remove(handle)) throw new Exception("Double release.");
        }

        internal static void CheckReleased()
        {
            if (handles.Count != 0 || Frames.Count != 0 || OnPoll != null)
                throw new Exception("WGC handle leak or unexpected poll count.");
        }

        internal static nint CreateItem(nint handle, bool window) => Allocate(new(4, 4));
        internal static long Subscribe(nint item, Closed closed) { Window = closed; return 1; }
        internal static void Unsubscribe(nint item, long subscription) { }
        internal static Size GetSize(nint handle, int slot) => handles[handle];
        internal static nint CreatePool(nint device, Size size) => Allocate();
        internal static nint CreateSession(nint pool, nint item) => Allocate();
        internal static void Start(nint session) => Starts++;
        internal static void Recreate(nint pool, nint device, Size size) { }
        internal static nint GetObject(nint pool, int slot)
        {
            var poll = OnPoll;
            OnPoll = null;
            poll?.Invoke();
            return Frames.TryDequeue(out var size) ? Allocate(size) : 0;
        }
    }

    internal sealed class CaptureDevice11
    {
        internal nint Direct3D => 1;
        internal nint CreateStaging(Size size) => WgcInterop.Allocate();
        internal Func<bool> Copy = () => true;
        internal bool TryCopy(nint frame, nint staging, Size size, Span<byte> canvas, int stride, CaptureRect area) => Copy();
    }

    internal static class WindowsScreenCapture
    {
        // The fixture supplies small, even dimensions only.
        internal static Size SourceSize(int width, int height) => new(width, height);
    }
}
