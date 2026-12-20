using System.Runtime.InteropServices;
using HaishinKit.Codecs;

namespace HaishinKit.Interop.MediaFoundation
{
    internal sealed class MediaFoundationRuntime : IDisposable
    {
        public static int Closed;
        public void Dispose() => Closed++;
    }
}

namespace HaishinKit.Codecs.MediaFoundation
{
    internal sealed class MediaFoundationAudioCodec : IDisposable
    {
        public const int BlockSamples = 1024;
        public static int Warmup, Closed, Calls;
        public static bool Reject;
        public static AudioEncoderSettings? Requested;
        private readonly int rate, channels;

        public static void Reset(int warmup)
        {
            Warmup = warmup;
            Closed = Calls = HaishinKit.Interop.MediaFoundation.MediaFoundationRuntime.Closed = 0;
            Reject = false;
            Requested = null;
        }

        public MediaFoundationAudioCodec(int bitrate, int sampleRate, int channels)
        {
            Requested = new(sampleRate, channels, bitrate);
            if (Reject) throw new COMException("Invalid media type", unchecked((int)0xC00D36B4));
            rate = sampleRate;
            this.channels = channels;
        }

        public byte[] ReadAudioSpecificConfig() =>
            rate == 48_000 ? [0x11, (byte)(0x80 | channels << 3)] : [0x12, (byte)(channels << 3)];

        public void EncodeInto(ReadOnlySpan<byte> pcm, long time, long duration, ref EncodedPacketWriter writer)
        {
            long Ticks(int n) => n * TimeSpan.TicksPerSecond * BlockSamples / rate;
            if (pcm.Length != BlockSamples * channels * sizeof(short) ||
                time != Ticks(Calls) || time + duration != Ticks(Calls + 1))
                throw new IOException("Wrong MFT input shape or clock");
            if (++Calls > Warmup) writer.Add([(byte)Calls], time);
        }

        public void Dispose() => Closed++;
    }
}
