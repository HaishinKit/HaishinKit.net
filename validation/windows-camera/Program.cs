using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using HaishinKit.Mixer.Devices;
using HaishinKit.Mixer.Screens;
using HaishinKit.Mixer.Video;

// Exercise the real IMFSourceReaderEx negotiation with a minimal COM fixture.
// No Windows libraries or camera permissions are required.
static unsafe class Program
{
    const uint Video = 0xffff_fffc;
    const uint Audio = 0xffff_fffd;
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

    sealed class CameraClock : TimeProvider, ITimer
    {
        long milliseconds;
        TimerCallback tick = null!;
        object? state;
        public TimeSpan Due { get; private set; }
        public bool Disposed { get; private set; }
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => milliseconds;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (tick != null || dueTime != Timeout.InfiniteTimeSpan)
                throw new IOException("Expected one initially disabled camera timer.");
            tick = callback;
            this.state = state;
            Change(dueTime, period);
            return this;
        }
        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            Due = dueTime;
            return !Disposed;
        }
        // Also simulate callbacks already queued before the latest Change.
        public void Tick(int elapsed, bool dispatch = true)
        {
            milliseconds += elapsed;
            if (dispatch) tick(state);
        }
        public void Dispose() => Disposed = true;
        public ValueTask DisposeAsync() { Dispose(); return default; }
    }

    static readonly ManualResetEventSlim blocked = new(), shutdown = new();
    static CancellationTokenSource? audioStop;
    static Func<(int Error, uint Flags)>? cameraResult;
    static int remaining;
    static CameraClock clock = null!;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    static int ReadSample(nint reader, uint stream, uint controls, uint* actual, uint* flags, long* timestamp, MediaType** sample)
    {
        *flags = 0;
        *sample = null;
        if (stream == Audio)
        {
            // The endpoint signals end of stream before linked cancellation is dispatched.
            audioStop!.Cancel();
            *flags = 2;
            return 0;
        }
        if (stream != Video || controls != 0) return Rejected;
        if (cameraResult != null)
        {
            (int error, uint status) = cameraResult();
            *flags = status;
            if (error != 0 || status != 0) return error;
        }
        else if (remaining-- == 0)
        {
            clock.Tick(1000);
            *flags = 0x100 | 0x20; // A stream tick and format change without a sample.
            return 0;
        }
        else if (remaining < 0)
        {
            blocked.Set();
            if (!shutdown.Wait(TimeSpan.FromSeconds(5))) return Rejected;
            // Deliver one late sample. It must be released without reaching the receiver.
        }
        else clock.Tick(4900);
        var type = (MediaType*)NativeMemory.Alloc((nuint)sizeof(MediaType));
        *type = new() { Table = *(nint*)reader };
        live++;
        *sample = type;
        return 0;
    }

    static void CheckMicrophoneStop(Type backend, nint reader)
    {
        var read = backend.GetMethod("ReadSamples", BindingFlags.Static | BindingFlags.NonPublic)!
            .CreateDelegate<Action<nint, uint, Action<nint>, CancellationToken, Action?, CancellationToken>>();
        foreach (bool requested in new[] { true, false })
        {
            using var stop = new CancellationTokenSource();
            using var interrupt = new CancellationTokenSource();
            audioStop = requested ? stop : interrupt;
            try
            {
                read(reader, Audio, _ => throw new IOException("Late PCM."), stop.Token, null, interrupt.Token);
                throw new IOException("Missing microphone cancellation.");
            }
            catch (OperationCanceledException e) when (e.CancellationToken == audioStop.Token) { }
            finally { audioStop = null; }
        }
        Console.WriteLine("PASS microphone session stop and timeout interrupt take precedence over a late end of stream.");
    }

    static void CheckFrameTimeouts(Type backend, nint reader)
    {
        var read = backend.GetMethod("ReadCameraSamples", BindingFlags.Static | BindingFlags.NonPublic)!
            .CreateDelegate<Action<nint, uint, Action<nint>, Action, CancellationTokenSource, CancellationToken, TimeProvider>>();
        foreach (int frames in new[] { 0, 2 })
        foreach (bool cancel in new[] { false, true })
        {
            blocked.Reset();
            shutdown.Reset();
            clock = new();
            remaining = frames;
            int received = 0, changes = 0;
            using var stop = new CancellationTokenSource();
            using var interrupt = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
            using var registration = interrupt.Token.Register(shutdown.Set);
            var reading = Task.Run(() => read(reader, Video, _ =>
            {
                received++;
                clock.Tick(12_000); // Receiver work is outside the wait for a sample.
            }, () => changes++, interrupt, stop.Token, clock));
            try
            {
                if (!blocked.Wait(TimeSpan.FromSeconds(3))) throw new IOException("Reader did not block.");
                int left = (frames == 0 ? 10_000 : 5_000) - 1000;
                if (clock.Due != TimeSpan.FromMilliseconds(left)) throw new IOException("Wrong camera deadline.");
                clock.Tick(left - 1);
                if (shutdown.IsSet || clock.Due != TimeSpan.FromMilliseconds(1)) throw new IOException("Early shutdown.");
                if (cancel) stop.Cancel();
                else clock.Tick(1);
                if (!shutdown.IsSet) throw new IOException("Missing source shutdown.");
            }
            finally
            {
                // Join before the stack-allocated COM table can leave scope, even on failure.
                if (!shutdown.IsSet) stop.Cancel();
                reading.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing).GetAwaiter().GetResult();
            }
            try
            {
                reading.GetAwaiter().GetResult();
                throw new IOException("Missing camera timeout or cancellation.");
            }
            catch (OperationCanceledException) when (cancel) { }
            catch (TimeoutException error) when (!cancel)
            {
                if (error.Message.Contains("stopped producing video frames") != (frames > 0)) throw;
            }
            if (!clock.Disposed || !shutdown.IsSet || live != 0 || received != frames || changes != 1)
                throw new IOException("Camera sample lifetime or callback count changed.");
        }
        Console.WriteLine("PASS blocked camera reads, first and subsequent deadlines, slow callbacks, gaps, cancellation and late sample ownership.");

        foreach (int frames in new[] { 0, 2 })
        foreach (int late in new[] { 0, 1 })
        {
            clock = new();
            int delivered = 0;
            using var interrupt = new CancellationTokenSource();
            cameraResult = () =>
            {
                int limit = delivered == 0 ? 10_000 : 5_000;
                clock.Tick(limit + (delivered == frames ? late : -1), dispatch: false);
                return default;
            };
            try
            {
                read(reader, Video, _ =>
                {
                    if (++delivered > frames) throw new IOException("Late camera sample.");
                    clock.Tick(12_000);
                }, () => { }, interrupt, default, clock);
                throw new IOException("Missing camera deadline before timer dispatch.");
            }
            catch (TimeoutException) { }
            finally { cameraResult = null; }
            if (!clock.Disposed || interrupt.IsCancellationRequested || delivered != frames || live != 0)
                throw new IOException("Unexpected delayed timer, sample count or lifetime.");
        }
        Console.WriteLine("PASS first and subsequent camera samples at and beyond the deadline before timer dispatch.");

        foreach (bool expired in new[] { false, true })
        {
            clock = new();
            using var interrupt = new CancellationTokenSource();
            var failure = new COMException("Format negotiation failed", Rejected);
            cameraResult = () => (0, 0x20);
            try
            {
                read(reader, Video, _ => throw new IOException("Unexpected frame."), () =>
                {
                    if (expired) clock.Tick(10_000);
                    throw failure;
                }, interrupt, default, clock);
                throw new IOException("Missing camera failure.");
            }
            catch (COMException error) when (!expired && ReferenceEquals(error, failure)) { }
            catch (TimeoutException) when (expired) { }
            finally { cameraResult = null; }
            if (!clock.Disposed || interrupt.IsCancellationRequested != expired || live != 0)
                throw new IOException("Unexpected camera shutdown or leaked reference.");
        }
        Console.WriteLine("PASS camera COM errors preserved unless timeout interrupted the read.");

        foreach (var result in new (int Error, uint Flags)[] { (0, 0), (0, 2), (Rejected, 0) })
        {
            clock = new();
            using var stop = new CancellationTokenSource();
            // Model the interval after CancelAsync marks the session but before the linked token fires.
            using var interrupt = new CancellationTokenSource();
            cameraResult = () =>
            {
                stop.Cancel();
                clock.Tick(10_000);
                return result;
            };
            try
            {
                read(reader, Video, _ => throw new IOException("Camera sample after stop."), () => { },
                    interrupt, stop.Token, clock);
                throw new IOException("Missing camera cancellation.");
            }
            catch (OperationCanceledException e) when (e.CancellationToken == stop.Token) { }
            finally { cameraResult = null; }
            if (!clock.Disposed || interrupt.IsCancellationRequested || live != 0)
                throw new IOException("Unexpected interrupt or leaked sample after stop.");
        }
        Console.WriteLine("PASS session stop before linked notification wins over camera sample, timeout, EOS and HRESULT.");
    }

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

    static void CheckCameraConversion(ConvertFrame convert)
    {
        // Four distinct rows and chroma blocks. RGB32's fourth byte is unused.
        byte[] topDown = [
              0,   0, 255,  0,    0,   0, 255,  1,    0, 255,   0,  2,    0, 255,   0,  3,
            255,   0,   0,  4,  255, 255, 255,  5,  255, 255, 255,  6,    0,   0,   0,  7,
            255, 255,   0,  8,  255, 255,   0,  9,    0, 255, 255, 10,  255,   0,   0, 11,
              0,   0,   0, 12,    0, 255,   0, 13,  255,   0, 255, 14,  255,   0, 255, 15
        ];
        byte[] expected = [
             82,  82, 144, 144,  41, 235, 235,  16,
            169, 169, 210,  41,  16, 144, 107, 107,
            137, 180,  91,  81, 128,  49, 165, 175
        ];
        foreach (int stride in new[] { 16, -16, 19, -19 })
        {
            // The last physical row needs no trailing padding.
            int pitch = Math.Abs(stride);
            byte[] source = new byte[3 * pitch + 16];
            Array.Fill(source, (byte)42);
            for (int y = 0; y < 4; y++)
                topDown.AsSpan(y * 16, 16).CopyTo(source.AsSpan((stride < 0 ? 3 - y : y) * pitch));
            var saved = source.ToArray();
            var frame = convert(source, 4, 4, stride);
            if (!source.AsSpan().SequenceEqual(saved)) throw new IOException("Modified camera buffer.");
            Array.Clear(source);
            var next = convert(source, 4, 4, stride);
            if (frame.Width != 4 || frame.Height != 4 || frame.Format != VideoLayerFormat.Nv12Bt601 || !frame.Alpha.IsEmpty ||
                !frame.Pixels.Span.SequenceEqual(expected) || frame.Pixels.Span.Overlaps(next.Pixels.Span))
                throw new IOException($"Unexpected RGB32 orientation, color or ownership for stride {stride}.");

            Reject(() => convert(saved.AsSpan(1), 4, 4, stride));
        }
        foreach (int stride in new[] { 0, 15, -15, int.MaxValue, -int.MaxValue })
            Reject(() => convert(topDown, 4, 4, stride));
        Reject(() => convert(topDown, 3, 4, -16));
        Reject(() => convert(topDown, 4, 0, -16));
        try { convert(topDown, 4, 4, int.MinValue); throw new IOException("Accepted overflowing pitch."); }
        catch (OverflowException) { }
        Reject(() => ScreenFrame.CopyOpaqueBgra32ToNv12(topDown, 4, 4, -16, new byte[24]));
        Reject(() => ScreenFrame.CopyOpaqueBgra32ToNv12(topDown, 4, 4, int.MinValue, new byte[24]));
        Reject(() => ScreenFrame.CopyOpaqueBgra32ToNv12(topDown, 4, 4, 16, new byte[23]));
        Reject(() => ScreenFrame.CopyOpaqueBgra32ToNv12(topDown, 4, 4, 16, topDown));
        Console.WriteLine("PASS RGB32 row order, padding, color, ownership and buffer validation.");

        static void Reject(Action action)
        {
            try { action(); throw new IOException("Accepted an invalid RGB32 or NV12 buffer."); }
            catch (ArgumentException) { }
        }
    }

    static void CheckCameraAllocations(ConvertFrame convert)
    {
        const int width = 640, height = 360, pitch = width * 4 + 16, bytes = width * height * 3 / 2;
        var source = new byte[pitch * height];
        foreach (int stride in new[] { pitch, -pitch })
        {
            convert(source, width, height, stride);
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 8; i++) convert(source, width, height, stride);
            long allocated = (GC.GetAllocatedBytesForCurrentThread() - before) / 8;
            // Allow the owned NV12 array, ScreenFrame and small runtime overhead.
            if (allocated > bytes + 4096)
                throw new IOException($"Excess camera allocations for stride {stride}: {allocated} bytes/frame.");
            Console.WriteLine($"PASS {width}x{height} RGB32 stride {stride}: {allocated} managed bytes/frame.");
        }
    }

    static void Main(string[] args)
    {
        if (args is ["--microphone-stub", var path])
        {
            MicrophoneChecks.Run(path).GetAwaiter().GetResult();
            return;
        }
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
        CheckCameraConversion(convert);
        CheckCameraAllocations(convert);
        var choose = backend.GetMethod("TryNativeCameraMode", BindingFlags.Static | BindingFlags.NonPublic)!
            .CreateDelegate<Func<nint, uint, nint, (int, int, int), CancellationToken, bool>>();
        void** table = stackalloc void*[23];
        table[0] = (delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)&QueryInterface;
        table[2] = (delegate* unmanaged[Stdcall]<MediaType*, uint>)&Release;
        table[5] = (delegate* unmanaged[Stdcall]<nint, uint, uint, MediaType**, int>)&GetNative;
        table[7] = (delegate* unmanaged[Stdcall]<nint, uint, nint, nint, int>)&SetCurrent;
        table[8] = (delegate* unmanaged[Stdcall]<MediaType*, Guid*, ulong*, int>)&GetPair;
        table[9] = (delegate* unmanaged[Stdcall]<nint, uint, uint, uint*, uint*, long*, MediaType**, int>)&ReadSample;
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
        CheckFrameTimeouts(backend, reader);
        CheckMicrophoneStop(backend, reader);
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
