using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Threading.Channels;
using HaishinKit.Streaming.Rtmp;

namespace HaishinKit.Streaming.Srt;

public enum SrtRelayState { Listening, Receiving, Idle, Connecting, ForwardingTs, WaitingForKeyFrame, InvalidMedia, Retrying, PublishingRtmp }

/// <summary>Fans one SRT listener out to native SRT callers and encoded RTMP publishers.
/// Status is reported from worker threads with index -1 for the input or a zero-based destination index.</summary>
public sealed class SrtRelay(IPEndPoint input, string? password,
    string[] urls, Action<int, SrtRelayState> status)
{
    public static bool IsSupported(string url) => IsSupported(url, null);

    public static bool IsSupported(string url, IPEndPoint? listener)
    {
        try { return Validate(url, listener); }
        catch (UriFormatException) { return false; }
        catch (ArgumentException) { return false; }
        catch (NetworkInformationException) { return false; }
    }

    private static bool Validate(string url, IPEndPoint? listener)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
        _ = uri.IdnHost;
        if (uri.Scheme is "rtmp" or "rtmps") return RtmpPublisher.TryGetDestination(url, out _);
        if (uri.Scheme != "srt" || SrtDestination.Parse(url) is not { Mode: SrtConnectionMode.Caller } target)
            return false;
        if (listener == null || target.Port != listener.Port) return true;
        if (uri.IsLoopback || target.Host.TrimEnd('.').Equals("localhost", StringComparison.OrdinalIgnoreCase))
            return !IsSelf(listener.Address, IPAddress.Loopback) && !IsSelf(listener.Address, IPAddress.IPv6Loopback);
        return !IPAddress.TryParse(target.Host, out var address) || !IsSelf(listener.Address, address);
    }

    private static bool IsSelf(IPAddress bind, IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (bind.IsIPv4MappedToIPv6) bind = bind.MapToIPv4();
        if (address.AddressFamily != bind.AddressFamily) return false;
        bool wildcard = bind.Equals(IPAddress.Any) || bind.Equals(IPAddress.IPv6Any);
        if (!wildcard) return address.Equals(bind);
        return IPAddress.IsLoopback(address) || NetworkInterface.GetAllNetworkInterfaces().Any(n =>
            n.GetIPProperties().UnicastAddresses.Any(a => a.Address.Equals(address)));
    }

    public Task RunAsync(CancellationToken stop)
    {
        var endpoint = (IPEndPoint)input.Create(input.Serialize());
        var destinations = urls.ToArray();
        if (destinations.Length == 0 || !destinations.All(url => IsSupported(url, endpoint)))
            throw new ArgumentException("Expected SRT caller, RTMPS or local RTMP destinations.");
        return Task.Run(() => ListenAsync(endpoint, destinations, stop), stop);
    }

    private async Task ListenAsync(IPEndPoint endpoint, string[] destinations, CancellationToken stop)
    {
        using var listener = SrtSocket.Listen(endpoint, password, 16, new SrtListenerOptions());
        var buffer = new byte[SrtSocket.PayloadBytes];
        while (!stop.IsCancellationRequested)
        {
            status(-1, SrtRelayState.Listening);
            using var peer = listener.Accept(stop);
            status(-1, SrtRelayState.Receiving);
            using var session = CancellationTokenSource.CreateLinkedTokenSource(stop);
            using var inputEnded = CancellationTokenSource.CreateLinkedTokenSource(stop);
            var local = listener.LocalEndpoint;
            var outputs = destinations.Select((url, index) => new Output(url, index, status, local)).ToArray();
            var tasks = outputs.Select(output => output.RunAsync(session.Token, inputEnded.Token, stop)).ToArray();
            try
            {
                while (!stop.IsCancellationRequested)
                {
                    int size = peer.Receive(buffer);
                    if (size == 0) continue;
                    var packet = buffer.AsSpan(0, size).ToArray();
                    foreach (var output in outputs) output.Post(packet);
                }
            }
            catch (IOException)
            {
                // Stop retries now. Bound stalled writes, but allow acknowledged SRT packets
                // to reach the negotiated delivery time unless Studio itself is stopped.
                inputEnded.Cancel();
                foreach (var output in outputs) output.Complete();
                session.CancelAfter(1000);
                await Task.WhenAll(tasks);
            }
            finally
            {
                session.Cancel();
                await Task.WhenAll(tasks);
                for (int i = 0; i < destinations.Length; i++) status(i, SrtRelayState.Idle);
            }
        }
    }

    private sealed class Output(string url, int index, Action<int, SrtRelayState> status, IPEndPoint local)
    {
        private sealed class Attempt(CancellationTokenSource stop)
        {
            public readonly Channel<byte[]> Queue = Channel.CreateBounded<byte[]>(2048);
            public CancellationTokenSource Stop => stop;
            // 0 connecting, 1 dropped during handshake, 2 sending.
            private int phase;

            public bool Post(byte[] packet)
            {
                if (Queue.Writer.TryWrite(packet)) return true;
                return Interlocked.CompareExchange(ref phase, 1, 0) != 2;
            }

            public bool Connected()
            {
                if (Interlocked.CompareExchange(ref phase, 2, 0) == 0) return false;
                // Discard only the stale backlog. Resume at the live edge.
                int count = Queue.Reader.Count;
                for (int i = 0; i < count; i++) Queue.Reader.TryRead(out _);
                Interlocked.Exchange(ref phase, 2);
                return true;
            }
        }
        private volatile Attempt? active;

        public void Complete() => active?.Queue.Writer.TryComplete();

        // A slow server loses only its own connection. Never block the SRT receive loop.
        public void Post(byte[] packet)
        {
            var current = active;
            if (current == null || current.Post(packet)) return;
            if (Interlocked.CompareExchange(ref active, null, current) != current) return;
            try { _ = current.Stop.CancelAsync(); }
            catch (ObjectDisposedException) { /* Already disconnected. */ }
        }

        public async Task RunAsync(CancellationToken stop, CancellationToken inputEnded, CancellationToken deliveryStop)
        {
            while (!inputEnded.IsCancellationRequested && !stop.IsCancellationRequested)
            {
                using var attempt = CancellationTokenSource.CreateLinkedTokenSource(stop);
                var connection = new Attempt(attempt);
                var queue = connection.Queue;
                // Register before yielding so the first PAT, PMT and IDR reach every output.
                active = connection;
                await Task.Yield();
                try
                {
                    if (inputEnded.IsCancellationRequested) return;
                    if (SrtDestination.Parse(url) is { } target)
                    {
                        status(index, SrtRelayState.Connecting);
                        using var socket = await target.ConnectAsync(attempt.Token,
                            allowAddress: address => target.Port != local.Port || !IsSelf(local.Address, address));
                        connection.Connected();
                        status(index, SrtRelayState.ForwardingTs);
                        await foreach (var packet in queue.Reader.ReadAllAsync(attempt.Token))
                        {
                            attempt.Token.ThrowIfCancellationRequested();
                            socket.Send(packet);
                        }
                        socket.Flush(attempt.Token, deliveryStop);
                    }
                    else
                    {
                        status(index, SrtRelayState.WaitingForKeyFrame);
                        await new RelayRemuxer().PublishAsync(url, queue.Reader, s => status(index, s),
                            connection.Connected, attempt.Token);
                    }
                    return;
                }
                catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
                catch (Exception error)
                {
                    if (inputEnded.IsCancellationRequested) return;
                    status(index, error is InvalidDataException or NotSupportedException
                        ? SrtRelayState.InvalidMedia : SrtRelayState.Retrying);
                }
                finally { active = null; }
                try { await Task.Delay(2000, inputEnded); }
                catch (OperationCanceledException) { return; }
            }
        }
    }
}
