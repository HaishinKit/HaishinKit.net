using HaishinKit.Playback;

static class AdtsRecovery
{
    public static void Verify()
    {
        byte[] frame = [0xff, 0xf1, 0x4c, 0x80, 0x01, 0x1f, 0xfc, 42];
        var sink = new DecodedMediaPlayback();
        using var parser = new AdtsAacPlayback(sink);
        var pts = TimeSpan.FromSeconds(1);
        parser.Push([7, 0xff, 0, 98, 0xff, 0xf1, 0x4c, 0x80, 0x01, 0x3f, 0xfc, 42, .. frame[..3]], pts);
        parser.Push([.. frame[3..], .. frame], pts + TimeSpan.FromSeconds(1));
        if (!sink.Times.SequenceEqual([pts, pts + TimeSpan.FromSeconds(1)]))
            throw new Exception("Lost first ADTS frame or PES timing after joining mid-frame.");
        Console.WriteLine("ADTS initial fragment and split header recovery passed.");
    }
}

// Test the linked parser independently from native decoding and network packetization.
namespace HaishinKit.Playback
{
    internal sealed class DecodedMediaPlayback : IDecodedAudioSink
    {
        public readonly List<TimeSpan> Times = [];
        public void ObserveDecoderAudio(TimeSpan time, ReadOnlySpan<short> samples, int rate, int channels) { }
        public void AddAudio(TimeSpan time, short[] pcm) => Times.Add(time);
    }

    internal sealed class AacPlayback(IDecodedAudioSink playback) : IDisposable
    {
        public int SampleRate => 48000;
        public void Configure(ReadOnlySpan<byte> asc)
        {
            if (!asc.SequenceEqual(new byte[] { 0x11, 0x90 })) throw new InvalidDataException();
        }
        public void DecodeAac(ReadOnlySpan<byte> data, TimeSpan pts)
        {
            if (data.Length != 1 || data[0] != 42) throw new InvalidDataException();
            playback.AddAudio(pts, []);
        }
        public void Dispose() { }
    }
}
