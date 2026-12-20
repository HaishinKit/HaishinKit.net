using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using HaishinKit.Mixer.Devices;
using HaishinKit.Mixer.Screens;

// Exercise the real IMFSourceReaderEx negotiation with a minimal COM fixture.
// No Windows libraries or camera permissions are required.
static unsafe class Program
{
    const uint Video = 0xffff_fffc;
    const int Rejected = unchecked((int)0xc00d36b4);
    static readonly Guid Unknown = new("00000000-0000-0000-c000-000000000046");
    static readonly Guid Size = new("1652c33d-d6b2-4012-b834-72030849a37d");
    static readonly Guid Rate = new("c459a2e8-3d2c-4e44-b132-fee5156c7bb0");
    static readonly Guid Min = new("d2e7558c-dc1f-403f-9a72-d28bb1eb3b5e");
    static readonly Guid Max = new("e3371d41-b4cf-4a05-bd4e-20b88bb2c4d6");
    static ulong Pair(uint high, uint low = 1) => ((ulong)high << 32) | low;

    struct MediaType
    {
        public nint Table;
        public uint Index;
        public ulong Fps;
    }

    static readonly (ulong Size, ulong Fps)[] Modes = [
        (Pair(640, 480), Pair(30)), (Pair(1280, 720), Pair(30000, 1001)),
        (Pair(1280, 720), Pair(60)), (Pair(1280, 720), Pair(0, 0)),
        (Pair(1281, 720), Pair(30)), (Pair(1920, 1080), Pair(30))
    ];
    static MediaType active;
    static int live;
    static bool rejectAttribute, rejectRate, rejectRgb, rejectRestore;
    static readonly List<uint> attempts = [];

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    static int GetNative(nint reader, uint stream, uint index, MediaType** result)
    {
        if (stream != Video || (index != uint.MaxValue && index >= Modes.Length)) return Rejected;
        var type = (MediaType*)NativeMemory.Alloc((nuint)sizeof(MediaType));
        *type = new() { Table = *(nint*)reader, Index = index, Fps = index == uint.MaxValue ? 0 : Modes[index].Fps };
        live++;
        *result = type;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    static int QueryInterface(nint reader, Guid* iid, nint* result)
    {
        *result = 0;
        if (*iid != Unknown) return unchecked((int)0x80004002); // E_NOINTERFACE
        var type = (MediaType*)NativeMemory.Alloc((nuint)sizeof(MediaType));
        *type = new() { Table = *(nint*)reader };
        *result = (nint)type;
        live++;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    static uint Release(MediaType* type)
    {
        live--;
        NativeMemory.Free(type);
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    static int GetPair(MediaType* type, Guid* key, ulong* result)
    {
        if (*key == Size) *result = Modes[type->Index].Size;
        else if (*key == Rate) *result = type->Fps;
        else if (type->Index == 2 && *key == Min) *result = Pair(24);
        else if (type->Index == 2 && *key == Max) *result = Pair(60);
        else if (type->Index == 5 && *key == Min) *result = Pair(15);
        else if (type->Index == 5 && *key == Max) *result = Pair(60000, 1001);
        else return Rejected;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    static int SetPair(MediaType* type, Guid* key, ulong value)
    {
        if (*key != Rate || rejectAttribute) return Rejected;
        type->Fps = value;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    static int SetNative(nint reader, uint stream, MediaType* type, uint* flags)
    {
        attempts.Add(type->Index);
        if (stream != Video || (rejectRate && type->Index == 2 && type->Fps != Pair(60))) return Rejected;
        if (rejectRestore && type->Index == uint.MaxValue) return Rejected;
        active = *type;
        *flags = 0;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    static int SetCurrent(nint reader, uint stream, nint reserved, nint type)
    {
        if (stream != Video || reserved != 0) return Rejected;
        if (type == 123) return rejectRgb ? Rejected : 0;
        active = *(MediaType*)type;
        return 0;
    }

    delegate ScreenFrame ConvertFrame(ReadOnlySpan<byte> pixels, int width, int height, int stride);

    static void Main(string[] args)
    {
        if (args.Length != 0)
        {
            if (args is not ["--device", var number, var width, var height, var fps])
                throw new ArgumentException("Expected --device <camera index> <width> <height> <fps>.");
            CameraCheck.Run(int.Parse(number), int.Parse(width), int.Parse(height), int.Parse(fps)).GetAwaiter().GetResult();
            return;
        }
        var sdk = typeof(MediaDeviceSession).Assembly;
        if (sdk.GetExportedTypes().Any(t => t.Name is "CaptureDevice" or "CameraFrameHandler" or "MediaFoundationCapture"))
            throw new IOException("The Windows capture backend leaked into the public API.");
        var backend = sdk.GetType("HaishinKit.Mixer.Devices.MediaFoundation.MediaFoundationCapture", throwOnError: true)!;
        var convert = backend.GetMethod("ConvertCameraFrame", BindingFlags.Static | BindingFlags.NonPublic)!
            .CreateDelegate<ConvertFrame>();
        byte[] topDown = [0,0,0,0, 0,0,0,0, 255,255,255,0, 255,255,255,0];
        byte[] bottomUp = [.. topDown[8..], 42,42,42,42, .. topDown[..8]];
        var expected = convert(topDown, 2, 2, 8);
        var actual = convert(bottomUp, 2, 2, -12);
        Array.Clear(bottomUp);
        if (actual.Pixels.Span[0] >= actual.Pixels.Span[2] || !actual.Pixels.Span.SequenceEqual(expected.Pixels.Span))
            throw new IOException("RGB32 stride, orientation or NV12 frame ownership changed.");
        Console.WriteLine("PASS Windows capture API and owned RGB32 to NV12 frame conversion.");
        var choose = backend.GetMethod("TryNativeCameraMode", BindingFlags.Static | BindingFlags.NonPublic)!
            .CreateDelegate<Func<nint, uint, nint, (int, int, int), CancellationToken, bool>>();
        void** table = stackalloc void*[23];
        table[0] = (delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)&QueryInterface;
        table[2] = (delegate* unmanaged[Stdcall]<MediaType*, uint>)&Release;
        table[5] = (delegate* unmanaged[Stdcall]<nint, uint, uint, MediaType**, int>)&GetNative;
        table[7] = (delegate* unmanaged[Stdcall]<nint, uint, nint, nint, int>)&SetCurrent;
        table[8] = (delegate* unmanaged[Stdcall]<MediaType*, Guid*, ulong*, int>)&GetPair;
        table[13] = (delegate* unmanaged[Stdcall]<nint, uint, MediaType*, uint*, int>)&SetNative;
        table[22] = (delegate* unmanaged[Stdcall]<MediaType*, Guid*, ulong, int>)&SetPair;
        nint reader = (nint)(&table);

        void Check(bool passed) { if (!passed || live != 0) throw new IOException($"Mode {active.Index}, live objects {live}"); }
        var query = sdk.GetType("HaishinKit.Interop.Windows.ComInterop", throwOnError: true)!
            .GetMethod("Query", BindingFlags.Static | BindingFlags.NonPublic)!
            .CreateDelegate<Func<nint, Guid, IDisposable>>();
        var reference = query(reader, Unknown);
        if (live != 1) throw new IOException("Missing COM reference.");
        reference.Dispose();
        reference.Dispose();
        Check(live == 0);
        try
        {
            using var unexpected = query(reader, Guid.Empty);
            throw new IOException("QueryInterface accepted an unsupported interface.");
        }
        catch (Exception e) when (e.HResult == unchecked((int)0x80004002)) { }
        Check(live == 0);
        Console.WriteLine("PASS COM query, HRESULT propagation and idempotent release.");

        bool Select(int w, int h, int fps) => choose(reader, Video, 123, (w, h, fps), default);
        Check(Select(1920, 1080, 30) && active.Index == 5);
        Check(Select(1280, 720, 60) && active.Index == 2 && active.Fps == Pair(60));
        Check(Select(1280, 720, 45) && active.Index == 2 && active.Fps == Pair(45));
        Check(Select(1280, 720, 15) && active.Index == 2 && active.Fps == Pair(24));
        Check(Select(1920, 1080, 60) && active.Index == 5 && active.Fps == Pair(60000, 1001));
        rejectAttribute = true;
        attempts.Clear();
        Check(Select(1280, 720, 30) && attempts.SequenceEqual(new uint[] { 1 }));
        rejectAttribute = false;
        rejectRate = true;
        Check(Select(1280, 720, 15) && active.Index == 1 && active.Fps == Pair(30000, 1001));
        attempts.Clear();
        Check(Select(1282, 720, 30) && attempts.SequenceEqual(new uint[] { 2, 1 }));
        rejectRgb = true;
        attempts.Clear();
        Check(!Select(1280, 720, 30) && !attempts.Contains(4) && active.Index == uint.MaxValue);
        rejectRestore = true;
        Check(!Select(1280, 720, 30) && active.Index == uint.MaxValue);
        try { choose(reader, Video, 123, (1280, 720, 30), new CancellationToken(true)); throw new IOException("Ignored cancellation"); }
        catch (OperationCanceledException) { Check(true); }
        Console.WriteLine("PASS: Windows camera dimensions, rational FPS, rate ranges, rejected modes, RGB fallback, cancellation and release");
    }
}

// Only the explicit --device command opens hardware. A fallback mode is valid.
static class CameraCheck
{
    public static async Task Run(int index, int width, int height, int fps)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Requires a Windows camera.");
        var camera = MediaDevices.ListDevices().Where(d => d.Kind == MediaDeviceKind.Camera).ElementAt(index);
        var ready = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var clock = new System.Diagnostics.Stopwatch();
        int frames = 0;
        await using var capture = MediaDeviceSession.Camera(frame =>
        {
            if (frame.Pixels.Length != checked(frame.Width * frame.Height * 3 / 2))
                throw new IOException("Unexpected NV12 size.");
            if (++frames == 1) clock.Start();
            if (frames == 31)
                ready.TrySetResult($"Received {frame.Width}x{frame.Height}, measured {30 / clock.Elapsed.TotalSeconds:F1} fps.");
        }, width, height, fps);
        Console.WriteLine($"Requesting {width}x{height} at {fps} fps on camera {index}.");
        await capture.SwitchAsync(camera);
        var result = await Task.WhenAny(ready.Task, capture.Completion).WaitAsync(TimeSpan.FromSeconds(15));
        await result;
        if (!ready.Task.IsCompletedSuccessfully) throw new IOException("Camera stopped before frame 31.");
        Console.WriteLine(await ready.Task);
    }
}
