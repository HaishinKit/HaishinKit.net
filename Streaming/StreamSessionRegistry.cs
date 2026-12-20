using HaishinKit.Mixer.Screens;
using System.Collections.Concurrent;

namespace HaishinKit.Streaming;

/// <summary>Resolves publishing and playback sessions by URI scheme.</summary>
/// <remarks>Registrations are scoped to this registry and override protocol registrations for their mode.</remarks>
public sealed class StreamSessionRegistry
{
    /// <summary>Used by StreamSessionFactory and MediaMixer. New registries start empty and are isolated.</summary>
    public static StreamSessionRegistry Default { get; } = new();

    private readonly ConcurrentDictionary<string, IStreamProtocol> protocols = new(StringComparer.OrdinalIgnoreCase);

    internal void AddProtocol(string scheme, IStreamProtocol protocol) => protocols[scheme] = protocol;

    internal IStreamProtocol RequireProtocol(string scheme) =>
        protocols.TryGetValue(scheme, out var protocol) ? protocol :
            throw new ArgumentException($"No streaming provider registered for scheme '{scheme}'.", "destination");

    private readonly ConcurrentDictionary<string, Func<Uri, IStreamSession>> publishers =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string,
        Func<Uri, CancellationToken, Task<(IStreamPlayback Playback, Task Completion)>>> players =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Registers or replaces a publisher factory. Return a new transport for each call.</summary>
    public void RegisterPublisher(string scheme, Func<Uri, IStreamSession> factory)
    {
        ValidateScheme(scheme);
        ArgumentNullException.ThrowIfNull(factory);
        publishers[scheme] = factory;
    }

    /// <summary>Registers or replaces a playback connector. Return playback after it is ready.</summary>
    /// <remarks>Return a fresh playback transport and its lifetime task on each call.
    /// If startup fails or is canceled before returning, the connector owns cleanup.
    /// The registry copies decoded frame buffers before exposing them to session consumers.</remarks>
    public void RegisterPlayback(string scheme,
        Func<Uri, CancellationToken, Task<(IStreamPlayback Playback, Task Completion)>> connector)
    {
        ValidateScheme(scheme);
        ArgumentNullException.ThrowIfNull(connector);
        players[scheme] = connector;
    }

    /// <summary>Creates a transport using this registry. A custom publisher takes precedence.</summary>
    public IStreamSession CreatePublisher(string destination, string? bearerToken = null)
    {
        Uri endpoint = ParseDestination(destination);
        return publishers.TryGetValue(endpoint.Scheme, out var factory)
            ? factory(endpoint) : RequireProtocol(endpoint.Scheme).CreatePublisher(destination, bearerToken);
    }

    /// <summary>Creates an inactive publishing session with a fresh transport per connection.</summary>
    public StreamSession CreatePublishingSession(string destination, StreamPublishFormat format) =>
        CreatePublishingSession(destination, format, null);

    public StreamSession CreatePublishingSession(string destination, StreamPublishFormat format, string? bearerToken)
    {
        Uri endpoint = ParseDestination(destination);
        ArgumentNullException.ThrowIfNull(format);
        if (publishers.TryGetValue(endpoint.Scheme, out var factory))
            return new StreamSession(() => factory(endpoint), format);
        var protocol = RequireProtocol(endpoint.Scheme);
        return new StreamSession(() => protocol.CreatePublisher(destination, bearerToken), format);
    }

    /// <summary>Creates an inactive playback session using this registry.</summary>
    public StreamSession CreatePlaybackSession(string destination) => CreatePlayback(destination, new(default));

    public StreamSession CreatePlaybackSession(string destination, StreamTrackSelection tracks,
        string? whepBearerToken = null, VideoStreamCodec whepVideoCodec = VideoStreamCodec.H264AnnexB,
        IReadOnlyList<string>? iceServers = null, Srt.SrtCallerOptions? srtOptions = null,
        bool rtmpHlgPlayback = false, Codecs.VideoCodecRegistry? videoCodecs = null,
        bool useVulkanAv1Decoder = false, bool waitForRtmpPlayStart = true) =>
        CreatePlayback(destination, new(tracks, whepBearerToken, whepVideoCodec, iceServers, srtOptions,
            rtmpHlgPlayback, videoCodecs, useVulkanAv1Decoder, waitForRtmpPlayStart));

    internal StreamSession CreatePlayback(string destination, PlaybackRequest request)
    {
        Uri endpoint = ParseDestination(destination);
        if (request.UseVulkanAv1 && endpoint.Scheme is not ("rtmp" or "rtmps"))
            throw new ArgumentException("Explicit Vulkan AV1 playback requires RTMP.", "useVulkanAv1Decoder");
        return players.TryGetValue(endpoint.Scheme, out var connector)
            ? new StreamSession(async (_, _, _, token) =>
            {
                var (playback, completion) = await connector(endpoint, token).ConfigureAwait(false);
                return (playback is IConnectionStatisticsSource source
                    ? new PlaybackWithStatistics(playback, source) : new RegisteredPlayback(playback), completion);
            })
            : RequireProtocol(endpoint.Scheme).CreatePlayback(destination, request);
    }

    internal void ValidateEncoding(string destination, Mixer.MediaMixerEncoding encoding)
    {
        var endpoint = ParseDestination(destination);
        if (!publishers.ContainsKey(endpoint.Scheme))
            RequireProtocol(endpoint.Scheme).ValidateEncoding(encoding);
    }

    private static Uri ParseDestination(string destination)
    {
        ArgumentNullException.ThrowIfNull(destination);
        string value = destination.Trim();
        // Uri requires a host. Make the implicit listener mode explicit for
        // custom connectors that pass the normalized URL back to the SDK.
        if (value.StartsWith("srt://:", StringComparison.OrdinalIgnoreCase))
        {
            value = "srt://0.0.0.0" + value[6..];
            int query = value.IndexOf('?');
            if (query < 0)
                value += "?mode=listener";
            else if (!value[(query + 1)..].Split('&').Any(pair => pair.StartsWith("mode=", StringComparison.Ordinal)))
                value += "&mode=listener";
        }
        if (!Uri.TryCreate(value, UriKind.Absolute, out var endpoint))
            throw new ArgumentException("An absolute stream URI is required.", nameof(destination));
        return endpoint;
    }

    private static void ValidateScheme(string scheme)
    {
        ArgumentNullException.ThrowIfNull(scheme);
        if (!Uri.CheckSchemeName(scheme))
            throw new ArgumentException("A valid URI scheme is required.", nameof(scheme));
    }

    private class RegisteredPlayback(IStreamPlayback playback) : IStreamPlayback
    {
        private readonly object lifetimeGate = new();
        private bool disposing;

        public ScreenFrame? GetVideo()
        {
            lock (lifetimeGate)
            {
                if (disposing || playback.GetVideo() is not { } frame)
                    return null;
                return frame with { Pixels = frame.Pixels.ToArray(), Alpha = frame.Alpha.ToArray() };
            }
        }

        public ScreenAudioFrame? GetAudio(long firstSample, int samplesPerChannel)
        {
            lock (lifetimeGate)
            {
                if (disposing || playback.GetAudio(firstSample, samplesPerChannel) is not { } frame)
                    return null;
                return frame with { Samples = frame.Samples.ToArray() };
            }
        }

        public ValueTask DisposeAsync()
        {
            lock (lifetimeGate)
            {
                if (disposing)
                    return ValueTask.CompletedTask;
                disposing = true;
            }
            return playback.DisposeAsync();
        }
    }

    private sealed class PlaybackWithStatistics(IStreamPlayback playback, IConnectionStatisticsSource source)
        : RegisteredPlayback(playback), IConnectionStatisticsSource
    {
        public ConnectionStatistics GetStatistics(bool resetInterval = false) => source.GetStatistics(resetInterval);
    }
}
