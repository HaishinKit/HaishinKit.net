using System.Net;
using HaishinKit.Containers.MpegTs;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace HaishinKit.Streaming.Srt;

/// <summary>A native SRT live-mode message socket. MPEG-TS packets are supplied by the host.</summary>
public sealed unsafe partial class SrtSocket : IDisposable
{
    public const int PayloadBytes = TransportStreamWriter.BatchBytes;
    // Each direction has a 16-bit latency value in the SRT handshake.
    public const int MaximumLatencyMilliseconds = ushort.MaxValue;
    private const int ReceiveSync = 2, SendTimeout = 13, ReceiveTimeout = 14, ConnectTimeout = 36, Latency = 23, ReceiveLatency = 43, PeerLatency = 44, StreamIdOption = 46;
    private const int RendezvousOption = 12;
    private const int PassphraseOption = 26, EncryptionKeyLength = 27;
    private const int Connecting = 4, Connected = 5;
    private const int UnknownRejectReason = 0, TimeoutRejectReason = 16;
    private const int WouldReceiveBlock = 6002, TimedOut = 6003;
    private static readonly Lazy<bool> Runtime = new(() =>
    {
        if (Native.srt_startup() != 0)
            throw Error("startup");
        AppDomain.CurrentDomain.ProcessExit += (_, _) => Native.srt_cleanup();
        return true;
    });

    private readonly SocketHandle handle;
    private readonly bool listener;
    public string? StreamId { get; private set; }

    /// <summary>Gets the local IP address and port of a bound or connected socket.</summary>
    public IPEndPoint LocalEndpoint
    {
        get
        {
            var address = new SocketAddress(AddressFamily.Unspecified, 128);
            int length = address.Size;
            fixed (byte* buffer = address.Buffer.Span)
                Check(Native.srt_getsockname(handle, buffer, &length), "get local endpoint");
            address.Size = length;
            var template = address.Family == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any;
            return (IPEndPoint)new IPEndPoint(template, 0).Create(address);
        }
    }

    private SrtSocket(int socket, bool listener)
    {
        if (socket == -1)
            throw Error("open");
        handle = new SocketHandle(socket);
        this.listener = listener;
    }

    public static SrtSocket Connect(IPEndPoint endpoint) => Open(endpoint, false);
    public static SrtSocket Listen(IPEndPoint endpoint) => Open(endpoint, true);
    public static SrtSocket Connect(IPEndPoint endpoint, SrtCallerOptions options) =>
        Connect(endpoint, null, 16, options);
    public static SrtSocket Listen(IPEndPoint endpoint, SrtListenerOptions options) =>
        Listen(endpoint, null, 16, options);

    /// <summary>Connects an SRT caller with optional encryption, an explicit local bind, and cancellation.</summary>
    public static SrtSocket Connect(IPEndPoint endpoint, string? passphrase, int keyLength, SrtCallerOptions options,
        CancellationToken cancellation = default, IPEndPoint? local = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!options.IsValid)
            throw new ArgumentException("Invalid SRT Caller options.", nameof(options));
        return Open(endpoint, false, passphrase, keyLength, options, cancellation: cancellation, local: local);
    }

    /// <summary>Starts a native SRT listener with optional encryption.</summary>
    public static SrtSocket Listen(IPEndPoint endpoint, string? passphrase, int keyLength, SrtListenerOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        return Open(endpoint, true, passphrase, keyLength, listenerOptions: options);
    }

    internal static SrtSocket Listen(IPEndPoint endpoint, string? passphrase, int keyLength, SrtCallerOptions options) =>
        Open(endpoint, true, passphrase, keyLength, callerOptions: options);

    /// <summary>Connects two bound SRT peers in rendezvous mode.</summary>
    /// <remarks>The caller option's connection timeout is the deadline for this operation.</remarks>
    public static SrtSocket Rendezvous(IPEndPoint remote, IPEndPoint local, string? passphrase,
        int keyLength, SrtCallerOptions options, CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(local);
        ArgumentNullException.ThrowIfNull(options);
        if (!options.IsValid)
            throw new ArgumentException("Invalid SRT Rendezvous options.", nameof(options));
        return Open(remote, false, passphrase, keyLength, options, cancellation: cancellation, local: local, rendezvous: true);
    }

    // Existing URI sessions retain the native rendezvous handshake timeout.
    internal static SrtSocket RendezvousForDestination(IPEndPoint remote, IPEndPoint local, string? passphrase,
        int keyLength, SrtCallerOptions options, CancellationToken cancellation) =>
        Open(remote, false, passphrase, keyLength, options, cancellation: cancellation, local: local,
            rendezvous: true, useNativeRendezvousTimeout: true);

    private static SrtSocket Open(IPEndPoint endpoint, bool listen, string? passphrase = null, int keyLength = 16,
        SrtCallerOptions? callerOptions = null, SrtListenerOptions? listenerOptions = null, CancellationToken cancellation = default,
        IPEndPoint? local = null, bool rendezvous = false, bool useNativeRendezvousTimeout = false)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        if (endpoint.AddressFamily is not (AddressFamily.InterNetwork or AddressFamily.InterNetworkV6) ||
            !listen && endpoint.Port == 0)
            throw new ArgumentException("An IP endpoint is required and remote ports must be nonzero.", nameof(endpoint));
        if (passphrase is not null)
        {
            if (keyLength is not (16 or 24 or 32))
                throw new ArgumentOutOfRangeException(nameof(keyLength));
            if (passphrase.Contains('\0') || Encoding.UTF8.GetByteCount(passphrase) is < 10 or > 80)
                throw new ArgumentException("An SRT passphrase must be 10 to 80 UTF-8 bytes with no null character.", nameof(passphrase));
        }
        cancellation.ThrowIfCancellationRequested();
        _ = Runtime.Value;
        var socket = new SrtSocket(Native.srt_create_socket(), listen);
        try
        {
            SocketAddress serialized = endpoint.Serialize();
            ReadOnlySpan<byte> address = serialized.Buffer.Span[..serialized.Size];
            if (passphrase is not null)
            {
                Check(Native.srt_setsockflag(socket.handle, EncryptionKeyLength, &keyLength, sizeof(int)), "set encryption key length");
                byte[] secret = Encoding.UTF8.GetBytes(passphrase);
                try
                {
                    fixed (byte* bytes = secret)
                        Check(Native.srt_setsockflag(socket.handle, PassphraseOption, bytes, secret.Length), "set passphrase");
                }
                finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(secret); }
            }
            if (callerOptions?.LatencyMilliseconds is int latency)
                socket.SetIntegerOption(Latency, latency, "set receiver and peer latency");
            if (listenerOptions?.ReceiveLatencyMilliseconds is int receiveLatency)
                socket.SetIntegerOption(ReceiveLatency, receiveLatency, "set receiver latency");
            if (!listen && callerOptions?.StreamId is { Length: > 0 } streamId)
            {
                byte[] utf8 = Encoding.UTF8.GetBytes(streamId);
                fixed (byte* bytes = utf8)
                    Check(Native.srt_setsockflag(socket.handle, StreamIdOption, bytes, utf8.Length), "set stream ID");
                socket.StreamId = streamId;
            }
            if (rendezvous)
            {
                byte enabled = 1;
                Check(Native.srt_setsockflag(socket.handle, RendezvousOption, &enabled, 1), "set rendezvous mode");
            }
            if (local is not null)
            {
                SocketAddress localAddress = local.Serialize();
                fixed (byte* pointer = localAddress.Buffer.Span)
                    Check(Native.srt_bind(socket.handle, pointer, localAddress.Size), "bind local endpoint");
            }
            fixed (byte* pointer = address)
            {
                if (listen)
                {
                    byte async = 0;
                    Check(Native.srt_setsockflag(socket.handle, ReceiveSync, &async, 1), "set listener mode");
                    Check(Native.srt_bind(socket.handle, pointer, address.Length), "bind");
                    Check(Native.srt_listen(socket.handle, 1), "listen");
                }
                else
                {
                    int timeout = callerOptions?.ConnectTimeoutMilliseconds ?? SrtCallerOptions.DefaultTimeout;
                    socket.SetTimeout(ConnectTimeout, timeout);
                    socket.SetTimeout(SendTimeout, 250);
                    socket.SetTimeout(ReceiveTimeout, 250);
                    if (rendezvous)
                        socket.ConnectCancelable(pointer, address.Length, useNativeRendezvousTimeout ? timeout * 10L : timeout, cancellation);
                    else if (cancellation.CanBeCanceled)
                        socket.ConnectCancelable(pointer, address.Length, timeout, cancellation);
                    else
                        Check(Native.srt_connect(socket.handle, pointer, address.Length), "connect");
                }
            }
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private void ConnectCancelable(byte* address, int length, long timeoutMilliseconds, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        byte synchronous = 0;
        Check(Native.srt_setsockflag(handle, ReceiveSync, &synchronous, 1), "start asynchronous connect");
        Check(Native.srt_connect(handle, address, length), "connect");

        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            cancellation.ThrowIfCancellationRequested();
            int state = Native.srt_getsockstate(handle);
            if (state == Connected)
                break;
            if (state != Connecting)
            {
                int reason = Native.srt_getrejectreason(handle);
                if (reason == TimeoutRejectReason)
                    throw new IOException("The native SRT connection timed out.");
                string? description = reason == UnknownRejectReason ? null :
                    Marshal.PtrToStringAnsi(Native.srt_rejectreason_str(reason));
                throw new IOException(description is null
                    ? $"The native SRT connection ended in socket state {state}."
                    : $"The native SRT connection was rejected ({reason}): {description}.");
            }
            if (elapsed.ElapsedMilliseconds >= timeoutMilliseconds)
                throw new IOException("The native SRT connection timed out.");
            cancellation.WaitHandle.WaitOne(20);
        }

        // Restore blocking receive for the established live-mode transport.
        synchronous = 1;
        Check(Native.srt_setsockflag(handle, ReceiveSync, &synchronous, 1), "restore blocking receive");
    }

    public SrtSocket Accept(CancellationToken cancellation = default)
    {
        if (!listener)
            throw new InvalidOperationException("Only a listener can accept connections.");
        while (true)
        {
            cancellation.ThrowIfCancellationRequested();
            int accepted = Native.srt_accept(handle, null, null);
            if (accepted != -1)
            {
                var socket = new SrtSocket(accepted, false);
                try
                {
                    socket.StreamId = socket.ReadStreamId();
                    byte sync = 1;
                    Check(Native.srt_setsockflag(socket.handle, ReceiveSync, &sync, 1), "set receive mode");
                    socket.SetTimeout(SendTimeout, 250);
                    socket.SetTimeout(ReceiveTimeout, 250);
                    return socket;
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            }
            int code = Native.srt_getlasterror(null);
            if (code != WouldReceiveBlock)
                throw Error("accept", code);
            cancellation.WaitHandle.WaitOne(20);
        }
    }

    public void Send(ReadOnlySpan<byte> message)
    {
        if (message.IsEmpty || message.Length > PayloadBytes)
            throw new ArgumentOutOfRangeException(nameof(message));
        fixed (byte* data = message)
            Check(Native.srt_sendmsg(handle, data, message.Length, -1, 0), "send");
    }

    /// <summary>Reads one message. Returns zero when no message arrives within the receive timeout.</summary>
    public int Receive(Span<byte> message)
    {
        if (message.Length < PayloadBytes)
            throw new ArgumentException("The buffer must hold a full live-mode SRT message.", nameof(message));
        fixed (byte* data = message)
        {
            int received = Native.srt_recvmsg(handle, data, message.Length);
            if (received >= 0)
                return received;
            int code = Native.srt_getlasterror(null);
            return code is TimedOut or WouldReceiveBlock ? 0 : throw Error("receive", code);
        }
    }

    private string? ReadStreamId()
    {
        byte* bytes = stackalloc byte[513];
        int size = 513;
        Check(Native.srt_getsockflag(handle, StreamIdOption, bytes, &size), "read stream ID");
        return size == 0 ? null : Encoding.UTF8.GetString(bytes, size);
    }

    private void SetTimeout(int option, int milliseconds) => SetIntegerOption(option, milliseconds, "set timeout");

    private void SetIntegerOption(int option, int value, string operation) =>
        Check(Native.srt_setsockflag(handle, option, &value, sizeof(int)), operation);

    internal void Flush(CancellationToken cancellation) => Flush(cancellation, cancellation);

    internal void Flush(CancellationToken cancellation, CancellationToken deliveryCancellation)
    {
        long start = System.Diagnostics.Stopwatch.GetTimestamp();
        while (true)
        {
            cancellation.ThrowIfCancellationRequested();
            nuint pending;
            Check(Native.srt_getsndbuffer(handle, null, &pending), "check send buffer");
            if (pending == 0)
                break;
            if (cancellation.WaitHandle.WaitOne(10))
                cancellation.ThrowIfCancellationRequested();
        }

        // Acknowledged packets can still be waiting in the peer's timestamp-based delivery buffer.
        int latency, size = sizeof(int);
        Check(Native.srt_getsockflag(handle, PeerLatency, &latency, &size), "read peer latency");
        if (latency < 0)
            throw new IOException("Invalid SRT peer latency.");

        // The packet was timestamped before Flush started, so draining the queue counts toward delivery.
        TimeSpan remainingDelivery = TimeSpan.FromMilliseconds(latency + 20L) -
            System.Diagnostics.Stopwatch.GetElapsedTime(start);
        if (remainingDelivery > TimeSpan.Zero)
            deliveryCancellation.WaitHandle.WaitOne(remainingDelivery);
        deliveryCancellation.ThrowIfCancellationRequested();
    }

    private static void Check(int result, string operation)
    {
        if (result < 0)
            throw Error(operation);
    }

    private static IOException Error(string operation, int? code = null) =>
        new($"SRT {operation} failed (libsrt {code ?? Native.srt_getlasterror(null)}).");

    internal bool IsConnected => Native.srt_getsockstate(handle) == Connected;

    public void Dispose() => handle.Dispose();

    private sealed class SocketHandle : SafeHandleMinusOneIsInvalid
    {
        public SocketHandle(int value) : base(true) => SetHandle(value);
        protected override bool ReleaseHandle() => Native.srt_close((int)handle) == 0;
    }

    private static partial class Native
    {
        private const string Library = NativeLibraryNames.Srt;
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int srt_startup();
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int srt_cleanup();
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int srt_create_socket();
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int srt_close(int socket);
        // SRTSOCKET is a signed 32-bit handle. The SafeHandle parameter keeps it alive for each call.
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int srt_setsockflag(SocketHandle socket, int option, void* value, int length);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int srt_getsockflag(SocketHandle socket, int option, void* value, int* length);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int srt_getsndbuffer(SocketHandle socket, nuint* blocks, nuint* bytes);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int srt_bind(SocketHandle socket, byte* address, int length);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int srt_getsockname(SocketHandle socket, byte* address, int* length);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int srt_connect(SocketHandle socket, byte* address, int length);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int srt_getsockstate(SocketHandle socket);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int srt_getrejectreason(SocketHandle socket);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        internal static extern nint srt_rejectreason_str(int reason);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int srt_listen(SocketHandle socket, int backlog);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int srt_accept(SocketHandle socket, byte* address, int* length);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int srt_sendmsg(SocketHandle socket, byte* data, int length, int ttl, int inOrder);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int srt_recvmsg(SocketHandle socket, byte* data, int length);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int srt_getlasterror(int* systemError);
    }
}
