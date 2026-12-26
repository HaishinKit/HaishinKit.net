using System.Reflection;
using HaishinKit.Codecs;
using HaishinKit.Mixer.Graphics;
using HaishinKit.Streaming;

// Inspect bindings before any probe or decoder creation. Simulate the target's
// storage profiles even when running a Windows build on a non-Windows host.
internal static class HlgBindingCheck
{
    const BindingFlags Hidden = BindingFlags.NonPublic | BindingFlags.Instance;
    const BindingFlags Static = BindingFlags.NonPublic | BindingFlags.Static;

    internal static void Run()
    {
#if WINDOWS
        Check(VideoSurfaceStorage.DxgiTexture, "media-foundation");
#else
        Check(VideoSurfaceStorage.DmaBuf, "vaapi");
        Check(VideoSurfaceStorage.IOSurface, "video-toolbox");
#endif
        Console.WriteLine("PASS HLG automatic and explicit bindings, device isolation, shared probes and individual budgets");
    }

    static object? Owner(IVideoDecoderFactory selection) => selection.GetType().GetFields(Hidden)
        .Single(f => f.FieldType == selection.GetType()).GetValue(selection);

    static void Check(VideoSurfaceStorage storage, string native)
    {
        var assembly = typeof(VideoCodecRegistry).Assembly;
        var hardware = assembly.GetType("HaishinKit.Codecs.VideoHardware", true)!;
        var routes = assembly.GetType("HaishinKit.Codecs.NativeVideoRoutes", true)!;
        var profile = Activator.CreateInstance(routes, storage)!;
        bool current = profile.Equals(routes.GetProperty("Current", Static)!.GetValue(null));
        var plan = current ? hardware.GetProperty("Current", Static)!.GetValue(null)
            : hardware.GetMethod("Create", Static)!.Invoke(null, [profile]);
        var automatic = hardware.GetMethod("BindAutomaticHlgDecoder", Hidden)!
            .CreateDelegate<Func<string, VideoStreamCodec, VideoCodecRegistry, IVideoDecoderFactory>>(plan);
        var bind = hardware.GetMethod("BindHlgDecoder", Hidden)!
            .CreateDelegate<Func<string, VideoStreamCodec, int?, IVideoDecoderFactory>>(plan);
#if WINDOWS
        static DxgiVideoDevice Device() => (DxgiVideoDevice)System.Runtime.CompilerServices.RuntimeHelpers
            .GetUninitializedObject(typeof(DxgiVideoDevice));
        var device = Device();
        var dxgi = hardware.GetMethod("BindDxgiHlgDecoder", Hidden)!
            .CreateDelegate<Func<string, VideoStreamCodec, DxgiVideoDevice, int, IVideoDecoderFactory>>(plan);
#endif
        foreach (var codec in new[] { VideoStreamCodec.HevcAnnexB, VideoStreamCodec.Av1 })
        foreach (string backend in new[] { native, "nvdec", "vulkan" })
        {
            if (storage == VideoSurfaceStorage.IOSurface && backend != native ||
                backend == "vulkan" && codec != VideoStreamCodec.Av1) continue;
            IVideoDecoderFactory Explicit(int? bytes) => current
                ? CodecCapabilities.CreateHlgDecoderRegistry(backend, codec, bytes.HasValue, bytes ?? 1).HlgDecoder!
                : bind(backend, codec, bytes);
            var host = Explicit(null);
            var retained = Explicit(101);
            var auto = automatic(backend, codec, new VideoCodecRegistry
            {
                SdrMaximumRetainedBytes = 32, Av1MaximumRetainedBytes = 64, HlgMaximumRetainedBytes = 202
            });
            if (Owner(host) != null || !ReferenceEquals(host, Explicit(null)))
                throw new Exception($"Unstable {backend}/{codec} probe.");

            void CheckSelection(IVideoDecoderFactory selection, int limit, object? borrowed = null)
            {
                var type = selection.GetType();
                var factory = (IVideoDecoderFactory)type.GetProperty("Factory", Hidden)!.GetValue(selection)!;
                var actual = factory.GetType().GetProperty("MaximumRetainedBytes", Hidden)?.GetValue(factory);
                if (selection.Identifier != host.Identifier || !selection.Codecs.SequenceEqual([codec]) ||
                    !Equals(type.GetProperty("MaximumRetainedBytes", Hidden)!.GetValue(selection), limit) ||
                    backend is "nvdec" or "vulkan" && !Equals(actual, limit))
                    throw new Exception($"Wrong HLG selection or retention budget for {backend}/{codec}.");
                if (backend == "vulkan" && factory.GetType().GetFields(Hidden)
                    .Single(f => f.FieldType == typeof(bool)).GetValue(factory) is not true)
                    throw new Exception("Bound the SDR Vulkan AV1 decoder for HLG playback.");
                if ((borrowed == null || backend != "media-foundation") && !ReferenceEquals(Owner(selection), host))
                    throw new Exception($"Lost the {backend}/{codec} probe owner.");
#if WINDOWS
                if (factory.GetType().GetFields(Hidden).SingleOrDefault(f => f.FieldType == typeof(DxgiVideoDevice))
                    ?.GetValue(factory) != borrowed)
                    throw new Exception($"Wrong HLG device for {backend}/{codec}.");
#endif
            }
#if WINDOWS
            var shared = automatic(backend, codec, new VideoCodecRegistry
            {
                HlgPlaybackDevice = device, SdrPlaybackDevice = Device(), Av1PlaybackDevice = Device(),
                HlgMaximumRetainedBytes = 303
            });
            CheckSelection(shared, 303, backend == "vulkan" ? null : device);
            if (backend != "vulkan")
            {
                var pinned = !current ? dxgi(backend, codec, device, 404)
                    : backend == "nvdec" ? CodecCapabilities.CreateNvdecPlaybackRegistry(device, codec, true, 404).HlgDecoder!
                    : CodecCapabilities.CreateDxgiHlgPlaybackRegistry(device, codec, 404).HlgDecoder!;
                CheckSelection(pinned, 404, device);
                if (Owner(shared) == null || !ReferenceEquals(Owner(shared), Owner(pinned)) ||
                    backend == "media-foundation" && ReferenceEquals(Owner(shared), Owner(dxgi(backend, codec, Device(), 1))))
                    throw new Exception($"Incorrect borrowed-device probe for {backend}/{codec}.");
            }
            if (backend == "nvdec")
            {
                if (!ReferenceEquals(host, retained) || !ReferenceEquals(host, auto))
                    throw new Exception("Windows NVDEC retained frames without a shared device.");
                continue;
            }
#endif
            CheckSelection(retained, 101);
            CheckSelection(auto, 202);
        }
    }
}
