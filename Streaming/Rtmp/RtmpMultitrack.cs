using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace HaishinKit.Streaming.Rtmp;

// Enhanced RTMP v2. The track ID follows the FourCC and is scoped to one media type.
internal static class RtmpMultitrack
{
    internal const int Capability = 0x02;
    internal const int Audio = 5, Video = 6;

    internal static string AudioFourCc(AudioStreamCodec codec) => codec == AudioStreamCodec.Opus ? "Opus" : "mp4a";

    internal static string[] Codecs(StreamPublishFormat format) =>
        new[] { RtmpVideoMetadata.FourCc(format.Video.Codec), AudioFourCc(format.Audio.Codec) }
            .Concat(format.AdditionalVideoTracks.Select(t => RtmpVideoMetadata.FourCc(t.Format.Codec)))
            .Concat(format.AdditionalAudioTracks.Select(t => AudioFourCc(t.Format.Codec)))
            .Distinct(StringComparer.Ordinal).ToArray();

    // Reserve two extra bytes after any ModEx prefix. Move just the five-byte header
    // into place once the packetizer has determined the actual picture type.
    internal static int Reserve(MemoryStream stream, bool enabled)
    {
        if (!enabled) return -1;
        int start = checked((int)stream.Position);
        stream.Position += 2;
        return start;
    }

    internal static void Finish(MemoryStream stream, int start, int type, byte id)
    {
        if (start >= 0)
            WriteHeader(stream.GetBuffer().AsSpan(start), type, id);
    }

    private static void WriteHeader(Span<byte> data, int type, byte id)
    {
        data[0] = (byte)((data[2] & 0xf0) | type);
        data[1] = (byte)(data[2] & 15); // OneTrack (0), then inner packet type
        data.Slice(3, 4).CopyTo(data[2..]);
        data[6] = id;
    }

    internal static byte[] Wrap(byte[] tag, int type, byte id, bool enabled)
    {
        if (!enabled) return tag;
        byte[] result = [0, 0, .. tag];
        WriteHeader(result, type, id);
        return result;
    }

    internal static byte[] Metadata(StreamPublishFormat format)
    {
        static uint Code(string codec) => BinaryPrimitives.ReadUInt32BigEndian(Encoding.ASCII.GetBytes(codec));

        static Dictionary<string, object?> VideoFields(VideoStreamFormat video, int bitrate)
        {
            var fields = new Dictionary<string, object?>
            {
                ["videocodecid"] = Code(RtmpVideoMetadata.FourCc(video.Codec)),
                ["width"] = video.Width,
                ["height"] = video.Height,
                ["framerate"] = video.FrameRate
            };
            if (bitrate > 0) fields["videodatarate"] = bitrate / 1000d;
            return fields;
        }

        static Dictionary<string, object?> AudioFields(AudioStreamFormat audio, int bitrate, string? language)
        {
            var fields = new Dictionary<string, object?>
            {
                ["audiocodecid"] = Code(AudioFourCc(audio.Codec)),
                ["channels"] = audio.Channels,
                ["samplerate"] = audio.SampleRate
            };
            if (bitrate > 0) fields["audiodatarate"] = bitrate / 1000d;
            if (language != null) fields["language"] = language;
            return fields;
        }

        var metadata = VideoFields(format.Video, format.VideoBitrate);
        metadata["audiocodecid"] = Code(AudioFourCc(format.Audio.Codec));
        metadata["audiosamplerate"] = format.Audio.SampleRate;
        metadata["stereo"] = format.Audio.Channels == 2;
        if (format.AudioBitrate > 0) metadata["audiodatarate"] = format.AudioBitrate / 1000d;
        if (format.AdditionalVideoTracks.Count > 0)
            metadata["videoTrackIdInfoMap"] = format.AdditionalVideoTracks.ToDictionary(
                t => t.TrackId.ToString(CultureInfo.InvariantCulture), t => (object?)VideoFields(t.Format, t.Bitrate));
        if (format.AdditionalAudioTracks.Count > 0)
            metadata["audioTrackIdInfoMap"] = format.AdditionalAudioTracks.ToDictionary(
                t => t.TrackId.ToString(CultureInfo.InvariantCulture), t => (object?)AudioFields(t.Format, t.Bitrate, t.Language));
        return RtmpAmf0.Encode("@setDataFrame", "onMetaData", new RtmpAmf0.EcmaArray(metadata));
    }
}
