using System.Diagnostics;
using System.IO;
using HaishinKit.Mixer.Graphics;
using System.Runtime.InteropServices;
using HaishinKit.Mixer.Video;
using HaishinKit.Mixer.Screens;
using Microsoft.Win32.SafeHandles;

namespace HaishinKit.Codecs.VulkanVideo;

/// <summary>Decodes complete low-overhead AV1 temporal units using Vulkan Video.</summary>
public sealed unsafe class VulkanAv1Decoder : IDisposable
{
    private const string Library = "hkvulkanav1";
    private readonly object gate = new();
    private readonly DecoderHandle handle;
    private readonly bool hlg;
#if HAISHINKIT_VULKAN
    private VulkanVideoCompositor? transfer;
    private readonly Action<GpuVideoFrame?, ScreenFrame?, TimeSpan>? receive;
    private readonly AutomaticVideoDecoder.HostOutput host;

    internal VulkanAv1Decoder(bool hlg, Action<GpuVideoFrame?, ScreenFrame?, TimeSpan> receive,
        AutomaticVideoDecoder.HostOutput host) : this(hlg)
    {
        this.receive = receive;
        this.host = host;
        try { transfer = VulkanVideoCompositor.ForDecoder(handle, hlg); }
        catch (Exception error) when (OptionalVulkan.Recoverable(error))
        {
            Trace.TraceWarning("Vulkan AV1 device handoff unavailable: {0}", error.Message);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    private void DisableTransfer(Exception error)
    {
        OptionalVulkan.Release(ref transfer);
        Trace.TraceWarning("Vulkan AV1 copy unavailable: {0}", error.Message);
    }
#endif
    private bool finished;
    private bool failed;

    /// <summary>Checks whether the optional native AV1 backend is installed.</summary>
    public static bool IsLibraryAvailable() => (OperatingSystem.IsWindows() || OperatingSystem.IsLinux()) &&
        NativeBridgeProbe.Inspect(Library, typeof(VulkanAv1Decoder).Assembly,
            static bridge => bridge.IsLoaded, DllImportSearchPath.AssemblyDirectory);

    /// <summary>Checks whether the Vulkan Video AV1 backend can initialize on this host.</summary>
    /// <remarks>Session creation occurs at the first picture. The driver must support its profile,
    /// dimensions and bit depth, and allow coincident DPB and output images.</remarks>
    public static bool IsSupported()
    {
        if (!IsLibraryAvailable())
            return false;
        try
        {
            using var decoder = new VulkanAv1Decoder();
            return true;
        }
        catch (Exception error) when (error is IOException or DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            return false;
        }
    }

    public VulkanAv1Decoder(bool hlg = false)
    {
        this.hlg = hlg;
        byte* error = stackalloc byte[512];
        ulong adapter = GpuVideoDevices.BindVulkanVideo();
        handle = adapter == 0 ? Create(error, 512) : CreateOnAdapter(adapter, error, 512);
        if (handle.IsInvalid)
        {
            handle.Dispose();
            throw NativeError(error);
        }
    }

    public IReadOnlyList<VulkanAv1Frame> Decode(ReadOnlySpan<byte> obus, TimeSpan presentationTime)
    {
        lock (gate)
        {
            CheckActive();
            if (obus.IsEmpty)
                throw new ArgumentException("Expected AV1 OBUs.", nameof(obus));
            byte* error = stackalloc byte[512];
            fixed (byte* input = obus)
            {
                if (PushNative(handle, input, (nuint)obus.Length, presentationTime.Ticks, error, 512) < 0)
                    throw NativeError(error);
            }
            return ReadFrames(flush: false);
        }
    }

    /// <summary>Ends input and reads delayed pictures. Repeated calls return no pictures.</summary>
    /// <remarks>Cancellation before finishing starts leaves the session open. Once finishing starts,
    /// even an error or cancellation ends input. Create a new decoder for further input.</remarks>
    public IReadOnlyList<VulkanAv1Frame> Drain(CancellationToken cancellationToken = default)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(handle.IsClosed, this);
            if (finished)
                return [];
            CheckActive();
            cancellationToken.ThrowIfCancellationRequested();
            finished = true;
            byte* error = stackalloc byte[512];
            if (Finish(handle, error, 512) < 0)
                throw NativeError(error);
            return ReadFrames(flush: true, cancellationToken);
        }
    }

    private IReadOnlyList<VulkanAv1Frame> ReadFrames(bool flush, CancellationToken cancellationToken = default)
    {
        List<VulkanAv1Frame>? result = null;
        long start = Stopwatch.GetTimestamp();
        byte* error = stackalloc byte[512];
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            NativeFrame frame;
#if HAISHINKIT_VULKAN
            NativeImage image = default;
            int status;
            if (transfer != null)
            {
                try { status = NextImage(handle, out frame, out image, error, 512); }
                catch (EntryPointNotFoundException missing)
                {
                    // An older bridge has not consumed a picture yet. After NextImage
                    // succeeds, only Download may retrieve that same picture.
                    DisableTransfer(missing);
                    status = Next(handle, out frame, error, 512);
                }
            }
            else status = Next(handle, out frame, error, 512);
#else
            int status = Next(handle, out frame, error, 512);
#endif
            if (status < 0)
                throw NativeError(error);
            if (status == 2 || status == 0 && !flush)
                return result ?? [];
            if (status == 1)
            {
                var pts = TimeSpan.FromTicks(frame.Timestamp);
#if HAISHINKIT_VULKAN
                if (receive != null)
                {
                    GpuVideoFrame? gpu = null;
                    if (transfer != null)
                    {
                        if (CanTransfer(frame, hlg))
                        {
                            try
                            {
                                gpu = transfer.CopyPicture(image.Handle, image.Layout, image.Layer,
                                    (int)frame.Width, (int)frame.Height);
                            }
                            catch (Exception error2) when (OptionalVulkan.Recoverable(error2))
                            {
                                DisableTransfer(error2);
                            }
                        }
                        if (gpu == null && Download(handle, ref frame, error, 512) < 0) throw NativeError(error);
                    }
                    using (gpu) receive(gpu, gpu == null ? Pack(frame, host) : null, pts);
                    if (handle.IsClosed) return [];
                    continue;
                }
#endif
                (result ??= []).Add(new VulkanAv1Frame(pts, Pack(frame)));
                continue;
            }
            if (Stopwatch.GetElapsedTime(start) >= TimeSpan.FromSeconds(5))
            {
                failed = true;
                throw new IOException("Timed out draining Vulkan AV1 video.");
            }
            Thread.Sleep(1);
        }
    }

    private ScreenFrame Pack(NativeFrame source, AutomaticVideoDecoder.HostOutput output = default)
    {
        if (source.Width is < 1 or > 8192 || source.Height is < 1 or > 8192 || source.BitDepth is not (8 or 10))
            throw new NotSupportedException("Vulkan AV1 requires 8-bit or 10-bit 4:2:0 video within 8192 × 8192.");
        if (hlg ? source is not { BitDepth: 10, FullRange: 0, Primaries: 9, Transfer: 18, Matrix: 9 } :
            source.Matrix is not (1 or 2 or 5 or 6) || source.Transfer is 16 or 18)
            throw new NotSupportedException(hlg ? "Vulkan AV1 HLG requires limited-range Main10 BT.2020 HLG." :
                "Vulkan AV1 SDR requires BT.601, BT.709 or unspecified matrix coefficients.");

        int sourceWidth = (int)source.Width;
        int sourceHeight = (int)source.Height;
        int width = (sourceWidth + 1) & ~1;
        int height = (sourceHeight + 1) & ~1;
        int luma = width * height;
        int inputBytes = source.BitDepth == 10 ? 2 : 1;
        int outputBytes = hlg ? 2 : 1;
        byte[] pixels = output.Rent((luma + luma / 2) * outputBytes);
        for (int y = 0; y < height; y++)
        {
            var row = pixels.AsSpan(y * width * outputBytes, width * outputBytes);
            CopyRow(source.Y + Math.Min(y, sourceHeight - 1) * sourceWidth * inputBytes, sourceWidth, row);
            if (width != sourceWidth)
                row.Slice((sourceWidth - 1) * outputBytes, outputBytes).CopyTo(row[(sourceWidth * outputBytes)..]);
        }
        for (int y = 0; y < height / 2; y++)
            CopyRow(source.Uv + y * width * inputBytes, width, pixels.AsSpan((luma + y * width) * outputBytes, width * outputBytes));
        if (!hlg && (source.FullRange != 0 || source.Matrix == 1))
            Nv12Color.ToLimitedBt601(pixels, width, luma, source.FullRange != 0, source.Matrix == 1);
        return new ScreenFrame(pixels, width, height)
        {
            Format = hlg ? VideoLayerFormat.P010HlgBt2020 : VideoLayerFormat.Nv12Bt601
        };

        void CopyRow(byte* from, int samples, Span<byte> to)
        {
            if (inputBytes == outputBytes)
                new ReadOnlySpan<byte>(from, samples * inputBytes).CopyTo(to);
            else
                for (int x = 0; x < samples; x++)
                    to[x] = from[2 * x + 1];
        }
    }

    private void CheckActive()
    {
        ObjectDisposedException.ThrowIf(handle.IsClosed, this);
        if (failed || finished)
            throw new InvalidOperationException("The Vulkan AV1 decode session has ended.");
    }

    private IOException NativeError(byte* error)
    {
        failed = true;
        return new IOException(Marshal.PtrToStringUTF8((nint)error) ?? "Vulkan AV1 decoding failed.");
    }

    public void Dispose()
    {
        lock (gate)
        {
#if HAISHINKIT_VULKAN
            try { OptionalVulkan.Release(ref transfer); }
            finally { handle.Dispose(); }
#else
            handle.Dispose();
#endif
        }
    }

#if HAISHINKIT_VULKAN
    // All other pictures still pass through Pack, including 709 normalization,
    // 10-bit SDR down-conversion and replication of odd trailing rows/columns.
    private static bool CanTransfer(NativeFrame frame, bool hlg) =>
        frame is { Width: >= 2 and <= 8192, Height: >= 2 and <= 8192, FullRange: 0 } &&
        ((frame.Width | frame.Height) & 1) == 0 &&
        (hlg ? frame is { BitDepth: 10, Primaries: 9, Transfer: 18, Matrix: 9 } :
            frame is { BitDepth: 8, Matrix: 2 or 5 or 6, Transfer: not (16 or 18) } && (frame.Width & 3) == 0);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeImage
    {
        public ulong Handle;
        public int Layout;
        public uint Layer;
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport(Library, EntryPoint = "hk_vulkan_av1_next_image", CallingConvention = CallingConvention.Cdecl)]
    private static extern int NextImage(DecoderHandle handle, out NativeFrame frame, out NativeImage image, byte* error, nuint capacity);
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport(Library, EntryPoint = "hk_vulkan_av1_download", CallingConvention = CallingConvention.Cdecl)]
    private static extern int Download(DecoderHandle handle, ref NativeFrame frame, byte* error, nuint capacity);
#endif

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeFrame
    {
        public byte* Y;
        public byte* Uv;
        public uint Width, Height, BitDepth, FullRange, Primaries, Transfer, Matrix;
        public long Timestamp;
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport(Library, EntryPoint = "hk_vulkan_av1_create", CallingConvention = CallingConvention.Cdecl)]
    private static extern DecoderHandle Create(byte* error, nuint capacity);
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport(Library, EntryPoint = "hk_vulkan_av1_create_on_adapter", CallingConvention = CallingConvention.Cdecl)]
    private static extern DecoderHandle CreateOnAdapter(ulong adapter, byte* error, nuint capacity);
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport(Library, EntryPoint = "hk_vulkan_av1_push", CallingConvention = CallingConvention.Cdecl)]
    private static extern int PushNative(DecoderHandle handle, byte* data, nuint length, long pts, byte* error, nuint capacity);
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport(Library, EntryPoint = "hk_vulkan_av1_next", CallingConvention = CallingConvention.Cdecl)]
    private static extern int Next(DecoderHandle handle, out NativeFrame frame, byte* error, nuint capacity);
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport(Library, EntryPoint = "hk_vulkan_av1_finish", CallingConvention = CallingConvention.Cdecl)]
    private static extern int Finish(DecoderHandle handle, byte* error, nuint capacity);
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport(Library, EntryPoint = "hk_vulkan_av1_destroy", CallingConvention = CallingConvention.Cdecl)]
    private static extern void Destroy(nint handle);

    private sealed class DecoderHandle() : SafeHandleZeroOrMinusOneIsInvalid(true)
    {
        protected override bool ReleaseHandle()
        {
            Destroy(handle);
            return true;
        }
    }
}
