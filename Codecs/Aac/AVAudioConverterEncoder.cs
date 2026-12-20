using System.Runtime.InteropServices;
using HaishinKit.Streaming;
using Microsoft.Win32.SafeHandles;

namespace HaishinKit.Codecs.Aac;

internal sealed class AVAudioConverterEncoderFactory : IAudioEncoderFactory
{
    internal const string Id = "av-audio-converter";
    public string Identifier => Id;
    public IReadOnlyCollection<AudioStreamCodec> Codecs => [AudioStreamCodec.AacRaw];
    public bool IsAvailable(AudioStreamCodec codec, AudioEncoderSettings settings) =>
        OperatingSystem.IsMacOS() && codec == AudioStreamCodec.AacRaw &&
        settings.SampleRate <= 48000 && AacLc.SampleRates.Contains(settings.SampleRate) && settings.Channels is 1 or 2;
    public IAudioEncoder Create(AudioStreamCodec codec, AudioEncoderSettings settings) =>
        new AVAudioConverterEncoder(settings);
}

// Each instance is confined to its creating processing thread, like other audio backends.
internal sealed unsafe class AVAudioConverterEncoder : IAudioEncoder, IBorrowedAudioEncoder
{
    private readonly EncoderHandle handle;
    private readonly AudioEncoderSettings settings;
    private readonly byte[] buffer;
    public int SamplesPerFrame => 1024;
    public int Lookahead { get; }

    internal AVAudioConverterEncoder(AudioEncoderSettings settings)
    {
        this.settings = settings;
        try
        {
            Check(CreateNative(settings.SampleRate, settings.Channels, settings.Bitrate,
                out nint native, out int delay, out int capacity));
            handle = new EncoderHandle(native);
            try
            {
                if (handle.IsInvalid || delay < 0 || capacity <= 0)
                    throw new InvalidOperationException("Invalid AVAudioConverter configuration.");
                Lookahead = delay;
                buffer = new byte[capacity];
            }
            catch { handle.Dispose(); throw; }
        }
        catch (DllNotFoundException error)
        {
            throw new NotSupportedException("macOS AAC encoding requires libhkaac.dylib. Build Codecs/Aac/native/build.sh.", error);
        }
    }

    public AudioStreamFormat GetStreamFormat()
    {
        ObjectDisposedException.ThrowIf(handle.IsClosed, this);
        int index = AacLc.SampleRates.IndexOf(settings.SampleRate);
        int asc = 0x1000 | (index << 7) | (settings.Channels << 3);
        return new(AudioStreamCodec.AacRaw, settings.SampleRate, settings.Channels,
            new byte[] { (byte)(asc >> 8), (byte)asc });
    }

    public byte[] Encode(ReadOnlySpan<short> pcm) => EncodeBorrowed(pcm).ToArray();

    public ReadOnlyMemory<byte> EncodeBorrowed(ReadOnlySpan<short> pcm)
    {
        ObjectDisposedException.ThrowIf(handle.IsClosed, this);
        if (pcm.Length != SamplesPerFrame * settings.Channels)
            throw new ArgumentException("Expected 1024 interleaved PCM16 samples per channel.", nameof(pcm));
        fixed (short* input = pcm)
        fixed (byte* output = buffer)
        {
            Check(EncodeNative(handle, input, pcm.Length, output, buffer.Length, out int length));
            if (length <= 0 || length > buffer.Length)
                throw new InvalidOperationException("AVAudioConverter did not return one AAC packet.");
            return buffer.AsMemory(0, length);
        }
    }

    public void Dispose() => handle.Dispose();

    private static void Check(int status)
    {
        if (status != 0)
            throw new InvalidOperationException($"AVAudioConverter AAC conversion failed ({status}). Check the PCM format and bitrate.");
    }

    private sealed class EncoderHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        internal EncoderHandle(nint native) : base(true) => SetHandle(native);
        protected override bool ReleaseHandle() { DestroyNative(handle); return true; }
    }

    private const string Library = "hkaac";
    [DllImport(Library, EntryPoint = "hk_aac_create")]
    private static extern int CreateNative(int rate, int channels, int bitrate, out nint handle, out int delay, out int capacity);
    [DllImport(Library, EntryPoint = "hk_aac_encode")]
    private static extern int EncodeNative(EncoderHandle handle, short* input, int count, byte* output, int capacity, out int length);
    [DllImport(Library, EntryPoint = "hk_aac_destroy")]
    private static extern void DestroyNative(nint handle);
}
