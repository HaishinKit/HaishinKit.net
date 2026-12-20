using System.IO;
using HaishinKit.Mixer.Graphics;
using System.Runtime.InteropServices;
using HaishinKit.Mixer.Video;
using HaishinKit.Streaming;
using Microsoft.Win32.SafeHandles;

namespace HaishinKit.Codecs.VulkanVideo;

/// <summary>Encodes tightly packed SDR NV12 frames with Vulkan Video.</summary>
public sealed unsafe class VulkanVideoEncoder : IDisposable
{
    private const string Library = "hkvulkanvideo";
    private readonly object gate = new();
    private readonly EncoderHandle handle;
    private readonly int frameBytes;
    private readonly int width;
    private readonly bool hlg;
    private readonly byte[]? colorConversion;
    private bool failed;
#if HAISHINKIT_VULKAN
    private VulkanVideoCompositor.EncoderInput? shared;
    private WeakReference<VulkanVideoCompositor>? rejected;
    private long retryAt;
    private byte[]? p010Readback;

    private bool Compatible(GpuVideoFrame frame) =>
        frame is VulkanVideoCompositor.Picture { IsClosed: false } && frame.Width == width &&
        frame.ByteCount == frameBytes && (hlg ? frame.Format == VideoLayerFormat.P010HlgBt2020 :
            colorConversion != null && frame.Format == VideoLayerFormat.Nv12Bt601);

    // A failed import is a pre-submit decision. Preserve the encoder, GOP and timestamps
    // by letting this destination use its existing packed path.
    internal bool CanEncode(GpuVideoFrame frame)
    {
        if (!Compatible(frame)) return false;
        var picture = (VulkanVideoCompositor.Picture)frame;
        lock (gate)
        {
            if (handle.IsClosed || failed) return false;
            var owner = picture.Owner;
            if (shared?.Owner == owner) return shared.Available;
            if (Environment.TickCount64 < retryAt && rejected != null && rejected.TryGetTarget(out var last) && last == owner)
                return false;
            shared?.Dispose();
            shared = null;
            try
            {
                Span<byte> identity = stackalloc byte[32];
                fixed (byte* id = identity)
                {
                    if (owner.GetIdentity(identity) && ExportInput(handle, id, out var info) != 0)
                    {
                        shared = new VulkanVideoCompositor.EncoderInput(owner, info);
                        return true;
                    }
                }
            }
            catch (Exception error) when (GpuVideoCapabilities.Recoverable(error) ||
                error is Silk.NET.Core.Loader.SymbolLoadingException) { }
            rejected = new(owner);
            retryAt = Environment.TickCount64 + 1000;
            return false;
        }
    }

    internal void EncodeGpuInto(GpuVideoFrame frame, long timestamp, ref EncodedPacketWriter writer)
    {
        lock (gate)
        {
            if (!Compatible(frame)) throw new NotSupportedException("Incompatible Vulkan input.");
            // A bitrate update can replace the session after the queue's CanEncode check.
            // A later dispatch can also fail while a completed picture is still queued.
            if (!CanEncode(frame) || !shared!.TryWrite((VulkanVideoCompositor.Picture)frame))
            {
                var readback = colorConversion ?? (p010Readback ??= new byte[frameBytes]);
                if (!frame.TryCopyTo(readback)) throw new IOException("Vulkan input readback failed.");
                EncodeInto(readback, timestamp, ref writer, timestamp);
                return;
            }
            // Never retry once the codec may have accepted this timestamp.
            Submit(null, timestamp, timestamp, ref writer);
        }
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport(Library, EntryPoint = "hk_vulkan_video_export_input", CallingConvention = CallingConvention.Cdecl)]
    private static extern int ExportInput(EncoderHandle handle, byte* identity, out VulkanVideoCompositor.SharedInput info);
#endif

    public static bool IsAvailable()
    {
        if ((!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux()) ||
            !NativeLibrary.TryLoad(Library, typeof(VulkanVideoEncoder).Assembly, DllImportSearchPath.AssemblyDirectory, out nint native))
            return false;
        NativeLibrary.Free(native);
        return true;
    }

    /// <summary>Creates a limited-range BT.709 encoder, optionally converting limited-range BT.601 input.</summary>
    public VulkanVideoEncoder(VideoStreamCodec codec, int width, int height, int framesPerSecond, int bitrateKbps, bool inputBt601 = false)
        : this(codec, width, height, framesPerSecond, bitrateKbps, inputBt601, false) { }

    internal VulkanVideoEncoder(VideoStreamCodec codec, int width, int height, int framesPerSecond, int bitrateKbps,
        bool inputBt601, bool hlg)
    {
        if (hlg && (inputBt601 || codec != VideoStreamCodec.HevcAnnexB))
            throw new NotSupportedException("Vulkan HLG requires HEVC with P010 input.");
        this.hlg = hlg;
        if (codec is not (VideoStreamCodec.H264AnnexB or VideoStreamCodec.HevcAnnexB))
            throw new ArgumentOutOfRangeException(nameof(codec));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(framesPerSecond);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(bitrateKbps);
        if (((width | height) & 1) != 0)
            throw new ArgumentException("4:2:0 requires even frame dimensions.");
        frameBytes = checked(width * height * 3 / (hlg ? 1 : 2));
        this.width = width;
        colorConversion = inputBt601 ? new byte[frameBytes] : null;
        Span<byte> error = stackalloc byte[512];
        fixed (byte* message = error)
        {
            ulong adapter = GpuVideoDevices.BindVulkanVideo();
            uint hevc = codec == VideoStreamCodec.HevcAnnexB ? 1u : 0u;
            handle = hlg
                ? CreateHevcHlg(adapter, (uint)width, (uint)height, (uint)framesPerSecond, (uint)bitrateKbps, message, (nuint)error.Length)
                : adapter == 0
                ? Create(hevc, (uint)width, (uint)height, (uint)framesPerSecond, (uint)bitrateKbps, message, (nuint)error.Length)
                : CreateOnAdapter(adapter, hevc, (uint)width, (uint)height, (uint)framesPerSecond, (uint)bitrateKbps, message, (nuint)error.Length);
            if (handle.IsInvalid)
            {
                handle.Dispose();
                throw new IOException(Marshal.PtrToStringUTF8((nint)message) ?? "Could not initialize Vulkan Video.");
            }
        }
    }

    /// <summary>Returns one Annex B access unit, with parameter sets included on IDR pictures.</summary>
    public EncodedSample Encode(ReadOnlySpan<byte> nv12, long timestamp)
    {
        EncodedPacketWriter writer = default;
        EncodeInto(nv12, timestamp, ref writer);
        return writer.Single!;
    }

    internal void EncodeInto(ReadOnlySpan<byte> nv12, long timestamp, ref EncodedPacketWriter writer, long? dts = null)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(handle.IsClosed, this);
            if (failed)
                throw new InvalidOperationException("The Vulkan Video encoder has failed.");
            if (nv12.Length != frameBytes)
                throw new ArgumentException("Expected one tightly packed input frame.", nameof(nv12));

            if (colorConversion is not null)
            {
                nv12.CopyTo(colorConversion);
                Nv12Color.Bt601ToLimitedBt709(colorConversion, width, frameBytes * 2 / 3);
                nv12 = colorConversion;
            }

            fixed (byte* pixels = nv12) Submit(pixels, timestamp, dts, ref writer);
        }
    }

    private void Submit(byte* pixels, long timestamp, long? dts, ref EncodedPacketWriter writer)
    {
        Span<byte> error = stackalloc byte[512];
        fixed (byte* message = error)
        {
            if (EncodeNative(handle, pixels, timestamp, out byte* data, out nuint length, out int key,
                message, (nuint)error.Length) == 0)
            {
                failed = true;
                throw new IOException(Marshal.PtrToStringUTF8((nint)message) ?? "Vulkan Video encoding failed.");
            }
            try
            {
                var packet = new ReadOnlySpan<byte>(data, checked((int)length));
                if (hlg && key != 0)
                {
                    // Require both a Main10 SPS and limited-range BT.2020 HLG on the wire.
                    failed = true;
                    HevcHlgSps.Validate(packet, requireMain10: true);
                    failed = false;
                }
                writer.Add(packet, timestamp, dts, key != 0);
            }
            finally { GC.KeepAlive(handle); }
        }
    }

    internal void Configure(int kbps, uint gop)
    {
        lock (gate)
        {
            if (ConfigureNative(handle, (uint)kbps, gop) == 0)
            {
                failed = true;
                throw new IOException("The Vulkan Video encoder rejected the rate control settings.");
            }
        }
    }

    internal void RequestKeyFrame()
    {
        lock (gate)
            RequestIdr(handle);
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport(Library, EntryPoint = "hk_vulkan_video_configure", CallingConvention = CallingConvention.Cdecl)]
    private static extern int ConfigureNative(EncoderHandle handle, uint kbps, uint gop);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport(Library, EntryPoint = "hk_vulkan_video_request_idr", CallingConvention = CallingConvention.Cdecl)]
    private static extern void RequestIdr(EncoderHandle handle);

    public void Dispose()
    {
        lock (gate)
        {
            handle.Dispose();
#if HAISHINKIT_VULKAN
            shared?.Dispose();
            shared = null;
#endif
        }
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport(Library, EntryPoint = "hk_vulkan_video_create_hevc_hlg", CallingConvention = CallingConvention.Cdecl)]
    private static extern EncoderHandle CreateHevcHlg(ulong adapter, uint width, uint height, uint fps, uint kbps, byte* error, nuint capacity);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport(Library, EntryPoint = "hk_vulkan_video_create_on_adapter", CallingConvention = CallingConvention.Cdecl)]
    private static extern EncoderHandle CreateOnAdapter(ulong adapter, uint hevc, uint width, uint height, uint fps, uint kbps, byte* error, nuint capacity);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport(Library, EntryPoint = "hk_vulkan_video_create", CallingConvention = CallingConvention.Cdecl)]
    private static extern EncoderHandle Create(uint hevc, uint width, uint height, uint fps, uint kbps, byte* error, nuint capacity);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport(Library, EntryPoint = "hk_vulkan_video_encode", CallingConvention = CallingConvention.Cdecl)]
    private static extern int EncodeNative(EncoderHandle handle, byte* pixels, long timestamp, out byte* data, out nuint length,
        out int key, byte* error, nuint capacity);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport(Library, EntryPoint = "hk_vulkan_video_destroy", CallingConvention = CallingConvention.Cdecl)]
    private static extern void Destroy(nint handle);

    private sealed class EncoderHandle() : SafeHandleZeroOrMinusOneIsInvalid(true)
    {
        protected override bool ReleaseHandle()
        {
            Destroy(handle);
            return true;
        }
    }
}
