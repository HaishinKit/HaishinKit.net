using System.Reflection;
using System.Runtime.InteropServices;
using HaishinKit.Mixer.Graphics;
using HaishinKit.Streaming;
using static HaishinKit.Streaming.VideoStreamCodec;

internal static class CapabilityCheck
{
    // Exercise the real probe with owned synthetic results and no native driver.
    delegate GpuVideoCapabilities Probe(GpuVideoFrame image, ReadOnlyMemory<byte> pixels,
        Func<ReadOnlySpan<GpuVideoLayer>, GpuVideoFrame?> compose, out IReadOnlyList<GpuVideoDiagnostic> diagnostics, int limit);

    public static void Run()
    {
        var probe = typeof(GpuVideoCapabilities).GetMethod("ProbeLayers", BindingFlags.Static | BindingFlags.NonPublic)!
            .CreateDelegate<Probe>();
        var pixels = new byte[16 * 16 * 3 / 2];
        Array.Fill(pixels, (byte)128);
        foreach (var (storage, backend) in new[]
        {
            (VideoSurfaceStorage.DxgiTexture, "media-foundation"),
            (VideoSurfaceStorage.IOSurface, "video-toolbox"),
            (VideoSurfaceStorage.DmaBuf, "vaapi")
        })
        {
            var counters = new Counters();
            using var input = new Image(counters, storage);
            int limit = storage == VideoSurfaceStorage.DmaBuf ? 16 : 128;
            foreach (bool rectangles in new[] { false, true })
            foreach (bool masks in new[] { false, true })
            {
                int calls = 0;
                GpuVideoFrame? Compose(ReadOnlySpan<GpuVideoLayer> layers)
                {
                    if (layers.Length != 2 || layers[0].Frame != input || layers[1].Frame != input ||
                        layers[0].HasMask || layers[1].HasMask != (calls++ == 1) || counters.Live != 1)
                        throw new Exception("Unexpected layer probe or unreleased previous result.");
                    if (!layers[1].HasMask) return rectangles ? input.Retain() : null;
                    if (layers[1].CornerRadius <= 0 || layers[1].Alpha.Length != 256 ||
                        layers[1].Alpha.Span.ContainsAnyExcept((byte)128))
                        throw new Exception("Expected both rounded corners and partial alpha.");
                    return masks ? input.Retain() : throw new NotSupportedException("No mask shader.");
                }
                var caps = probe(input, pixels, Compose, out var diagnostics, limit);
                if (diagnostics.Count != (rectangles ? 0 : 1) + (masks ? 0 : 1) ||
                    !rectangles && diagnostics[0] is not { Stage: GpuVideoStage.Composition, Reason: GpuVideoFailure.Unsupported, Error: null } ||
                    !masks && diagnostics[^1] is not { Stage: GpuVideoStage.MaskedComposition, Reason: GpuVideoFailure.Unsupported, Error: NotSupportedException })
                    throw new InvalidDataException($"Missing or stale {storage} diagnostics.");
                if (caps.Storage != storage || caps.SupportsMasks != masks || calls != 2 ||
                    caps.MaximumLayers != (rectangles || masks ? limit : 1) || counters.Live != 1 || counters.Reads != 0)
                    throw new InvalidDataException($"Incorrect fallback or ownership for {storage}.");
                CheckRoutes(caps, backend);
            }
        }
        CheckRoutes(default, null);
        using var frame = new Image(new Counters(), VideoSurfaceStorage.DmaBuf);
        foreach (var (error, reason) in new (Exception, GpuVideoFailure)[]
        {
            (new NotSupportedException("Bridge", new EntryPointNotFoundException()), GpuVideoFailure.LibraryMissing),
            (new NotSupportedException("Bridge", new BadImageFormatException("DMA-BUF layout mismatch.")), GpuVideoFailure.LibraryMissing),
            (new UnauthorizedAccessException(), GpuVideoFailure.AccessDenied),
            (new UnauthorizedAccessException("/dev/dri", new IOException("Permission denied", 13)), GpuVideoFailure.AccessDenied),
            (new COMException("Denied", unchecked((int)0x80070005)), GpuVideoFailure.AccessDenied),
            (new COMException("DXGI_ERROR_ACCESS_DENIED", unchecked((int)0x887A002B)), GpuVideoFailure.AccessDenied),
            (new COMException("DXGI_ERROR_UNSUPPORTED", unchecked((int)0x887A0004)), GpuVideoFailure.Unsupported),
            (new InvalidOperationException(), GpuVideoFailure.InitializationFailed)
        })
        {
            var result = probe(frame, pixels, _ => throw error, out var failures, 128);
            if (result.MaximumLayers != 1 || failures.Count != 2 ||
                failures.Any(f => f.Reason != reason || !ReferenceEquals(f.Error, error)))
                throw new InvalidDataException($"Expected {reason} and the original exception for {error.Message}.");
        }
        foreach (var error in new Exception[] { new OutOfMemoryException(), new OperationCanceledException() })
        {
            try
            {
                probe(frame, pixels, _ => throw error, out _, 128);
                throw new InvalidDataException("Non-recoverable error was hidden.");
            }
            catch (Exception actual) when (ReferenceEquals(actual, error)) { }
        }
        Console.WriteLine("PASS: native SDR/HLG routing, independent composition probes and pass-through fallback.");
    }

    static void CheckRoutes(GpuVideoCapabilities caps, string? platform)
    {
        bool va = platform == "vaapi";
        foreach (var codec in Enum.GetValues<VideoStreamCodec>().Append((VideoStreamCodec)99))
        foreach (var backend in new string?[] { null, "vaapi", "media-foundation", "video-toolbox", "vulkan", "unknown" })
        {
            bool native = platform != null && (backend == null || backend == platform);
            bool decode = native && codec is H264AnnexB or HevcAnnexB or Av1;
            bool encode = decode && (!va || backend != null) && (codec != Av1 || va);
            if (caps.SupportsDecoderRoute(codec, backend) != decode ||
                caps.SupportsEncoderRoute(codec, backend) != encode ||
                caps.SupportsHlgEncoderRoute(codec, backend) != (encode && codec != H264AnnexB) ||
                caps.SupportsEncoderRoute(codec, backend, -1) || caps.SupportsEncoderRoute(codec, backend, 17))
                throw new InvalidDataException($"Unexpected {platform}/{backend}/{codec} route.");
        }
    }
}
