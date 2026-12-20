using System.Buffers.Binary;
using HaishinKit.Codecs;
using HaishinKit.Playback;
using HaishinKit.Streaming;
#if WINDOWS
using HaishinKit.Codecs.MediaFoundation;
#endif

namespace HaishinKit.Playback;

/// <summary>Decodes AAC-LC or MPEG-TS AAC/Opus into a file layer's 48 kHz stereo buffer.</summary>
/// <remarks>Own this decoder on one processing thread and recreate it after a loop or seek. Unsupported input invokes the callback once and disables further input.</remarks>
public sealed class FileMediaAudioDecoder : IDisposable
{
    readonly FileMediaAudioBuffer output;
    readonly Action onUnavailable;

    public FileMediaAudioDecoder(FileMediaAudioBuffer output, Action onUnavailable)
    {
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(onUnavailable);
        this.output = output;
        this.onUnavailable = onUnavailable;
    }

#if WINDOWS
    MediaFoundationAudioDecoder? aac;
#else
    AacPlayback? aac;
    AdtsAacPlayback? adts;
#endif
    AudioCodec? opus;
    bool unavailable;

    /// <summary>Decodes an AAC-LC packet with its AudioSpecificConfig and source timestamp.</summary>
    public void Aac(ReadOnlySpan<byte> config, ReadOnlySpan<byte> packet, TimeSpan pts)
    {
        if (unavailable) return;
        try
        {
            if (config.Length < 2 || (config[0] >> 3) != 2) throw new NotSupportedException();
#if WINDOWS
            aac ??= new(output);
            aac.ConfigureAac(MediaFoundationAudioDecoder.AacSampleRate((config[0] & 7) << 1 | config[1] >> 7),
                (config[1] >> 3) & 15);
#else
            aac ??= new(output);
            aac.Configure(config);
#endif
            aac.DecodeAac(packet, pts);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { unavailable = true; onUnavailable(); }
    }

    /// <summary>Decodes MPEG-TS audio payload: stream type 0x0f for ADTS AAC or 0x06 for Opus.</summary>
    public void Transport(byte type, ReadOnlySpan<byte> data, TimeSpan? pts)
    {
        if (unavailable) return;
        try
        {
            if (type == 0x0f)
            {
#if WINDOWS
                (aac ??= new(output)).DecodeAdts(data, pts);
#else
                (adts ??= new(output)).Push(data, pts);
#endif
                return;
            }
            if (type != 0x06 || pts == null) return;
            opus ??= AudioCodec.CreateDecoder(AudioStreamCodec.Opus);
            while (data.Length >= 3)
            {
                if (data[0] != 0x7f || (data[1] & 0xe0) != 0xe0) throw new InvalidDataException();
                int i = 2, n = 0;
                do { n += data[i++]; } while (data[i-1] == 255);
                int start = (data[1] & 16) != 0 ? BinaryPrimitives.ReadUInt16BigEndian(data[i..]) & 8191 : 0;
                if ((data[1] & 16) != 0) i += 2;
                int end = (data[1] & 8) != 0 ? BinaryPrimitives.ReadUInt16BigEndian(data[i..]) & 8191 : 0;
                if ((data[1] & 8) != 0) i += 2;
                if ((data[1] & 4) != 0) i += 1 + data[i];
                var pcm = opus.Decode(data.Slice(i, n), out _, out _) ?? throw new InvalidDataException();
                output.AddAudio(pts.Value + TimeSpan.FromSeconds(start / 48000d), pcm[(start*2)..^(end*2)]);
                pts += TimeSpan.FromSeconds(pcm.Length / 96000d);
                data = data[(i + n)..];
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { unavailable = true; onUnavailable(); }
    }

    public void Dispose()
    {
        aac?.Dispose();
#if !WINDOWS
        adts?.Dispose();
#endif
        opus?.Dispose();
    }
}
