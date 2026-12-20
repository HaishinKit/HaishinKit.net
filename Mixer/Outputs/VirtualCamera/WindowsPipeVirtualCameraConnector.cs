#if WINDOWS
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using HaishinKit.Mixer.Video;

namespace HaishinKit.Mixer.Outputs;

/// <summary>Per-user, local NV12 pipe transport for a host-owned Windows Media Source.</summary>
public sealed class WindowsPipeVirtualCameraConnector : IVirtualCameraConnector
{
    readonly string pipeName;
    readonly int width, height;
    readonly Func<IDisposable>? activate;
    readonly SemaphoreSlim lease;
    public WindowsPipeVirtualCameraConnector(string pipeName, int width, int height,
        Func<IDisposable>? activate = null, SemaphoreSlim? lease = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pipeName);
        if (pipeName.IndexOfAny(['\\', '/', ':']) >= 0) throw new ArgumentException("Expected a local pipe name.", nameof(pipeName));
        _ = new VirtualCameraVideoFormat(width, height);
        this.pipeName = pipeName; this.width = width; this.height = height;
        this.activate = activate; this.lease = lease ?? new(1, 1);
    }
    public IVirtualCameraConnection Open(VirtualCameraVideoFormat format, CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        ArgumentNullException.ThrowIfNull(format);
        lease.Wait(cancellationToken);
        NamedPipeServerStream? pipe = null; IDisposable? activation = null;
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var acl = new PipeSecurity(); acl.SetAccessRuleProtection(true, false);
            acl.AddAccessRule(new PipeAccessRule(identity.User!, PipeAccessRights.FullControl, AccessControlType.Allow));
            foreach (var sid in new[] { WellKnownSidType.LocalServiceSid, WellKnownSidType.LocalSystemSid })
                acl.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(sid, null), PipeAccessRights.Read, AccessControlType.Allow));
            acl.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null), PipeAccessRights.ReadWrite, AccessControlType.Deny));
            pipe = NamedPipeServerStreamAcl.Create(pipeName, PipeDirection.Out, 1, PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous, 0, 64 * 1024, acl);
            cancellationToken.ThrowIfCancellationRequested();
            activation = activate?.Invoke();
            return new Connection(pipe, activation, lease, format, width, height);
        }
        catch { try { activation?.Dispose(); } finally { try { pipe?.Dispose(); } finally { lease.Release(); } } throw; }
    }
    sealed class Connection : IVirtualCameraConnection
    {
        readonly NamedPipeServerStream pipe;
        readonly IDisposable? activation;
        readonly SemaphoreSlim lease;
        readonly Nv12Compositor compositor = new();
        readonly VideoLayer[] layers = new VideoLayer[1];
        readonly int width, height;
        readonly byte[]? frame;
        readonly VirtualCameraVideoFormat input;
        readonly int x, y, drawWidth, drawHeight;
        int disposed;
        public bool RepeatLastFrame => true;
        public Connection(NamedPipeServerStream pipe, IDisposable? activation, SemaphoreSlim lease, VirtualCameraVideoFormat input, int width, int height)
        {
            this.pipe = pipe; this.activation = activation; this.lease = lease; this.input = input;
            this.width = width; this.height = height;
            if (input.Width != width || input.Height != height) frame = new byte[width * height * 3 / 2];
            double scale = Math.Min((double)width / input.Width, (double)height / input.Height);
            drawWidth = Math.Max(2, (int)(input.Width * scale) & ~1); drawHeight = Math.Max(2, (int)(input.Height * scale) & ~1);
            x = ((width - drawWidth) / 2) & ~1; y = ((height - drawHeight) / 2) & ~1;
        }
        public bool Write(ReadOnlyMemory<byte> nv12, CancellationToken token)
        {
            ObjectDisposedException.ThrowIf(disposed != 0, this);
            if (nv12.Length != input.FrameBytes) throw new ArgumentException("Unexpected input frame.", nameof(nv12));
            ReadOnlyMemory<byte> output = nv12;
            if (frame != null)
            {
                layers[0] = new(nv12, input.Width, input.Height, x, y, drawWidth, drawHeight);
                compositor.Compose(width, height, layers, frame); output = frame;
            }
            try
            {
                if (!pipe.IsConnected) pipe.WaitForConnectionAsync(token).GetAwaiter().GetResult();
                pipe.WriteAsync(output, token).AsTask().GetAwaiter().GetResult(); return true;
            }
            catch (IOException) when (!token.IsCancellationRequested)
            {
                try { pipe.Disconnect(); } catch (InvalidOperationException) { }
                return false;
            }
        }
        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0) return;
            try { pipe.Dispose(); } finally { try { activation?.Dispose(); } finally { lease.Release(); } }
        }
    }
}
#endif
