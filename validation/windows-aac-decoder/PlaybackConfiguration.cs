using System.Reflection;
using HaishinKit.Codecs;
using HaishinKit.Playback;

internal static class PlaybackConfiguration
{
    internal static void Verify(int[] rates)
    {
        // ADTS configures before the first timestamp, without starting Media Foundation.
        var type = typeof(AudioCodec).Assembly.GetType("HaishinKit.Codecs.MediaFoundation.MediaFoundationAudioDecoder", true)!;
        using var decoder = (IDisposable)Activator.CreateInstance(type, new FileMediaAudioBuffer(), false)!;
        var configure = type.GetMethod("Configure")!.CreateDelegate<Action<ReadOnlySpan<byte>>>(decoder);
        var end = type.GetMethod("EndSequence")!.CreateDelegate<Action>(decoder);
        var rate = type.GetProperty("SampleRate")!.GetMethod!.CreateDelegate<Func<int>>(decoder);
        var channels = type.GetField("inputAudioChannels", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var write = type.Assembly.GetType("HaishinKit.Codecs.Aac.AacLc", true)!
            .GetMethod("WriteWindowsPlaybackConfig", BindingFlags.Static | BindingFlags.NonPublic)!
            .CreateDelegate<Action<Span<byte>, int, int>>();
        Span<byte> asc = stackalloc byte[2];

        for (int index = 3; index < rates.Length; index++)
        for (int count = 1; count <= 2; count++)
        {
            byte first = (byte)(0x10 | index >> 1);
            byte second = (byte)((index & 1) << 7 | count << 3);
            // File playback accepts all three low bits. RTMP pre-checks the frame-length bit.
            configure([first, (byte)(second | 7), 0x56, 0xe5, 0x80]);
            Check(rates[index], count);
            write(asc, rate(), (int)channels.GetValue(decoder)!);
            if (asc[0] != first || asc[1] != second)
                throw new InvalidDataException($"Expected canonical Windows playback ASC for index {index}.");
            configure([first, (byte)(second | 3), 1]);
            configure([first, second]);
            Check(rates[index], count);
            end();
            end();
            configure([first, second]);
            Check(rates[index], count);
        }
        foreach (int index in new[] { 0, 1, 2, 13, 14, 15 })
            Reject([(byte)(0x10 | index >> 1), (byte)((index & 1) << 7 | 0x10)]);
        foreach (int count in new[] { 0, 3, 15 })
            Reject([0x11, (byte)(0x80 | count << 3)]);
        Check(7350, 2);
        Console.WriteLine("PASS Windows playback AAC rates, channels, extension flags and rejected reconfiguration");

        void Check(int hz, int count)
        {
            if (rate() != hz || (int)channels.GetValue(decoder)! != count)
                throw new InvalidDataException($"Expected Windows playback at {hz} Hz, {count} channels.");
        }

        void Reject(ReadOnlySpan<byte> asc)
        {
            try { configure(asc); }
            catch (NotSupportedException) { return; }
            throw new InvalidDataException($"Windows playback accepted {Convert.ToHexString(asc)}.");
        }
    }
}
