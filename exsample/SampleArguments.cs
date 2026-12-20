namespace RtmpMonitor;

internal static class SampleArguments
{
    // Interop and the full Studio check configure their own endpoints and codecs.
    private static bool UseStartupOptions(string[] args) =>
        !args.Any(arg => arg is "--interop-publish" or "--interop-receive") &&
        (!args.Contains("--studio-smoke") || args.Contains("--smoke"));

    internal static bool Smoke(string[] args) => args.Contains("--smoke") && UseStartupOptions(args);

    internal static bool LocalMonitor(string[] args) =>
        UseStartupOptions(args) && (args.Contains("--monitor") || args.Contains("--smoke"));

    internal static bool SupportsNvdec => HaishinKit.Codecs.CodecCapabilities.HardwareDecoders
        .Any(route => route.Backend == "nvdec");

    internal static bool Nvdec(string[] args)
    {
        if (!UseStartupOptions(args) || !args.Contains("--nvdec")) return false;
        if (!SupportsNvdec) throw new NotSupportedException("--nvdec requires a Windows or Linux target with NVDEC support.");
        return true;
    }

    internal static void ApplyCodecs(string[] args, OutputViewModel output)
    {
        if (!UseStartupOptions(args)) return;
        // Keep the original flag precedence, independent of command-line order.
        string video = args.Contains("--vp8") ? "VP8" : args.Contains("--vp9") ? "VP9" :
            args.Contains("--hevc") ? "HEVC" : args.Contains("--av1") ? "AV1" : "H.264";
        output.CodecIndex = Array.IndexOf(output.Codecs, video);
        output.AudioCodecIndex = args.Contains("--opus") ? Array.IndexOf(output.AudioCodecs, "Opus") :
            args.Contains("--aac") ? Array.IndexOf(output.AudioCodecs, "AAC-LC") : CodecChoices.DefaultAudioIndex;
        if (!CodecChoices.TryGet(output.CodecIndex, output.AudioCodecIndex, out _, out _))
            throw new NotSupportedException("The selected codec is unavailable.");
    }
}
