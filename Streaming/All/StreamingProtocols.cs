namespace HaishinKit.Streaming;

/// <summary>Register all streaming providers with a private registry or the SDK's default factory.</summary>
public static class StreamingProtocols
{
    public static StreamSessionRegistry UseAll(this StreamSessionRegistry registry) =>
        registry.UseRtmp().UseSrt().UseWebRtc();

    public static void RegisterAll() => StreamSessionRegistry.Default.UseAll();
}
