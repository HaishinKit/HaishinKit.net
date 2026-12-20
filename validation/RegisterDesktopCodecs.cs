using System.Runtime.CompilerServices;
using HaishinKit.Codecs;

internal static class RegisterDesktopCodecs
{
    [ModuleInitializer]
    internal static void Initialize()
    {
        SoftwareCodecs.RegisterAll();
        HaishinKit.Streaming.StreamingProtocols.RegisterAll();
    }
}
