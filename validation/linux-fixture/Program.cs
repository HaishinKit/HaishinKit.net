using HaishinKit.Codecs;
using HaishinKit.Containers.MpegTs;
using HaishinKit.Streaming;

// Generate complete access units and an MPEG-TS fixture without external media tools.
// The 120 fps fixture stresses transport timestamps by retiming the same 30 fps encoder.
if (args.Length != 2 || !int.TryParse(args[1], out int fps) || fps is not (30 or 120))
    throw new ArgumentException("Expected an empty output directory and 30 or 120.");
string directory = Directory.CreateDirectory(args[0]).FullName;
using var video = VideoCodec.CreateEncoder(VideoStreamCodec.H264AnnexB, new(160, 96, 30, 700_000) { GopSize = 15 });
using var audio = AudioCodec.CreateEncoder(AudioStreamCodec.Opus, new(48000, 2, 96000));
using var file = new TransportStreamRecording(Path.Combine(directory, "stream.ts"));
file.PublishAsync(new(new(VideoStreamCodec.H264AnnexB, 160, 96, fps, video.ReadSequenceHeader() ?? []),
    audio.GetStreamFormat()), default).GetAwaiter().GetResult();
byte[] frame = new byte[160 * 96 * 3 / 2];
Array.Fill(frame, (byte)128);
short[] pcm = new short[audio.SamplesPerFrame * 2];
int sent = 0;
for (int i = 0; i < fps * 5; i++)
{
    for (int y = 0; y < 96; y++)
        for (int x = 0; x < 160; x++)
            frame[y * 160 + x] = (byte)(16 + (x + y + i * 3) % 220);
    foreach (var packet in video.Encode(frame, i * TimeSpan.TicksPerSecond / 30, TimeSpan.TicksPerSecond / 30))
    {
        File.WriteAllBytes(Path.Combine(directory, $"{i:D4}.h264"), packet.Data);
        file.SendVideoAsync(new(packet.Data, TimeSpan.FromSeconds((double)i / fps))
            { IsKeyFrame = packet.IsKeyFrame == true }, default).GetAwaiter().GetResult();
    }
    while (sent * fps <= i * 48000)
    {
        for (int n = 0; n < pcm.Length; n++)
            pcm[n] = (short)(5000 * Math.Sin(2 * Math.PI * 440 * (sent + n / 2) / 48000));
        file.SendAudioAsync(new(audio.Encode(pcm), TimeSpan.FromSeconds(sent / 48000d)), default).GetAwaiter().GetResult();
        sent += audio.SamplesPerFrame;
    }
}
file.CloseAsync(default).GetAwaiter().GetResult();
