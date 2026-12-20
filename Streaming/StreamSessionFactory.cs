namespace HaishinKit.Streaming;

/// <summary>Creates sessions using the protocols registered on StreamSessionRegistry.Default.</summary>
public static partial class StreamSessionFactory
{
    /// <summary>Creates an inactive publisher for a registered destination.</summary>
    public static IStreamSession CreatePublisher(string destination, string? whipBearerToken = null) =>
        StreamSessionRegistry.Default.CreatePublisher(destination, whipBearerToken);
}
