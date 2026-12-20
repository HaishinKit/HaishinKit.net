using HaishinKit.Interop.Windows;
using System.Runtime.InteropServices;
using HaishinKit.Playback;
using HaishinKit.Streaming;
using HaishinKit.Interop.MediaFoundation;

namespace HaishinKit.Codecs.MediaFoundation;

internal sealed class MediaFoundationAudioDecoder : IDisposable
{
    private readonly IDecodedAudioSink playback;
    private MediaFoundationRuntime? runtime;
    private ComObject? audio;
    private ComObject? audioResampler;
    private int inputAudioRate = AudioRate, inputAudioChannels = 2;
    private PlaybackPcmFormat decodedAudioFormat;
    private readonly byte[] adts = new byte[8191];
    private int adtsCount;
    private TimeSpan? audioAnchor;
    private TimeSpan? pendingAudioPts;
    private long audioFrames;
    private const int AudioRate = 48000;
    private const int FrameSamples = 1024;
    private static readonly Guid AudioResamplerClass = new("f447b69e-1884-4a7e-8055-346f74d6edb3");
    private static readonly Guid AudioClass = new("32d186a7-218f-4c75-8876-dd77273a8999");

    public MediaFoundationAudioDecoder(IDecodedAudioSink playback, bool initializeRuntime = true)
    {
        this.playback = playback;
        // RTMP also uses Media Foundation directly outside this decoder.
        if (initializeRuntime)
            runtime = new MediaFoundationRuntime();
    }

    internal void ResetAudio()
    {
        audio?.Dispose();
        audio = null;
        audioResampler?.Dispose();
        audioResampler = null;
        adtsCount = 0;
        audioAnchor = pendingAudioPts = null;
    }

    internal void DecodeAdts(ReadOnlySpan<byte> data, TimeSpan? pts)
    {
        if (pts.HasValue)
            pendingAudioPts = pts;
        while (!data.IsEmpty)
        {
            if (adtsCount == 0 && pendingAudioPts is { } anchor)
            {
                audioAnchor = anchor;
                audioFrames = 0;
                pendingAudioPts = null;
            }

            int prefix = Math.Min(Math.Max(0, 7 - adtsCount), data.Length);
            data[..prefix].CopyTo(adts.AsSpan(adtsCount));
            adtsCount += prefix;
            data = data[prefix..];
            if (adtsCount < 7)
                return;

            if (adts[0] != 0xff || (adts[1] & 0xf6) != 0xf0 || (adts[2] >> 6) != 1 || (adts[6] & 3) != 0)
                throw new NotSupportedException("Native SRT playback requires single-block ADTS AAC-LC.");
            int rate = AacSampleRate((adts[2] >> 2) & 15);
            int channels = (adts[2] & 1) << 2 | adts[3] >> 6;
            int header = (adts[1] & 1) == 0 ? 9 : 7;
            int length = (adts[3] & 3) << 11 | adts[4] << 3 | adts[5] >> 5;
            if (length <= header)
                throw new InvalidDataException("Invalid ADTS frame length.");
            int copied = Math.Min(length - adtsCount, data.Length);
            data[..copied].CopyTo(adts.AsSpan(adtsCount));
            adtsCount += copied;
            data = data[copied..];
            if (adtsCount < length)
                return;

            ConfigureAac(rate, channels);
            if (audioAnchor is { } origin)
            {
                long timestamp = origin.Ticks + AudioTicks(audioFrames);
                long duration = AudioTicks(audioFrames + 1) - AudioTicks(audioFrames);
                audioFrames++;
                DecodeAac(adts.AsSpan(header, length - header), TimeSpan.FromTicks(timestamp), duration);
            }
            adtsCount = 0;
        }
    }

    private const int FirstSupportedAacRateIndex = 3;
    private static ReadOnlySpan<int> SupportedAacRates =>
        [48_000, 44_100, 32_000, 24_000, 22_050, 16_000, 12_000, 11_025, 8_000, 7_350];

    internal static int AacSampleRate(int index)
    {
        int offset = index - FirstSupportedAacRateIndex;
        if ((uint)offset >= SupportedAacRates.Length)
            throw new NotSupportedException("Unsupported AAC-LC sampling frequency index for Windows playback.");
        return SupportedAacRates[offset];
    }

    internal void ConfigureAac(int rate, int channels)
    {
        if (channels is not (1 or 2))
            throw new NotSupportedException("AAC-LC playback supports mono or stereo.");
        if (inputAudioRate == rate && inputAudioChannels == channels)
            return;

        if (audioAnchor is { } anchor)
            audioAnchor = anchor + TimeSpan.FromTicks(AudioTicks(audioFrames));
        audioFrames = 0;
        audio?.Dispose();
        audio = null;
        audioResampler?.Dispose();
        audioResampler = null;
        inputAudioRate = rate;
        inputAudioChannels = channels;
    }

    internal void DecodeAac(ReadOnlySpan<byte> data, TimeSpan pts, long? duration = null)
    {
        runtime ??= new MediaFoundationRuntime();
        audio ??= CreateAudio(inputAudioRate, inputAudioChannels, out decodedAudioFormat);
        Mf.Push(audio.Pointer, data, pts.Ticks, duration ?? AudioTicks(1));
        while (PullDecodedAudio(audio.Pointer) is { } block)
        {
            playback.ObserveDecoderAudio(TimeSpan.FromTicks(block.Timestamp),
                MemoryMarshal.Cast<byte, short>(block.Data), decodedAudioFormat.SampleRate, decodedAudioFormat.Channels);
            if (decodedAudioFormat.SampleRate != AudioRate || decodedAudioFormat.Channels != 2)
            {
                audioResampler ??= CreateAudioResampler(decodedAudioFormat.SampleRate, decodedAudioFormat.Channels);
                long frames = block.Data.Length / (decodedAudioFormat.Channels * sizeof(short));
                Mf.Push(audioResampler.Pointer, block.Data, block.Timestamp,
                    frames * TimeSpan.TicksPerSecond / decodedAudioFormat.SampleRate);
                while (Mf.Pull(audioResampler.Pointer, minimumBufferBytes: 8192) is { } converted)
                    AddAudio(converted);
            }
            else
            {
                AddAudio(block);
            }
        }
    }

    private void AddAudio(EncodedSample block)
    {
        if (block.Data.Length != 0)
            playback.AddAudio(TimeSpan.FromTicks(block.Timestamp), MemoryMarshal.Cast<byte, short>(block.Data).ToArray());
    }

    private EncodedSample? PullDecodedAudio(nint transform)
    {
        var block = PullAudio(transform, inputAudioRate, inputAudioChannels, ref decodedAudioFormat, out bool changed);
        if (changed)
        {
            audioResampler?.Dispose();
            audioResampler = null;
        }
        return block;
    }

    internal static EncodedSample? PullAudio(nint transform, int rate, int channels, ref PlaybackPcmFormat format, out bool changed)
    {
        changed = false;
        try { return Mf.Pull(transform); }
        catch (COMException error) when (error.HResult == unchecked((int)0xc00d6d61)) // MF_E_TRANSFORM_STREAM_CHANGE
        {
            format = SetAacOutputFormat(transform, rate, channels);
            changed = true;
            return Mf.Pull(transform);
        }
    }

    private long AudioTicks(long frames) => (long)((Int128)frames * FrameSamples * TimeSpan.TicksPerSecond / inputAudioRate);

    private static ComObject CreateAudioResampler(int rate, int channels)
    {
        var transform = Mf.CreateTransform(AudioResamplerClass);
        try
        {
            using var input = MfMediaType.CreatePcmType((uint)rate, (uint)channels);
            using var output = MfMediaType.CreatePcmType(AudioRate, 2);
            Mf.SetType(transform.Pointer, input.Pointer, input: true);
            Mf.SetType(transform.Pointer, output.Pointer, input: false);
            Start(transform.Pointer);
            return transform;
        }
        catch
        {
            transform.Dispose();
            throw;
        }
    }

    internal static unsafe ComObject CreateAudio(int rate, int channels, out PlaybackPcmFormat outputFormat)
    {
        var transform = Mf.CreateTransform(AudioClass);
        try
        {
            using var input = Mf.CreateType();
            MfMediaType.SetAudioType(input.Pointer, 0x1610, (uint)rate, (uint)channels);
            Guid key = new("b6bc765f-4c3b-40a4-bd51-2535b66fe09d");
            byte[] extra = new byte[14];
            extra[2] = 0xfe;
            int offset = SupportedAacRates.IndexOf(rate);
            if (offset < 0)
                throw new NotSupportedException("Unsupported AAC-LC sample rate for Windows playback.");
            int index = FirstSupportedAacRateIndex + offset;
            extra[12] = (byte)(0x10 | index >> 1);
            extra[13] = (byte)((index & 1) << 7 | channels << 3);
            fixed (byte* data = extra)
                ComInterop.Check(((delegate* unmanaged[Stdcall]<nint, Guid*, byte*, uint, int>)ComInterop.Slot(input.Pointer, 26))(
                    input.Pointer, &key, data, (uint)extra.Length));
            Mf.SetType(transform.Pointer, input.Pointer, input: true);
            outputFormat = SetAacOutputFormat(transform.Pointer, rate, channels);
            Start(transform.Pointer);
            return transform;
        }
        catch
        {
            transform.Dispose();
            throw;
        }
    }

    private static PlaybackPcmFormat SetAacOutputFormat(nint transform, int rate, int channels)
    {
        try
        {
            using var output = MfMediaType.CreatePcmType((uint)rate, (uint)channels);
            Mf.SetType(transform, output.Pointer, input: false);
            return new(rate, channels);
        }
        catch (COMException error) when (rate <= 24_000 && error.HResult == unchecked((int)0xc00d36b4)) // MF_E_INVALIDMEDIATYPE
        {
            // Before probing a low-rate bitstream, Media Foundation can advertise
            // doubled-rate stereo for implicit SBR/PS. Re-negotiate on stream change.
            using var output = MfMediaType.CreatePcmType((uint)(rate * 2), 2);
            Mf.SetType(transform, output.Pointer, input: false);
            return new(rate * 2, 2);
        }
    }

    private static void Start(nint transform)
    {
        Mf.Message(transform, 0x10000000);
        Mf.Message(transform, 0x10000003);
    }

    public void Dispose()
    {
        audio?.Dispose();
        audioResampler?.Dispose();
        runtime?.Dispose();
    }
}
