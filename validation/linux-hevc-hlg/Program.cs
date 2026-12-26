using HaishinKit.Streaming.Rtmp;
using System.Runtime.InteropServices;
using HaishinKit.Codecs;
using HaishinKit.Mixer.Video;
using HaishinKit.Streaming;

// x265 3.5 ultrafast zerolatency, QP 0, 96x64 Main10, VUI 9/18/9, no encoder SEI.
// The flat picture uses 10-bit Y=337 U=481 V=683 to expose lost bits and U/V swaps.
var packet = Convert.FromBase64String(
    "AAAAAUABDAH//wIgAAADAJAAAAMAAAMAHroCQAAAAAFCAQECIAAAAwCQAAADAAADAB6gMIEE2W6Skwua" +
    "hIkEggAAAwACAAADADwQAAAAAUQBwHGBEgAAAAEoAawa4O/eM/7llf//3L75D8pJUC82CjyE6YPg");
IVideoDecoderFactory factory = OperatingSystem.IsMacOS()
    ? VideoToolboxHevcHlgDecoder.Instance : LinuxHevcHlgDecoder.Instance;
if (factory.IsAvailable(VideoStreamCodec.Av1)) throw new Exception("Unexpected AV1 support.");
int count = 0;
using var decoder = factory.Create(VideoStreamCodec.HevcAnnexB, (frame, pts, duration) =>
{
    if (frame.Width != 96 || frame.Height != 64 || frame.Format != VideoLayerFormat.P010HlgBt2020 ||
        pts.Ticks != 123 || duration <= TimeSpan.Zero || frame.Pixels.Length != 96 * 64 * 3)
        throw new Exception("Invalid decoded frame metadata.");
    var samples = MemoryMarshal.Cast<byte, ushort>(frame.Pixels.Span);
    for (int i = 0; i < samples.Length; i++)
    {
        int expected = i < 96 * 64 ? 337 : i % 2 == 0 ? 481 : 683;
        if (samples[i] != expected << 6) throw new Exception($"Incorrect P010 sample at {i}.");
    }
    count++;
});
for (int i = 0; i < 2; i++)
{
    decoder.Push(packet, TimeSpan.FromTicks(123));
    decoder.Drain();
    decoder.Drain();
    decoder.Reset();
}
if (count != 2) throw new Exception("Unexpected frame count.");

if (OperatingSystem.IsMacOS())
{
    var caps = typeof(RtmpInput).GetMethod("GetPlaybackFourCc",
        System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
    var advertised = (string[])caps.Invoke(null, [null, true, false, null])!;
    if (!advertised.Contains("hvc1") || advertised.Any(c => c is "vp08" or "vp09") ||
        advertised.Contains("av01") != (HaishinKit.Codecs.VideoToolbox.VideoToolboxAv1Decoder.IsHardwareSupported ||
            HaishinKit.Codecs.Aom.AomHlgDecoder.Available) ||
        (args.Contains("--without-av1") && HaishinKit.Codecs.Aom.AomHlgDecoder.Available))
        throw new InvalidDataException("Unexpected macOS HLG playback capabilities.");

    using var sdr = VideoCodec.CreateDecoder(VideoStreamCodec.HevcAnnexB,
        (_, _, _) => throw new Exception("Converted HLG to SDR without an explicit conversion."),
        factoryIdentifier: "video-toolbox");
    try
    {
        sdr.Push(packet, TimeSpan.Zero);
        sdr.Drain();
        throw new Exception("SDR video silently accepted HLG.");
    }
    catch (NotSupportedException) { }

    // Reject mislabeled streams before VideoToolbox can convert them to P010.
    void Reject(byte[] input, string label)
    {
        try
        {
            decoder.Push(input, TimeSpan.FromTicks(123));
            decoder.Drain();
            throw new Exception($"Incorrectly accepted {label}.");
        }
        catch (NotSupportedException) { }
        decoder.Reset();
    }
    foreach (var (offset, mask, name) in new[] { (59, 1, "full range"), (60, 4, "BT.709 primaries"), (62, 4, "BT.709 matrix") })
    {
        var modified = packet.ToArray();
        modified[offset] ^= (byte)mask;
        Reject(modified, name);
    }
    // x265 96x64 8-bit Main, VUI 9/18/9.
    Reject(Convert.FromBase64String(
        "AAAAAUABDAH//wFgAAADAJAAAAMAAAMAHpKAkAAAAAFCAQEBYAAAAwCQAAADAAADAB6gMIEFlkqSTK8B" +
        "agQEEggAAAMACAAAAwDIQAAAAAFEAcFytCJAAAABKAGvHYD3czT7bdF6Ljg="), "8-bit HEVC Main");
    Console.WriteLine("PASS: macOS HLG capabilities, SDR separation, range, primaries, matrix and bit depth");
}

if (args.Contains("--rtmp")) await HevcHlgLoopback.RunAsync(packet);

foreach (int transfer in new[] { 16, 2 }) // PQ, unspecified
{
    packet[61] = (byte)(0x80 | transfer >> 1); // transfer_characteristics begins one bit into byte 61
    try
    {
        decoder.Push(packet, TimeSpan.FromTicks(123));
        decoder.Drain();
        throw new Exception($"Incorrectly accepted transfer {transfer}.");
    }
    catch (NotSupportedException) { }
    decoder.Reset();
}
Console.WriteLine("HEVC HLG P010 playback passed.");
