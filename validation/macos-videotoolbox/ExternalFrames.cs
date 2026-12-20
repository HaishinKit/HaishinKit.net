using System.Text.Json;
using HaishinKit.Codecs;
using HaishinKit.Streaming;

internal static class ExternalFrames
{
    internal static void Run(string prefix, string name, bool lowDelay = false)
    {
        var codec = name == "h264" ? VideoStreamCodec.H264AnnexB : VideoStreamCodec.HevcAnnexB;
        using var timing = JsonDocument.Parse(File.ReadAllText(prefix + ".timing.json"));
        using var offsets = JsonDocument.Parse(File.ReadAllText(prefix + ".offsets.json"));
        var packets = timing.RootElement.GetProperty("packets").EnumerateArray().ToArray();
        var positions = offsets.RootElement.GetProperty("packets").EnumerateArray().ToArray();
        var timeBase = timing.RootElement.GetProperty("streams")[0].GetProperty("time_base").GetString()!.Split('/');
        decimal ticksPerUnit = decimal.Parse(timeBase[0]) * TimeSpan.TicksPerSecond / decimal.Parse(timeBase[1]);
        long Ticks(JsonElement packet, string name) => (long)decimal.Round(packet.GetProperty(name).GetInt64() * ticksPerUnit);
        var expected = packets.Select(p => Ticks(p, "pts")).Order().ToArray();
        var actual = new List<long>();
        int inputIndex = 0;
        int? firstOutputAt = null;
        using var decoder = VideoCodec.CreateDecoder(codec, (frame, pts, duration) =>
        {
            if (frame.Width != 160 || frame.Height != 96 || duration <= TimeSpan.Zero)
                throw new InvalidDataException("Incorrect external frame geometry.");
            firstOutputAt ??= inputIndex;
            actual.Add(pts.Ticks);
        });
        byte[] bytes = File.ReadAllBytes(prefix + "." + name);
        if (packets.Length != 24 || positions.Length != packets.Length ||
            !lowDelay && !packets.Any(p => p.GetProperty("pts").GetInt64() != p.GetProperty("dts").GetInt64()))
            throw new InvalidDataException("Expected 24 external frames and B-frame reordering unless testing low-delay output.");
        for (int i = 0; i < packets.Length; i++)
        {
            inputIndex = i;
            int offset = int.Parse(positions[i].GetProperty("pos").GetString()!);
            int size = int.Parse(positions[i].GetProperty("size").GetString()!);
            decoder.Push(bytes.AsSpan(offset, size), TimeSpan.FromTicks(Ticks(packets[i], "pts")),
                TimeSpan.FromTicks(Ticks(packets[i], "dts")));
        }
        if (lowDelay && (firstOutputAt is null or > 1 || actual.Count != packets.Length))
            throw new InvalidDataException("No-B Main/High output retained frames until Drain.");
        decoder.Drain();
        if (!actual.SequenceEqual(expected))
            throw new InvalidDataException($"Incorrect external {name} reordered PTS: {string.Join(',', actual)}.");
        Console.WriteLine($"PASS external {name}: 24 frames with original PTS/DTS; first output at input {firstOutputAt}, low-delay={lowDelay}");
    }
}
