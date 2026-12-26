using HaishinKit.Interop.Windows;
using System.Runtime.InteropServices;
using HaishinKit.Codecs.Aac;
using HaishinKit.Playback;
using HaishinKit.Streaming;
using HaishinKit.Interop.MediaFoundation;

namespace HaishinKit.Codecs.MediaFoundation;

internal sealed class MediaFoundationAudioDecoder : IAacPlayback
{
    private readonly IDecodedAudioSink playback;
    private MediaFoundationRuntime? runtime;
    private ComObject? audio;
    private ComObject? audioResampler;
    private int inputAudioRate = AudioRate, inputAudioChannels = 2;
    private PlaybackPcmFormat decodedAudioFormat;
    private const int AudioRate = 48000;
    private const int FrameSamples = 1024;
    private static readonly Guid AudioResamplerClass = new("f447b69e-1884-4a7e-8055-346f74d6edb3");
    private static readonly Guid AudioClass = new("32d186a7-218f-4c75-8876-dd77273a8999");

    public MediaFoundationAudioDecoder(IDecodedAudioSink playback, bool initializeRuntime)
    {
        this.playback = playback;
        // RTMP also uses Media Foundation directly outside this decoder.
        if (initializeRuntime)
            runtime = new MediaFoundationRuntime();
    }

    public int SampleRate => inputAudioRate;

    public void Configure(ReadOnlySpan<byte> asc)
    {
        var (rate, channels) = AacLc.ParseWindowsPlayback(asc);
        if (inputAudioRate == rate && inputAudioChannels == channels)
            return;

        EndSequence();
        inputAudioRate = rate;
        inputAudioChannels = channels;
    }

    public void EndSequence()
    {
        // Keep the session's Media Foundation runtime alive for RTMP video.
        audio?.Dispose();
        audio = null;
        audioResampler?.Dispose();
        audioResampler = null;
        decodedAudioFormat = default;
        inputAudioRate = AudioRate;
        inputAudioChannels = 2;
    }

    public void DecodeAac(ReadOnlySpan<byte> data, TimeSpan pts, long? duration)
    {
        runtime ??= new MediaFoundationRuntime();
        audio ??= CreateAudio(inputAudioRate, inputAudioChannels, out decodedAudioFormat);
        Mf.Push(audio.Pointer, data, pts.Ticks, duration ?? FrameSamples * TimeSpan.TicksPerSecond / inputAudioRate);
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
            AacLc.WriteWindowsPlaybackConfig(extra.AsSpan(12), rate, channels);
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
        EndSequence();
        runtime?.Dispose();
    }
}
