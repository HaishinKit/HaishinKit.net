using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using HaishinKit.Mixer.Video;
using HaishinKit.Mixer.Devices;
using HaishinKit.Mixer.Screens;

if (args is ["--frames"])
{
    CheckFrames();
    await X11WindowValidation.RunAsync();
    return;
}

if (args is ["--portal-stub"] or ["--legacy-stub"])
{
    await PortalValidation.Run(args[0] == "--legacy-stub");
    return;
}

if (args is ["--picker-stub", var path])
{
    await PortalValidation.CheckPickerAsync(path);
    return;
}

if (args is ["--xvfb"] or ["--xvfb-disconnect"])
{
    if (Environment.GetEnvironmentVariable("HK_TEST_VIRTUAL_DISPLAY") != Environment.GetEnvironmentVariable("DISPLAY") ||
        string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")))
        throw new InvalidOperationException("Run only on an isolated Xvfb test display.");
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
    var ready = new TaskCompletionSource<ScreenFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
    await using var input = MediaDeviceSession.ScreenAtSourceSize(frame => ready.TrySetResult(frame));
    await input.SwitchAsync(MediaDevices.ListDevices().Single(d => d.Kind == MediaDeviceKind.Screen && d.Id == "x11"));
    var worker = input.Completion;
    await Task.WhenAny(ready.Task, worker).WaitAsync(timeout.Token);
    if (args is ["--xvfb-disconnect"])
    {
        await ready.Task.WaitAsync(timeout.Token);
        Console.WriteLine("Waiting for isolated X11 disconnect.");
        try { await worker.WaitAsync(timeout.Token); }
        catch (IOException) { Console.WriteLine("X11 disconnect surfaced as IOException."); return; }
        throw new Exception("Expected X11 disconnect.");
    }
    // A second client on this private test server can suspend replies without disconnecting.
    await ready.Task.WaitAsync(timeout.Token);
    var blocker = Xcb.xcb_connect(0, 0);
    try
    {
        uint request = Xcb.xcb_grab_server_checked(blocker);
        if (Xcb.xcb_request_check(blocker, request) != 0 || Xcb.xcb_connection_has_error(blocker) != 0)
            throw new Exception("Could not suspend Xvfb replies.");
        await Task.Delay(150, timeout.Token);
        await input.SwitchAsync(null).WaitAsync(TimeSpan.FromSeconds(2));
        // Keep the grab active while starting a fresh connection, before any frame can arrive.
        await input.SwitchAsync(new MediaDevice("x11", "Test desktop", MediaDeviceKind.Screen));
        var starting = input.Completion;
        await Task.Delay(150, timeout.Token);
        if (starting.IsCompleted) throw new Exception("Expected a pending X11 connection.");
        await input.SwitchAsync(null).WaitAsync(TimeSpan.FromSeconds(2));
        await starting;
    }
    finally { Xcb.xcb_disconnect(blocker); }
    await worker;
    if (await ready.Task.WaitAsync(timeout.Token) is not { Width: 320, Height: 240 })
        throw new InvalidOperationException("Unexpected virtual display dimensions.");
    Console.WriteLine("Isolated X11 frame delivery and cancellation with stalled replies passed.");
    return;
}

void Read(string id, int rate = 30, CancellationToken cancellation = default) =>
    DesktopCapture.Read(id, rate, _ => throw new Exception("Unexpected capture."), cancellation);

Expect<ArgumentException>(() => Read("other"));
Expect<ArgumentOutOfRangeException>(() => Read("portal", 0));
Expect<OperationCanceledException>(() => Read("portal", cancellation: new(true)));
Environment.SetEnvironmentVariable("WAYLAND_DISPLAY", "wayland-validation");
var choices = DesktopCapture.ListDevices();
if (DesktopCapture.SupportsPortalRestore
    ? choices is not [{ Id: "portal", Kind: MediaDeviceKind.Screen }, { Id: "portal:multiple", Kind: MediaDeviceKind.Screen }]
    : choices is not [{ Id: "portal", Kind: MediaDeviceKind.Screen }])
    throw new InvalidOperationException("Expected only supported portal capture modes.");
Expect<OperationCanceledException>(() => Read("portal:multiple", cancellation: new(true)));
Expect<InvalidOperationException>(() => Read("x11"));
Environment.SetEnvironmentVariable("WAYLAND_DISPLAY", null);
Environment.SetEnvironmentVariable("XDG_SESSION_TYPE", "x11");
Environment.SetEnvironmentVariable("DISPLAY", ":9999");
if (DesktopCapture.ListDevices() is not [{ Id: "x11", Kind: MediaDeviceKind.Screen }])
    throw new InvalidOperationException("Expected X11 capture.");
Expect<NotSupportedException>(() => Read("portal:multiple"));

CheckFrames();

Console.WriteLine("Desktop session enumeration, cancellation and synthetic BGRx conversion passed.");

static object CreateConverter((int Width, int Height)? target) =>
    typeof(DesktopCapture).GetNestedType("FrameConverter", BindingFlags.NonPublic)!.GetConstructors().Single().Invoke([target]);

static (Action<nint, int, int, int> Update, Action<long> Tick) Paced((int Width, int Height)? target, Action<ScreenFrame> receive)
{
    var converter = CreateConverter(target);
    var type = typeof(DesktopCapture).GetNestedType("FramePacer", BindingFlags.NonPublic)!;
    var pacer = Activator.CreateInstance(type, 30, receive, converter)!;
    return (converter.GetType().GetMethod("Update")!.CreateDelegate<Action<nint, int, int, int>>(converter),
        type.GetMethod("Tick")!.CreateDelegate<Action<long>>(pacer));
}

static void CheckFrames()
{
    static Func<nint, int, int, int, ScreenFrame> Converter((int Width, int Height)? target)
    {
        var converter = CreateConverter(target);
        return converter.GetType().GetMethod("ConvertFrame")!.CreateDelegate<Func<nint, int, int, int, ScreenFrame>>(converter);
    }

    // The cropped edges and row padding must never enter the image.
    byte[] source = new byte[8 * 8 * 4];
    var pin = GCHandle.Alloc(source, GCHandleType.Pinned);
    try
    {
        var address = pin.AddrOfPinnedObject();
        foreach (int index in new[] { 2, 6, 18, 22 }) source[index] = 255;
        var original = Converter(null)(address, 3, 3, 16);
        var same = Converter((2, 2))(address, 3, 3, 16);
        var fit = Converter((8, 8));
        var square = fit(address, 3, 3, 16);

        for (int i = 2; i < source.Length; i += 4) source[i] = 255;
        var wide = fit(address, 5, 3, 32);
        var tall = fit(address, 3, 5, 32);
        Array.Clear(source);
        var black = fit(address, 8, 8, 32);
        foreach (var frame in new[] { original, same })
            if (frame.Width != 2 || frame.Height != 2 || frame.Format != VideoLayerFormat.Nv12SrgbBt601 ||
                !frame.Alpha.IsEmpty || !frame.Pixels.Span.SequenceEqual(new byte[] { 82, 82, 82, 82, 90, 240 }))
                throw new InvalidOperationException("Expected owned limited-range red NV12.");
        CheckFit(square, 0, 0);
        CheckFit(wide, 0, 2);
        CheckFit(tall, 2, 0);
        CheckFit(black, 4, 4);

        // One white and three black pixels per 2x2 cell give 63 gray after bilinear scaling.
        for (int y = 0; y < 4; y += 2)
            for (int x = 0; x < 4; x += 2)
                source.AsSpan(y * 32 + x * 4, 3).Fill(255);
        var small = Converter((2, 2))(address, 4, 4, 32);
        if (!small.Pixels.Span.SequenceEqual(new byte[] { 70, 70, 70, 70, 128, 128 }))
            throw new InvalidOperationException("Expected bilinear downscaling before NV12 conversion.");
        CheckPacing(address, source);
    }
    finally { pin.Free(); }
    Console.WriteLine("PASS: source size, padded BGRx, scaling, resize, black borders and owned NV12.");
    CheckAllocations();

    static void CheckPacing(nint address, byte[] source)
    {
        var delivered = new List<ScreenFrame>();
        var (update, tick) = Paced(null, delivered.Add);
        long period = Stopwatch.Frequency / 30;
        Array.Clear(source);
        update(address, 2, 2, 32);
        tick(0);

        // Shrink, then rotate and change color without changing the byte count.
        update(address, 8, 8, 32);
        tick(1);
        update(address, 5, 3, 32);
        tick(2);
        for (int i = 2; i < source.Length; i += 4) source[i] = 255;
        update(address, 3, 5, 32);
        tick(3);
        Array.Clear(source); // The native buffer expires before the next poll.
        tick(period - 1);
        if (delivered.Count != 1) throw new Exception("Capture exceeded the rate limit.");
        tick(period);
        tick(2 * period);
        if (delivered.Count != 2 || delivered[1] is not { Width: 2, Height: 4 } ||
            !delivered[1].Pixels.Span.SequenceEqual(new byte[] { 82, 82, 82, 82, 82, 82, 82, 82, 90, 240, 90, 240 }))
            throw new Exception("Lost, corrupted or duplicated the final screen update.");

        // An empty poll must not delay the next update or reclaim the first delivery.
        Array.Fill(source, (byte)255);
        update(address, 2, 2, 32);
        tick(2 * period);
        if (delivered.Count != 3 || delivered[0].Pixels.Span.Overlaps(delivered[2].Pixels.Span) ||
            !delivered[0].Pixels.Span.SequenceEqual(new byte[] { 16, 16, 16, 16, 128, 128 }) ||
            !delivered[2].Pixels.Span.SequenceEqual(new byte[] { 235, 235, 235, 235, 128, 128 }))
            throw new Exception("Expected independently owned frames after resize.");

        delivered.Clear();
        (update, tick) = Paced((8, 8), delivered.Add);
        Array.Clear(source);
        for (int i = 2; i < source.Length; i += 4) source[i] = 255;
        update(address, 8, 8, 32);
        tick(0);
        update(address, 5, 3, 32);
        tick(1);
        update(address, 3, 5, 32);
        tick(period);
        CheckFit(delivered[0], 0, 0);
        CheckFit(delivered[1], 2, 0);

        Expect<ArgumentException>(() => update(address, 1, 2, 32));
        Expect<ArgumentException>(() => update(address, 2, 2, 7));
        Expect<OverflowException>(() => update(address, 2, 2, int.MaxValue));
    }

    static void CheckFit(ScreenFrame frame, int left, int top)
    {
        if (frame.Width != 8 || frame.Height != 8 || frame.Pixels.Length != 96 ||
            frame.Format != VideoLayerFormat.Nv12SrgbBt601 || !frame.Alpha.IsEmpty)
            throw new InvalidOperationException("Unexpected output format.");
        var bytes = frame.Pixels.Span;
        for (int y = 0; y < 8; ++y)
            for (int x = 0; x < 8; ++x)
            {
                bool red = x >= left && y >= top && x < 8 - left && y < 8 - top;
                int uv = 64 + y / 2 * 8 + (x & ~1);
                if (bytes[y * 8 + x] != (red ? 82 : 16) ||
                    bytes[uv] != (red ? 90 : 128) || bytes[uv + 1] != (red ? 240 : 128))
                    throw new InvalidOperationException($"Unexpected color or padding at {x},{y}.");
            }
    }
}

static void CheckAllocations()
{
    const int width = 640, height = 360, stride = width * 4 + 16, bytes = width * height * 3 / 2;
    int frames = 0;
    var (update, tick) = Paced(null, _ => frames++);
    var pin = GCHandle.Alloc(new byte[stride * height], GCHandleType.Pinned);
    try
    {
        var address = pin.AddrOfPinnedObject();
        update(address, width, height, stride);
        tick(0);
        frames = 0;
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 1; i <= 60; ++i)
        {
            update(address, width, height, stride);
            tick(i * Stopwatch.Frequency / 60);
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        // Allow one owned NV12 array per delivery plus small runtime overhead.
        if (frames != 30 || allocated > 30L * (bytes + 4096))
            throw new Exception($"Expected 30 owned frames for 60 inputs, got {frames} frames and {allocated} bytes.");
        Console.WriteLine($"PASS {width}x{height} desktop 60 inputs, 30 deliveries, {allocated} managed bytes.");
    }
    finally { pin.Free(); }
}

static void Expect<T>(Action action) where T : Exception
{
    try { action(); }
    catch (T) { return; }
    throw new InvalidOperationException($"Expected {typeof(T).Name}.");
}

static class Xcb
{
    [DllImport("libxcb.so.1")] public static extern nint xcb_connect(nint name, nint screen);
    [DllImport("libxcb.so.1")] public static extern uint xcb_grab_server_checked(nint connection);
    [DllImport("libxcb.so.1")] public static extern nint xcb_request_check(nint connection, uint cookie);
    [DllImport("libxcb.so.1")] public static extern int xcb_connection_has_error(nint connection);
    [DllImport("libxcb.so.1")] public static extern void xcb_disconnect(nint connection);
}
