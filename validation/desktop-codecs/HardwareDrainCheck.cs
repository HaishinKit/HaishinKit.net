using HaishinKit.Codecs;
using HaishinKit.Mixer.Graphics;
using HaishinKit.Mixer.Video;
using HaishinKit.Streaming;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

// Exercise the real input guards without opening a GPU. Zero handles can be disposed
// safely, and the import resolver prevents a submission or bitrate probe from escaping.
internal static class HardwareDrainCheck
{
    const BindingFlags Hidden = BindingFlags.NonPublic | BindingFlags.Instance;
    static readonly Assembly Sdk = typeof(VideoCodec).Assembly;
    static readonly VideoEncoderSettings Settings = new(160, 96, 30, 400_000);
    static int imports;

    internal static void Run()
    {
        NativeLibrary.SetDllImportResolver(Sdk, (name, _, _) =>
        {
            if (name is not ("hkvideo_hw" or "hkvaapi")) return 0;
            imports++;
            throw new DllNotFoundException(name);
        });
        Check(Nvenc(false), hlg: false);
#if !WINDOWS
        // A failed VA-API flush still ends input. The AV1 wrapper must not open
        // a probe session on a later bitrate change.
        var va = Sdk.GetType("HaishinKit.Codecs.Linux.VaapiVideoEncoder", true)!;
        var encoder = (IVideoEncoder)RuntimeHelpers.GetUninitializedObject(va);
        va.GetField("handle", Hidden)!.SetValue(encoder, EmptyHandle(va));
        va.GetField("settings", Hidden)!.SetValue(encoder, Settings);
        Check(Av1("vaapi", encoder), hlg: true, failDrain: true);
#endif
        Check(Av1("nvenc", Nvenc(true)), hlg: true);
    }

    static object EmptyHandle(Type owner) =>
        Activator.CreateInstance(owner.GetNestedType("Handle", BindingFlags.NonPublic)!, nonPublic: true)!;

    static IVideoEncoder Nvenc(bool hlg)
    {
        var type = Sdk.GetType("HaishinKit.Codecs.NativeHardwareVideoEncoder", true)!;
#if WINDOWS
        var device = RuntimeHelpers.GetUninitializedObject(typeof(DxgiVideoDevice));
        return (IVideoEncoder)Activator.CreateInstance(type.GetNestedType("DxgiEncoder", BindingFlags.NonPublic)!,
            [EmptyHandle(type), device, Settings.Width, Settings.Height, hlg, VideoStreamCodec.Av1, false])!;
#else
        return (IVideoEncoder)Activator.CreateInstance(type.GetNestedType("DmaBufEncoder", BindingFlags.NonPublic)!,
            [EmptyHandle(type), Settings.Width, Settings.Height, false, hlg ? VideoStreamCodec.Av1 : null])!;
#endif
    }

    static IVideoEncoder Av1(string backend, IVideoEncoder inner)
    {
        var type = Sdk.GetType("HaishinKit.Codecs.HardwareHlgEncoderFactory", true)!;
        var factory = Activator.CreateInstance(type, [backend, VideoStreamCodec.Av1]);
        return (IVideoEncoder)Activator.CreateInstance(type.GetNestedType("Av1Encoder", BindingFlags.NonPublic)!,
            [factory, inner, Settings, new byte[] { 0x81, 0, 0x40, 0 }])!;
    }

    static void Check(IVideoEncoder encoder, bool hlg, bool failDrain = false)
    {
        using var session = (VideoCodec)Activator.CreateInstance(typeof(VideoCodec), Hidden, null, [encoder], null)!;
        using var frame = new UnrelatedFrame();
        var gpu = (IGpuVideoEncoder)encoder;
        var header = session.ReadSequenceHeader();
        session.RequestKeyFrame();
        // The active DXGI upload rejects this size. A stopped encoder must reject
        // input before even the upload's size check.
        Reject<ArgumentException>(() => session.Encode([], 0, 1));
        Reject<NotSupportedException>(() => session.EncodeGpu(frame, 0, 1));
#if WINDOWS
        Reject<ArgumentException>(() => gpu.EncodeGpu(frame, 0, 1));
#else
        Reject<NotSupportedException>(() => gpu.EncodeGpu(frame, 0, 1));
#endif
        if (failDrain) Reject<DllNotFoundException>(() => encoder.Drain());
        else if (encoder.Drain().Count != 0) throw new IOException("Unexpected output.");
        if (encoder.Drain().Count != 0 || gpu.CanEncode(frame))
            throw new IOException("Ended encoder accepted input or repeated drain.");
        if (hlg && (header == null || !header.AsSpan().SequenceEqual(encoder.ReadSequenceHeader())))
            throw new IOException("Missing AV1 sequence header after drain.");
        RejectInput<InvalidOperationException>();
        Reject<InvalidOperationException>(() => session.EncodeGpu(frame, 0, 1));
        encoder.Dispose();
        RejectInput<ObjectDisposedException>();
        Reject<ObjectDisposedException>(() => session.EncodeGpu(frame, 0, 1));
        Reject<ObjectDisposedException>(() => encoder.Drain());
        Reject<ObjectDisposedException>(() => encoder.ReadSequenceHeader());
        if (imports != (failDrain ? 1 : 0)) throw new IOException($"Unexpected native calls: {imports}.");
        imports = 0;
        Console.WriteLine($"PASS: {(failDrain ? "VA-API" : "NVENC")} {(hlg ? "AV1 HLG" : "SDR")} input, control and drain guards.");

        void RejectInput<T>() where T : Exception
        {
            Reject<T>(() => encoder.SetTargetBitrate(350_000));
            Reject<T>(() => encoder.Encode([], 0, 1));
            Reject<T>(() => gpu.EncodeGpu(frame, 0, 1));
            Reject<T>(encoder.RequestKeyFrame);
        }
    }

    static void Reject<T>(Action call) where T : Exception
    {
        try { call(); }
        catch (T error) when (error.GetType() == typeof(T)) { return; }
        throw new IOException($"Expected {typeof(T).Name}.");
    }

    sealed class UnrelatedFrame() : GpuVideoFrame(2, 2, VideoLayerFormat.Nv12Bt601, VideoSurfaceStorage.IOSurface)
    {
        public override GpuVideoFrame Retain() => throw new IOException("Unexpected frame retention.");
        public override bool TryCopyTo(Span<byte> destination) => throw new IOException("Unexpected readback.");
        public override void Dispose() { }
    }
}
