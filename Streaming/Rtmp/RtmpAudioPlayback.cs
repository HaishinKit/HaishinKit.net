using System.Buffers.Binary;
using HaishinKit.Codecs;
using HaishinKit.Playback;

namespace HaishinKit.Streaming.Rtmp;

internal sealed partial class RtmpMediaDecoder
{
    // Inline the selected track's state in the session. Only decoded packets
    // consult the shared A/V clock, never headers or ignored packets.
    private struct RtmpAudioPlayback(IDecodedAudioSink playback) : IDisposable
    {
        private IAacPlayback audioDecoder = IAacPlayback.Create(playback);
        private bool aacConfigured;
        private AudioCodec? opus;
        private byte[] opusConfiguration = [];
        private int opusPreSkip;
        private float opusGain;

        internal void Push(ReadOnlySpan<byte> data, MediaStamp stamp, RtmpMediaDecoder clock)
        {
            bool enhanced = data[0] >> 4 == 9;
            if (enhanced && (data.Length < 5 || !data[1..5].SequenceEqual("mp4a"u8)))
            {
                DecodeOpus(data, stamp, clock);
                return;
            }
            if (opus is not null)
                throw new NotSupportedException("RTMP audio codec changed during playback.");
            if (!enhanced && data[0] >> 4 != 10)
                throw new NotSupportedException("RTMP input requires AAC-LC.");
            int packetType = enhanced ? data[0] & 15 : data[1];
            data = data[(enhanced ? 5 : 2)..];
            if (packetType == 0)
            {
                // Some remuxers emit a placeholder before the actual AudioSpecificConfig.
                if (data.IsEmpty)
                    return;
                if (data.Length < 2 || data[0] >> 3 != 2 || (data[1] & 4) != 0)
                    throw new NotSupportedException("RTMP input requires AAC-LC with 1024 samples per frame.");
                audioDecoder.Configure(data);
                aacConfigured = true;
            }
            else if (packetType == 1 && aacConfigured && !data.IsEmpty)
                audioDecoder.DecodeAac(data, clock.Timestamp(stamp));
            else if (enhanced && packetType == 2 && aacConfigured)
            {
                aacConfigured = false;
                try { EndAacSequence(); }
                catch (MissingMethodException)
                {
                    // Older base assemblies need a fresh wrapper. Start it before
                    // disposal so Media Foundation remains active for video.
                    var previous = audioDecoder;
                    audioDecoder = IAacPlayback.Create(playback);
                    previous.Dispose();
                }
            }
        }

        // Resolve the new base method only inside the guarded call.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private void EndAacSequence() => audioDecoder.EndSequence();

        private void DecodeOpus(ReadOnlySpan<byte> data, MediaStamp stamp, RtmpMediaDecoder clock)
        {
            if (data.Length < 5 || !data[1..5].SequenceEqual("Opus"u8))
                throw new NotSupportedException("Unsupported Enhanced RTMP audio format.");
            if (aacConfigured)
                throw new NotSupportedException("RTMP audio codec changed during playback.");
            int packetType = data[0] & 15;
            data = data[5..];
            if (packetType == 0)
            {
                if (data.SequenceEqual(opusConfiguration) && opus is not null)
                    return;
                if (data.Length < 19 || !data.StartsWith("OpusHead"u8) ||
                    data[8] is < 1 or > 15 || data[9] is not (1 or 2) || data[18] != 0)
                    throw new InvalidDataException("Expected a mono or stereo OpusHead with channel mapping family zero.");
                opus?.Dispose();
                opus = null;
                opus = AudioCodec.CreateOpusPlaybackDecoder();
                opusConfiguration = data.ToArray();
                opusPreSkip = BinaryPrimitives.ReadUInt16LittleEndian(data[10..]);
                opusGain = MathF.Pow(10, BinaryPrimitives.ReadInt16LittleEndian(data[16..]) / 5120f);
            }
            else if (packetType == 2)
            {
                opus?.Dispose();
                opus = null;
            }
            else if (packetType == 1 && opus is not null &&
                opus.Decode(data, out var observedPcm, out int observedChannels) is { } pcm)
            {
                TimeSpan pts = clock.Timestamp(stamp);
                playback.ObserveDecoderAudio(pts, observedPcm, 48000, observedChannels);
                int skip = Math.Min(opusPreSkip, pcm.Length / 2);
                opusPreSkip -= skip;
                if (skip * 2 == pcm.Length)
                    return;
                if (skip != 0)
                    pcm = pcm[(skip * 2)..];
                if (opusGain != 1)
                    for (int i = 0; i < pcm.Length; i++)
                        pcm[i] = (short)Math.Clamp(MathF.Round(pcm[i] * opusGain), short.MinValue, short.MaxValue);
                playback.AddAudio(pts + TimeSpan.FromTicks(skip * TimeSpan.TicksPerSecond / 48000), pcm);
            }
        }

        public readonly void Dispose()
        {
            using (opus)
                audioDecoder?.Dispose();
        }
    }
}
