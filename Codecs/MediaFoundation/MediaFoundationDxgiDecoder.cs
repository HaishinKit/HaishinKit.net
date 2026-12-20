using System.Runtime.InteropServices;
using HaishinKit.Interop.MediaFoundation;
using HaishinKit.Mixer.Graphics;
using HaishinKit.Streaming;

namespace HaishinKit.Codecs.MediaFoundation;

/// <summary>Explicit hardware decoder delivering borrowed limited-range BT.601 NV12 textures on one MTA worker.</summary>
/// <remarks>Use the default decoder when D3D11 decoding is unavailable or color conversion is needed.
/// A decoded texture is copied within the GPU before returning the decoder's reusable surface.</remarks>
public sealed class MediaFoundationDxgiDecoder : IVideoDecoder
{
    private readonly MediaFoundationRuntime runtime;
    private readonly bool requireIdr;
    private readonly DxgiVideoDevice? ownedDevice;
    private H264PlaybackDecoder? decoder;
    private H264PlaybackDecoder Active => decoder ?? throw new ObjectDisposedException(nameof(MediaFoundationDxgiDecoder));

    public MediaFoundationDxgiDecoder(DxgiVideoDevice device, VideoStreamCodec codec, GpuVideoDecoderOutput output)
        : this(device ?? throw new ArgumentNullException(nameof(device)), codec, output, null) { }

    /// <summary>On an MTA worker, negotiate a synchronous AV1 MFT with a D3D11 manager
    /// and decoder-provided NV12 samples. Individual streams can still fail at decode time.</summary>
    public static bool IsAv1Supported(DxgiVideoDevice? device = null)
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            using var probe = new MediaFoundationDxgiDecoder(device, VideoStreamCodec.Av1,
                static (_, _, _) => { }, null);
            return true;
        }
        catch (Exception error) when (GpuVideoCapabilities.Recoverable(error)) { return false; }
    }

    internal static IVideoDecoder CreatePlayback(DxgiVideoDevice? device, VideoStreamCodec codec,
        GpuVideoDecoderOutput output, VideoDecoderOutput host, bool requireHardware) =>
        new MediaFoundationDxgiDecoder(device, codec, output, host, requireHardware);

    private MediaFoundationDxgiDecoder(DxgiVideoDevice? device, VideoStreamCodec codec, GpuVideoDecoderOutput output,
        VideoDecoderOutput? host, bool requireHardware = false)
    {
        ArgumentNullException.ThrowIfNull(output);
        if (codec is not (VideoStreamCodec.H264AnnexB or VideoStreamCodec.HevcAnnexB or VideoStreamCodec.Av1))
            throw new NotSupportedException("DXGI decoding requires H.264, HEVC or AV1.");
        requireIdr = codec == VideoStreamCodec.H264AnnexB;
        bool hevc = codec == VideoStreamCodec.HevcAnnexB;
        bool av1 = codec == VideoStreamCodec.Av1;
        runtime = new();
        try
        {
            try
            {
                device ??= ownedDevice = new DxgiVideoDevice();
                decoder = new(null, hevc: hevc, output: host, device: device, gpuOutput: output, av1: av1,
                    requireDecoderSamples: requireHardware);
                decoder.Initialize();
            }
            catch (Exception error) when (!requireHardware && !av1 && host != null && error is COMException or NotSupportedException
                or NotImplementedException // GetAttributes may return E_NOTIMPL on a host-only MFT.
                or InvalidCastException or ArgumentException or UnauthorizedAccessException
                or DllNotFoundException or EntryPointNotFoundException)
            {
                // Before the first input only. Never replay a partially consumed bitstream.
                decoder?.Dispose();
                ownedDevice?.Dispose();
                ownedDevice = null;
                decoder = new(null, hevc: hevc, output: host, gpuOutput: output);
                decoder.Initialize();
            }
        }
        catch { Dispose(); throw; }
    }

    public void Push(ReadOnlySpan<byte> data, TimeSpan presentationTime, TimeSpan? decodeTime = null) =>
        Active.Push(data, presentationTime, dts: decodeTime);

    public void Reset() => Active.Reset(requireIdr);
    public void Drain() => Active.Drain();

    public void Dispose()
    {
        var active = decoder;
        decoder = null;
        using (runtime)
        using (ownedDevice) active?.Dispose();
    }
}
