using System.Reflection;
using System.Runtime.InteropServices;
using HaishinKit.Codecs;

// Exercise delayed hardware output and missing keyframe metadata without a driver.
sealed class FirstPictureCheck(bool hlg, EncodedSample[] immediate, EncodedSample[] delayed) : IVideoEncoder
{
    static readonly VideoEncoderSettings Settings = new(64, 48, 24, 200_000);
    int phase;

    public static void Run()
    {
        var check = typeof(CodecCapabilities).GetMethod("CheckFirstPicture", BindingFlags.Static | BindingFlags.NonPublic)!
            .CreateDelegate<Action<IVideoEncoder, VideoEncoderSettings, bool>>();
        var key = new EncodedSample([1], 0) { IsKeyFrame = true };
        var empty = key with { Data = [] };
        var unknown = key with { IsKeyFrame = null };
        foreach (bool hlg in new[] { false, true })
        {
            Expect([key], [], true);
            Expect([], [key], true);
            Expect([empty], [key], true);
            Expect([], [unknown], !hlg);
            Expect([key with { IsKeyFrame = false }], [], false);
            Expect([], [empty], false);
            Expect([], [], false);

            void Expect(EncodedSample[] immediate, EncodedSample[] delayed, bool accepted)
            {
                using var encoder = new FirstPictureCheck(hlg, immediate, delayed);
                var expected = accepted ? null : hlg ? typeof(InvalidOperationException) : typeof(IOException);
                Exception? failure = null;
                try { check(encoder, Settings, hlg); }
                catch (Exception error) { failure = error; }
                if (encoder.phase != 2 || failure?.GetType() != expected)
                    throw new InvalidDataException($"Incorrect initial picture probe (HLG={hlg}, expected success={accepted}).", failure);
            }
        }
        Console.WriteLine("PASS: SDR and HLG probe pixels, delayed output and keyframe metadata.");
    }

    public IReadOnlyList<EncodedSample> Encode(ReadOnlySpan<byte> frame, long time, long duration)
    {
        int pixels = Settings.Width * Settings.Height;
        if (phase != 0 || time != 0 || duration != TimeSpan.TicksPerSecond / Settings.FrameRate)
            throw new InvalidDataException("Expected a single probe picture at time zero.");
        if (hlg)
        {
            var words = MemoryMarshal.Cast<byte, ushort>(frame);
            if (frame.Length != pixels * 3 || words[..pixels].ContainsAnyExcept((ushort)(64 << 6)) ||
                words[pixels..].ContainsAnyExcept((ushort)(512 << 6)))
                throw new InvalidDataException("Expected a black P010 picture.");
        }
        else if (frame.Length != pixels * 3 / 2 || frame[..pixels].ContainsAnyExcept((byte)16) ||
            frame[pixels..].ContainsAnyExcept((byte)128))
            throw new InvalidDataException("Expected a black NV12 picture.");
        phase = 1;
        return immediate;
    }

    public IReadOnlyList<EncodedSample> Drain()
    {
        if (phase != 1) throw new InvalidDataException("Expected one drain after encoding.");
        phase = 2;
        return delayed;
    }

    public void Dispose() => phase = 3;
    public byte[]? ReadSequenceHeader() => throw new NotSupportedException();
    public int SetTargetBitrate(int bitrate) => throw new NotSupportedException();
    public void RequestKeyFrame() => throw new NotSupportedException();
}
