using HaishinKit.Streaming.WebRtc;

namespace HaishinKit.Streaming;

/// <summary>SDK live transports that consume or copy borrowed mixer packets before each send completes.
/// The mixer configures the transport once before publishing, on the session worker.</summary>
internal interface IMixerPublisher
{
    bool ReordersVideo => false;
    bool SupportsOpusTrim => false;

    void ConfigureMixer(bool useEncoderDecodeTime, Func<byte[]>? h264Probe,
        IReadOnlyDictionary<byte, Func<byte[]>>? renditionProbes);
}

/// <summary>Transport feedback for streams where the peer can accept a subset of the offered tracks.</summary>
internal interface INegotiatedPublisher : IConnectionStatisticsSource
{
    WhipMediaTracks AcceptedTracks { get; }
    bool TrySendAudio(StreamSample sample, CancellationToken cancellation);
    bool ConsumeKeyFrameRequest();
}
