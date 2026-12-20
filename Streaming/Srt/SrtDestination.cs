using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace HaishinKit.Streaming.Srt;

internal enum SrtConnectionMode { Caller, Listener, Rendezvous }

internal sealed record SrtDestination(string Host, int Port, string? Passphrase, int KeyLength,
    SrtCallerOptions Options, SrtConnectionMode Mode, string? Adapter, int? LocalPort)
{
    internal const int DefaultPort = 9710;

    public string ToUrl()
    {
        int timeout = Options.ConnectTimeoutMilliseconds ?? SrtCallerOptions.DefaultTimeout;
        string mode = Mode.ToString().ToLowerInvariant();
        string query = FormattableString.Invariant($"mode={mode}&transtype=live&connect_timeout={timeout}&pkt_size=1316");
        if (Adapter is not null)
            query += $"&adapter={Uri.EscapeDataString(Adapter)}";
        if (LocalPort is int localPort)
            query += FormattableString.Invariant($"&port={localPort}");
        if (Options.LatencyMilliseconds is int latency)
            query += FormattableString.Invariant($"&latency={latency * 1000L}");
        if (Options.StreamId is { } streamId)
            query += $"&streamid={Uri.EscapeDataString(streamId)}";
        if (Passphrase is not null)
            query += $"&passphrase={Uri.EscapeDataString(Passphrase)}&pbkeylen={KeyLength}";
        return new UriBuilder("srt", Host, Port) { Query = query }.Uri.AbsoluteUri;
    }

    public async Task<SrtSocket> ConnectAsync(CancellationToken cancellation, Action<IPEndPoint>? listenerBound = null,
        Func<IPAddress, bool>? allowAddress = null)
    {
        if (Mode == SrtConnectionMode.Listener)
            return await ListenAsync(cancellation, listenerBound).ConfigureAwait(false);

        IPAddress[] addresses = await Dns.GetHostAddressesAsync(Host, cancellation).ConfigureAwait(false);
        IPAddress[]? localAddresses = Adapter is null ? null :
            await ResolveLocalAsync(Adapter, cancellation).ConfigureAwait(false);
        IOException? lastFailure = null;
        foreach (var address in addresses)
        {
            cancellation.ThrowIfCancellationRequested();
            if (allowAddress != null && !allowAddress(address)) continue;
            try
            {
                var remote = new IPEndPoint(address, Port);
                var local = localAddresses?.FirstOrDefault(candidate => candidate.AddressFamily == address.AddressFamily);
                if (localAddresses is not null && local is null)
                    continue;
                IPEndPoint? bind = Mode == SrtConnectionMode.Rendezvous || Adapter is not null || LocalPort.HasValue
                    ? new IPEndPoint(local ?? Wildcard(address.AddressFamily),
                        LocalPort ?? (Mode == SrtConnectionMode.Rendezvous ? Port : 0))
                    : null;
                var socket = Mode == SrtConnectionMode.Rendezvous
                    ? await Task.Run(() => SrtSocket.RendezvousForDestination(remote, bind!,
                        Passphrase, KeyLength, Options, cancellation), cancellation).ConfigureAwait(false)
                    : await Task.Run(() => SrtSocket.Connect(remote, Passphrase, KeyLength, Options, cancellation, bind),
                        cancellation).ConfigureAwait(false);
                if (cancellation.IsCancellationRequested)
                {
                    socket.Dispose();
                    cancellation.ThrowIfCancellationRequested();
                }
                return socket;
            }
            catch (IOException error)
            {
                lastFailure = error;
            }
        }
        cancellation.ThrowIfCancellationRequested();
        throw new IOException(Mode == SrtConnectionMode.Caller ? "Could not connect to the SRT Listener." :
            "Could not establish the SRT Rendezvous connection.", lastFailure);
    }

    private async Task<SrtSocket> ListenAsync(CancellationToken cancellation, Action<IPEndPoint>? listenerBound)
    {
        // Keep an implicit localhost bind compatible with the default IPv4 Caller.
        IPAddress[] addresses = Adapter is null && Host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            ? [IPAddress.Loopback]
            : await ResolveLocalAsync(Adapter ?? Host, cancellation).ConfigureAwait(false);
        IOException? lastFailure = null;
        foreach (var address in addresses)
        {
            cancellation.ThrowIfCancellationRequested();
            SrtSocket listener;
            try
            {
                listener = SrtSocket.Listen(new IPEndPoint(address, LocalPort ?? Port), Passphrase, KeyLength, Options);
            }
            catch (IOException error)
            {
                lastFailure = error;
                continue;
            }

            using (listener)
            {
                cancellation.ThrowIfCancellationRequested();
                listenerBound?.Invoke(listener.LocalEndpoint);
                var peer = await Task.Run(() => listener.Accept(cancellation), cancellation).ConfigureAwait(false);
                if (cancellation.IsCancellationRequested)
                {
                    peer.Dispose();
                    cancellation.ThrowIfCancellationRequested();
                }
                return peer;
            }
        }
        throw new IOException("Could not bind the SRT Listener.", lastFailure);
    }

    private static Task<IPAddress[]> ResolveLocalAsync(string host, CancellationToken cancellation) =>
        IPAddress.TryParse(host, out var address) ? Task.FromResult<IPAddress[]>([address]) :
            Dns.GetHostAddressesAsync(host, cancellation);

    private static IPAddress Wildcard(AddressFamily family) =>
        family == AddressFamily.InterNetwork ? IPAddress.Any : IPAddress.IPv6Any;

    private static bool IsWildcard(IPAddress address) =>
        address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any) ||
            address.IsIPv4MappedToIPv6 && address.MapToIPv4().Equals(IPAddress.Any);

    private static SrtConnectionMode? ParseMode(string? mode, bool missingHost) => mode switch
    {
        null => missingHost ? SrtConnectionMode.Listener : SrtConnectionMode.Caller,
        "caller" or "client" => SrtConnectionMode.Caller,
        "listener" or "server" => SrtConnectionMode.Listener,
        "rendezvous" => SrtConnectionMode.Rendezvous,
        _ => null,
    };

    public static bool IsHostless(string? value) =>
        value?.StartsWith("srt://:", StringComparison.OrdinalIgnoreCase) == true;

    public static string? NormalizeUri(string? value) =>
        IsHostless(value) ? "srt://0.0.0.0" + value![6..] : value;

    public static SrtDestination? Parse(string? input, SrtCallerOptions? defaults = null)
    {
        string? value = input?.Trim();
        bool missingHost = IsHostless(value);
        if (!Uri.TryCreate(NormalizeUri(value), UriKind.Absolute, out var uri) || uri.Scheme != "srt" ||
            uri.HostNameType is not (UriHostNameType.Dns or UriHostNameType.IPv4 or UriHostNameType.IPv6) ||
            uri.UserInfo.Length != 0 || uri.Fragment.Length != 0 ||
            uri.AbsolutePath is not ("" or "/"))
            return null;

        int port = uri.Port;
        if (port < 0)
        {
            if (missingHost)
                return null;
            port = DefaultPort;
        }

        string host = uri.IdnHost;
        if (host.Length > 255)
            return null;

        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string pair in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int separator = pair.IndexOf('=');
            if (separator <= 0 || !options.TryAdd(pair[..separator], Uri.UnescapeDataString(pair[(separator + 1)..])))
                return null;
        }
        options.Remove("mode", out string? modeText);
        var mode = ParseMode(modeText, missingHost);
        if (mode is null || mode != SrtConnectionMode.Listener &&
            (missingHost || port == 0 || IPAddress.TryParse(host, out var address) && IsWildcard(address)) ||
            options.Remove("transtype", out string? transport) && transport != "live" ||
            options.Remove("pkt_size", out string? packetSize) && packetSize != "1316")
            return null;

        options.Remove("adapter", out string? adapter);
        options.Remove("port", out string? localPortText);
        if (adapter is not null && (adapter.Length > 255 ||
                !IPAddress.TryParse(adapter, out _) && Uri.CheckHostName(adapter) != UriHostNameType.Dns))
            return null;
        int? localPort = null;
        if (localPortText is not null)
        {
            if (!int.TryParse(localPortText, NumberStyles.None, CultureInfo.InvariantCulture, out int parsed) ||
                parsed is < 0 or > 65535)
                return null;
            localPort = parsed;
        }

        bool hasTimeout = options.Remove("connect_timeout", out string? timeoutText);
        bool hasAlias = options.Remove("conntimeo", out string? aliasText);
        if (hasTimeout && hasAlias)
            return null;
        int? timeout = defaults?.ConnectTimeoutMilliseconds;
        if (hasTimeout || hasAlias)
        {
            if (!int.TryParse(timeoutText ?? aliasText, NumberStyles.None, CultureInfo.InvariantCulture, out int parsed))
                return null;
            timeout = parsed;
        }

        int? latency = defaults?.LatencyMilliseconds;
        if (options.Remove("latency", out string? latencyText))
        {
            if (!long.TryParse(latencyText, NumberStyles.None, CultureInfo.InvariantCulture, out long micros) ||
                micros > SrtSocket.MaximumLatencyMilliseconds * 1000L)
                return null;
            latency = (int)((micros + 999) / 1000);
        }
        var settings = new SrtCallerOptions(options.Remove("streamid", out string? streamId) ? streamId : defaults?.StreamId,
            latency, timeout);

        int keyLength = 16;
        options.Remove("passphrase", out string? passphrase);
        if (options.Remove("pbkeylen", out string? encodedKeyLength) &&
            (passphrase is null || !int.TryParse(encodedKeyLength, out keyLength) || keyLength is not (16 or 24 or 32)))
            return null;
        if (!settings.IsValid || options.Count != 0 ||
            passphrase is not null && (passphrase.Contains('\0') || Encoding.UTF8.GetByteCount(passphrase) is < 10 or > 80))
            return null;
        return new(host, port, passphrase, keyLength, settings, mode.Value, adapter, localPort);
    }
}
