
namespace HaishinKit.Streaming.Rtmp;

internal interface IRtmpPublication : IDisposable, IConnectionStatisticsSource
{
    RtmpServerCapabilities ServerCapabilities { get; }
    Task ConnectAsync(StreamPublishFormat format, CancellationToken cancellation);
    Task ReceiveControlsAsync(CancellationToken cancellation);
    Task SendMediaAsync(byte type, uint timestamp, ReadOnlyMemory<byte> payload, CancellationToken cancellation);
    Task CloseStreamAsync(CancellationToken cancellation);
}
