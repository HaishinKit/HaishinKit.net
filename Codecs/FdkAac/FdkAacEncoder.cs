using HaishinKit.Codecs.Aac;
using System.Runtime.InteropServices;
using HaishinKit.Streaming;
using Microsoft.Win32.SafeHandles;

namespace HaishinKit.Codecs.FdkAac;

internal sealed class FdkAacEncoderFactory : IAudioCodecProvider
{
    public string Identifier => AudioCodecRegistry.FdkAacIdentifier;
    public IReadOnlyCollection<AudioStreamCodec> Codecs => [AudioStreamCodec.AacRaw];

    public bool IsDecoderAvailable => FdkAacDecoder.IsAvailable;

    public IAudioDecoder CreateDecoder(ReadOnlySpan<byte> configuration)
    {
        try { return new FdkAacDecoder(configuration); }
        catch (Exception e) when (OperatingSystem.IsWindows() &&
            e is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException)
        {
            throw new NotSupportedException($"AAC decoding above 48 kHz requires FDK-AAC 2.x ({FdkAacDecoder.Library}).", e);
        }
    }

    public bool IsAvailable(AudioStreamCodec codec, AudioEncoderSettings settings) =>
        (OperatingSystem.IsLinux() ||
         OperatingSystem.IsWindows() && settings.SampleRate is not (44100 or 48000) ||
         OperatingSystem.IsMacOS() && settings.SampleRate > 48000) && codec == AudioStreamCodec.AacRaw &&
        settings.Channels is 1 or 2 && FdkAacDecoder.SampleRates.Contains(settings.SampleRate);

    public IAudioEncoder Create(AudioStreamCodec codec, AudioEncoderSettings settings)
    {
        try { return new FdkAacEncoder(settings); }
        catch (Exception e) when (!OperatingSystem.IsLinux() &&
            e is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException)
        {
            string library = OperatingSystem.IsMacOS() ? FdkAacEncoder.MacLibrary : FdkAacDecoder.Library;
            throw new NotSupportedException($"AAC encoding at {settings.SampleRate} Hz requires FDK-AAC 2.x ({library}).", e);
        }
    }
}

internal sealed unsafe class FdkAacEncoder : IAudioEncoder, IBorrowedAudioEncoder
{
    private readonly EncoderHandle handle;
    private readonly AudioEncoderSettings settings;
    private readonly byte[] configuration;
    private readonly byte[] buffer;
    public int SamplesPerFrame => 1024;
    public int Lookahead { get; }

    internal FdkAacEncoder(AudioEncoderSettings settings)
    {
        this.settings = settings;
        int result = aacEncOpen(out handle, 0, settings.Channels);
        try
        {
            Check(result);
            Check(aacEncoder_SetParam(handle, 0x0100, 2)); // AACENC_AOT: AAC-LC
            Check(aacEncoder_SetParam(handle, 0x0103, settings.SampleRate));
            Check(aacEncoder_SetParam(handle, 0x0106, settings.Channels)); // MODE_1 or MODE_2
            Check(aacEncoder_SetParam(handle, 0x0101, settings.Bitrate));
            Check(aacEncoder_SetParam(handle, 0x0300, 0)); // AACENC_TRANSMUX: TT_MP4_RAW
            Check(aacEncEncode(handle, null, null, null, null));
            EncoderInfo info = default;
            Check(aacEncInfo(handle, &info));
            if (info.InputChannels != settings.Channels || info.FrameLength != SamplesPerFrame ||
                info.ConfigurationSize is < 2 or > 64 || info.MaxOutputBytes <= 0 || info.Delay < 0)
                throw new InvalidOperationException("Unexpected FDK-AAC encoder configuration.");
            Lookahead = info.Delay;
            buffer = new byte[info.MaxOutputBytes];
            configuration = new ReadOnlySpan<byte>(info.Configuration, info.ConfigurationSize).ToArray();
            if (AacLc.Parse(configuration) != (settings.SampleRate, settings.Channels))
                throw new InvalidOperationException("FDK-AAC returned an unexpected AAC rate or channel layout.");
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    public AudioStreamFormat GetStreamFormat() =>
        new(AudioStreamCodec.AacRaw, settings.SampleRate, settings.Channels, configuration.AsSpan().ToArray());

    public byte[] Encode(ReadOnlySpan<short> pcm) => EncodeBorrowed(pcm).ToArray();

    public ReadOnlyMemory<byte> EncodeBorrowed(ReadOnlySpan<short> pcm)
    {
        ObjectDisposedException.ThrowIf(handle.IsClosed, this);
        if (pcm.Length != SamplesPerFrame * settings.Channels)
            throw new ArgumentException("Expected 1024 interleaved PCM16 samples per channel.", nameof(pcm));

        fixed (short* samples = pcm)
        fixed (byte* data = buffer)
        {
            void* input = samples;
            void* output = data;
            int inputId = 0, outputId = 3; // IN_AUDIO_DATA and OUT_BITSTREAM_DATA
            int sampleSize = sizeof(short), byteSize = sizeof(byte);
            int inputBytes = pcm.Length * sampleSize, outputBytes = buffer.Length;
            var source = new BufferDescriptor(1, &input, &inputId, &inputBytes, &sampleSize);
            var destination = new BufferDescriptor(1, &output, &outputId, &outputBytes, &byteSize);
            InputArgs args = new() { SampleCount = pcm.Length };
            OutputArgs written = default;
            Check(aacEncEncode(handle, &source, &destination, &args, &written));
            if (written.SamplesConsumed != pcm.Length || written.Bytes <= 0 || written.Bytes > buffer.Length)
                throw new InvalidOperationException("FDK-AAC did not encode one complete frame.");
            return buffer.AsMemory(0, written.Bytes);
        }
    }

    public void Dispose() => handle.Dispose();

    private static void Check(int status)
    {
        if (status != 0)
            throw new InvalidOperationException($"FDK-AAC encoder returned error 0x{status:X}.");
    }

    private sealed class EncoderHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public EncoderHandle() : base(true) { }
        protected override bool ReleaseHandle()
        {
            nint encoder = handle;
            return aacEncClose(&encoder) == 0;
        }
    }

    // FDK-AAC 2.x AACENC_InfoStruct, AACENC_BufDesc, AACENC_InArgs and AACENC_OutArgs.
    [StructLayout(LayoutKind.Sequential)]
    private struct EncoderInfo
    {
        public int MaxOutputBytes, MaxAncillaryBytes, FillLevel, InputChannels, FrameLength, Delay, CoreDelay;
        public fixed byte Configuration[64];
        public int ConfigurationSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BufferDescriptor(int count, void** data, int* identifiers, int* sizes, int* elementSizes)
    {
        public int Count = count;
        public void** Data = data;
        public int* Identifiers = identifiers;
        public int* Sizes = sizes;
        public int* ElementSizes = elementSizes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct InputArgs { public int SampleCount, AncillaryBytes; }
    [StructLayout(LayoutKind.Sequential)]
    private struct OutputArgs { public int Bytes, SamplesConsumed, AncillaryBytes, Reservoir; }

    private const string Library = FdkAacDecoder.Library;
    internal const string MacLibrary = "libfdk-aac.2.dylib";

    private static int aacEncOpen(out EncoderHandle encoder, int modules, int channels) =>
        OperatingSystem.IsMacOS() ? Mac.aacEncOpen(out encoder, modules, channels) : Native.aacEncOpen(out encoder, modules, channels);
    private static int aacEncoder_SetParam(EncoderHandle encoder, int parameter, int value) =>
        OperatingSystem.IsMacOS() ? Mac.aacEncoder_SetParam(encoder, parameter, value) : Native.aacEncoder_SetParam(encoder, parameter, value);
    private static int aacEncInfo(EncoderHandle encoder, EncoderInfo* info) =>
        OperatingSystem.IsMacOS() ? Mac.aacEncInfo(encoder, info) : Native.aacEncInfo(encoder, info);
    private static int aacEncEncode(EncoderHandle encoder, BufferDescriptor* input, BufferDescriptor* output, InputArgs* args, OutputArgs* written) =>
        OperatingSystem.IsMacOS() ? Mac.aacEncEncode(encoder, input, output, args, written) : Native.aacEncEncode(encoder, input, output, args, written);
    private static int aacEncClose(nint* encoder) =>
        OperatingSystem.IsMacOS() ? Mac.aacEncClose(encoder) : Native.aacEncClose(encoder);

    private static class Native
    {
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int aacEncOpen(out EncoderHandle encoder, int modules, int channels);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int aacEncoder_SetParam(EncoderHandle encoder, int parameter, int value);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int aacEncInfo(EncoderHandle encoder, EncoderInfo* info);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int aacEncEncode(EncoderHandle encoder, BufferDescriptor* input, BufferDescriptor* output, InputArgs* args, OutputArgs* written);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int aacEncClose(nint* encoder);
    }

    private static class Mac
    {
        [DllImport(MacLibrary, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int aacEncOpen(out EncoderHandle encoder, int modules, int channels);
        [DllImport(MacLibrary, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int aacEncoder_SetParam(EncoderHandle encoder, int parameter, int value);
        [DllImport(MacLibrary, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int aacEncInfo(EncoderHandle encoder, EncoderInfo* info);
        [DllImport(MacLibrary, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int aacEncEncode(EncoderHandle encoder, BufferDescriptor* input, BufferDescriptor* output, InputArgs* args, OutputArgs* written);
        [DllImport(MacLibrary, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int aacEncClose(nint* encoder);
    }
}
