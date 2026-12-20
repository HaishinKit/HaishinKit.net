using HaishinKit.Codecs;
using HaishinKit.Streaming;

internal static class DurationValidation
{
    internal static void Run()
    {
        foreach (var codec in new[] { VideoStreamCodec.H264AnnexB, VideoStreamCodec.HevcAnnexB })
        foreach (int fps in new[] { 15, 24, 60 })
        {
            var durations = new List<long>();
            using var decoder = VideoCodec.CreateDecoder(codec, (_, _, duration) => durations.Add(duration.Ticks));
            using var encoder = VideoCodec.CreateEncoder(codec, new(160, 96, fps, 400000));
            var pixels = Enumerable.Repeat((byte)128, 160 * 96 * 3 / 2).ToArray();
            long Pts(int frame) => frame * TimeSpan.TicksPerSecond / fps;
            for (int frame = 0; frame < 5; frame++)
                decoder.Push(encoder.Encode(pixels, Pts(frame), Pts(frame + 1) - Pts(frame)).Single().Data,
                    TimeSpan.FromTicks(Pts(frame)));
            decoder.Drain();
            if (durations.Count != 5 || durations[0] != 333333 ||
                durations.Skip(1).Where((duration, index) => duration != Pts(index + 1) - Pts(index)).Any())
                throw new InvalidDataException($"Incorrect {codec}/{fps} fps durations: {string.Join(',', durations)}.");
            durations.Clear();
            decoder.Reset(); encoder.RequestKeyFrame();
            decoder.Push(encoder.Encode(pixels, Pts(5), Pts(6) - Pts(5)).Single().Data, TimeSpan.FromTicks(Pts(5)));
            decoder.Drain();
            if (!durations.SequenceEqual(new[] { 333333L })) throw new InvalidDataException("Reset retained stale duration history.");
            Console.WriteLine($"PASS {codec} duration at {fps} fps and reset history");
        }
    }
}
