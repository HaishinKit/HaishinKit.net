using System.Net;
using System.Runtime.ExceptionServices;
using HaishinKit.Codecs;
using HaishinKit.Streaming.Srt;

namespace HaishinKit.Streaming;

public static partial class StreamSessionFactory
{
    /// <summary>Creates an inactive publishing session with reusable connection lifecycle.</summary>
    public static StreamSession CreatePublishingSession(string destination, StreamPublishFormat format,
        string? whipBearerToken = null) =>
        StreamSessionRegistry.Default.CreatePublishingSession(destination, format, whipBearerToken);

    /// <summary>Creates an inactive RTMP(S), native SRT, or WHEP playback session.</summary>
    /// <remarks>videoCodecs selects SDR decoders for this RTMP, SRT or WHEP input only.
    /// RTMP HLG and explicit Vulkan AV1 use their dedicated paths. SRT listener URLs
    /// wait for a peer. Use CreateSrtListenerSession for a persistent listener.
    /// By default RTMP waits for Play.Start or media. Set waitForRtmpPlayStart to false
    /// to open after sending play and allow publishers to arrive later.</remarks>
    public static StreamSession CreatePlaybackSession(string destination, string? whepBearerToken = null,
        VideoStreamCodec whepVideoCodec = VideoStreamCodec.H264AnnexB, IReadOnlyList<string>? iceServers = null,
        SrtCallerOptions? srtOptions = null, bool rtmpHlgPlayback = false,
        VideoCodecRegistry? videoCodecs = null, bool useVulkanAv1Decoder = false,
        bool waitForRtmpPlayStart = true) =>
        CreatePlaybackSession(destination, default(StreamTrackSelection), whepBearerToken, whepVideoCodec,
            iceServers, srtOptions, rtmpHlgPlayback, videoCodecs, useVulkanAv1Decoder, waitForRtmpPlayStart);

    /// <summary>Select one video and one audio track for the lifetime of this playback session.</summary>
    [System.Runtime.CompilerServices.OverloadResolutionPriority(-1)]
    public static StreamSession CreatePlaybackSession(string destination, StreamTrackSelection tracks, string? whepBearerToken = null,
        VideoStreamCodec whepVideoCodec = VideoStreamCodec.H264AnnexB, IReadOnlyList<string>? iceServers = null,
        SrtCallerOptions? srtOptions = null, bool rtmpHlgPlayback = false,
        VideoCodecRegistry? videoCodecs = null, bool useVulkanAv1Decoder = false,
        bool waitForRtmpPlayStart = true)
    {
        return StreamSessionRegistry.Default.CreatePlayback(destination,
            new(tracks, whepBearerToken, whepVideoCodec, iceServers, srtOptions, rtmpHlgPlayback,
                videoCodecs, useVulkanAv1Decoder, waitForRtmpPlayStart));
    }

    /// <summary>Creates a session that delivers playback to registered outputs on connect.</summary>
    /// <remarks>Register outputs before connecting. The session drives their callbacks until close.
    /// Use CreatePlaybackSession to retain a caller-driven playback loop.</remarks>
    public static StreamSession CreateManagedPlaybackSession(string destination, string? whepBearerToken = null,
        VideoStreamCodec whepVideoCodec = VideoStreamCodec.H264AnnexB, IReadOnlyList<string>? iceServers = null,
        SrtCallerOptions? srtOptions = null, bool rtmpHlgPlayback = false,
        VideoCodecRegistry? videoCodecs = null, bool useVulkanAv1Decoder = false) =>
        CreateManagedPlaybackSession(destination, default(StreamTrackSelection), whepBearerToken, whepVideoCodec,
            iceServers, srtOptions, rtmpHlgPlayback, videoCodecs, useVulkanAv1Decoder);

    /// <summary>Select one video and one audio track for the lifetime of this playback session.</summary>
    [System.Runtime.CompilerServices.OverloadResolutionPriority(-1)]
    public static StreamSession CreateManagedPlaybackSession(string destination, StreamTrackSelection tracks, string? whepBearerToken = null,
        VideoStreamCodec whepVideoCodec = VideoStreamCodec.H264AnnexB, IReadOnlyList<string>? iceServers = null,
        SrtCallerOptions? srtOptions = null, bool rtmpHlgPlayback = false,
        VideoCodecRegistry? videoCodecs = null, bool useVulkanAv1Decoder = false)
    {
        var session = CreatePlaybackSession(destination, tracks, whepBearerToken, whepVideoCodec, iceServers,
            srtOptions, rtmpHlgPlayback, videoCodecs, useVulkanAv1Decoder);
        session.SetAutomaticPlayback();
        return session;
    }

    /// <summary>Creates a loopback RTMP listener. ConnectAsync completes after binding.
    /// Use port zero for an ephemeral port. The session accepts successive publishers until closed.</summary>
    public static StreamSession CreateRtmpListenerSession(int port, VideoCodecRegistry? videoCodecs = null,
        bool rtmpHlgPlayback = false, bool useVulkanAv1Decoder = false) =>
        CreateRtmpListenerSession(port, default(StreamTrackSelection), videoCodecs, rtmpHlgPlayback, useVulkanAv1Decoder);

    /// <summary>Select one video and one audio track for the lifetime of this playback session.</summary>
    [System.Runtime.CompilerServices.OverloadResolutionPriority(-1)]
    public static StreamSession CreateRtmpListenerSession(int port, StreamTrackSelection tracks, VideoCodecRegistry? videoCodecs = null,
        bool rtmpHlgPlayback = false, bool useVulkanAv1Decoder = false) =>
        ((IRtmpProtocol)StreamSessionRegistry.Default.RequireProtocol("rtmp"))
            .Listen(port, tracks, videoCodecs, rtmpHlgPlayback, useVulkanAv1Decoder);

    /// <summary>Creates a persistent native SRT listener on a selected IPv4 address.
    /// ConnectAsync completes after binding. LocalEndpoint reports the port assigned for port zero.</summary>
    public static StreamSession CreateSrtListenerSession(IPAddress address, int port,
        SrtListenerOptions? options = null, string? passphrase = null, int keyLength = 16,
        VideoCodecRegistry? videoCodecs = null) =>
        CreateSrtListenerSession(address, port, default(StreamTrackSelection), options, passphrase, keyLength, videoCodecs);

    /// <summary>Select one video and one audio track for the lifetime of this playback session.</summary>
    [System.Runtime.CompilerServices.OverloadResolutionPriority(-1)]
    public static StreamSession CreateSrtListenerSession(IPAddress address, int port, StreamTrackSelection tracks,
        SrtListenerOptions? options = null, string? passphrase = null, int keyLength = 16,
        VideoCodecRegistry? videoCodecs = null) =>
        ((ISrtProtocol)StreamSessionRegistry.Default.RequireProtocol("srt"))
            .Listen(address, port, tracks, options, passphrase, keyLength, videoCodecs);

    internal static async Task<(IStreamPlayback, Task)> ConnectInputAsync(IStreamPlayback input,
        Func<TaskCompletionSource, Task> start, Func<Exception?> getFailure, CancellationToken cancellation)
    {
        try
        {
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            cancellation.ThrowIfCancellationRequested();
            if (input is IPlaybackPreparation preparation)
            {
                await preparation.PrepareAsync(cancellation).ConfigureAwait(false);
                cancellation.ThrowIfCancellationRequested();
            }
            Task worker = start(ready);
            await Task.WhenAny(ready.Task, worker).WaitAsync(cancellation).ConfigureAwait(false);
            if (!ready.Task.IsCompleted)
            {
                await worker.ConfigureAwait(false);
                ExceptionDispatchInfo.Throw(getFailure() ?? new IOException("Playback ended before the transport became ready."));
            }
            return (input, ObserveInputAsync(worker, getFailure));
        }
        catch
        {
            await input.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static async Task ObserveInputAsync(Task worker, Func<Exception?> getFailure)
    {
        await worker.ConfigureAwait(false);
        if (getFailure() is { } error)
            ExceptionDispatchInfo.Throw(error);
    }
}
