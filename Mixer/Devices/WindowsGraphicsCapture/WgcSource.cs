using System.Runtime.InteropServices;
using Size = HaishinKit.Mixer.Devices.WindowsGraphicsCapture.WgcInterop.Size;
using static HaishinKit.Interop.Windows.ComInterop;
using static HaishinKit.Mixer.Devices.WindowsGraphicsCapture.WgcInterop;

namespace HaishinKit.Mixer.Devices.WindowsGraphicsCapture;

internal sealed class WgcSource : IDisposable
{
    private readonly CaptureDevice11 device;
    private readonly WgcFrameWait wait;
    private readonly Closed closed = new();
    private readonly CaptureRect? monitorArea;
    private readonly Size? fixedCanvas;
    internal Size Canvas { get; private set; }
    internal bool MonitorChanged { get; private set; }
    private nint item, pool, session, staging;
    private long? subscription;
    private Size size;
    private CaptureRect area;
    internal bool Ready { get; private set; }

    internal WgcSource(CaptureDevice11 device, WgcFrameWait wait, nint handle, Size? canvas, CaptureRect? monitorArea)
    {
        this.device = device;
        this.wait = wait;
        this.monitorArea = monitorArea;
        fixedCanvas = canvas;
        try
        {
            item = CreateItem(handle, monitorArea == null);
            subscription = Subscribe(item, closed);
            size = GetSize(item, 7); // GraphicsCaptureItem.Size
            pool = CreatePool(device.Direct3D, size);
            session = CreateSession(pool, item);
            Allocate();
            wait.Start();
            Start(session);
        }
        catch { Dispose(); throw; }
    }

    private void Allocate()
    {
        Canvas = fixedCanvas ?? WindowsScreenCapture.SourceSize(size.Width, size.Height);
        staging = device.CreateStaging(size);
        area = monitorArea ?? new CaptureRect(0, 0, size.Width, size.Height).Fit((Canvas.Width, Canvas.Height));
        Ready = false;
    }

    internal bool Update(byte[] bgra)
    {
        bool copied;
        try { copied = TryRead(bgra); }
        catch (Exception e) when (wait.Token.IsCancellationRequested && e is COMException or IOException)
        {
            // A pending native read may report device loss while the session stops.
            throw new OperationCanceledException(null, e, wait.Token);
        }
        // Even an empty poll or a GPU readback can cross the deadline.
        wait.Check();
        if (copied) Ready = true;
        return copied;
    }

    private bool TryRead(byte[] bgra)
    {
        if (closed.Stopped)
        {
            if (monitorArea == null) throw new IOException("The shared window closed.");
            MonitorChanged = true;
            return false;
        }

        wait.Check();
        // At low frame rates a complete frame can already be waiting after resize.
        nint frame = GetObject(pool, 7); // TryGetNextFrame
        if (frame == 0)
        {
            if (wait.TryRestart())
            {
                // Recreate can discard the last update of a static, resized window.
                // Restart just this session once to request a fresh initial frame.
                Close(session);
                session = 0;
                Close(pool);
                pool = 0;
                pool = CreatePool(device.Direct3D, size);
                session = CreateSession(pool, item);
                Start(session);
            }
            return false;
        }

        // Drain at most one pool's worth of frames, keeping only the latest.
        Size content;
        try
        {
            wait.Check();
            nint newer = GetObject(pool, 7);
            if (newer != 0)
            {
                Close(frame);
                frame = newer;
            }
            content = GetSize(frame, 8); // Direct3D11CaptureFrame.ContentSize
            wait.Check();
            if (content == size)
                return device.TryCopy(frame, staging, size, bgra, Canvas.Width * 4, area);
        }
        finally { Close(frame); }

        // Resize after returning all outstanding frames. The old texture can
        // contain undefined pixels outside ContentSize and must never be sent.
        if (monitorArea != null)
        {
            MonitorChanged = true;
            return false;
        }
        Recreate(pool, device.Direct3D, content);
        Release(staging);
        staging = 0;
        size = content;
        var previous = Canvas;
        Allocate();
        if (previous == Canvas) Array.Clear(bgra);
        wait.WindowResized();
        return false;
    }

    public void Dispose()
    {
        if (subscription is long token) Unsubscribe(item, token);
        subscription = null;
        Close(session);
        Close(pool);
        Release(item);
        Release(staging);
        session = pool = item = staging = 0;
    }
}
