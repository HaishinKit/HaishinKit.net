using HaishinKit.Mixer.Recording;

string directory = Path.GetFullPath(args.Single());
Directory.CreateDirectory(directory);
foreach (bool audio in new[] { true, false })
{
    string path = Path.Combine(directory, audio ? "audio-video.mp4" : "video-only.mp4");
    using var writer = new MacMp4Recording(path, 1280, 720, includeAudio: audio);
    var pixels = new byte[1280 * 720 * 3 / 2];
    pixels.AsSpan(1280 * 720).Fill(128);
    int frame = 0, sample = 0;
    while (frame < 60 || audio && sample < 96000)
    {
        long videoTime = frame * TimeSpan.TicksPerSecond / 30;
        long audioTime = (long)sample * TimeSpan.TicksPerSecond / 48000;
        if (frame < 60 && (!audio || sample >= 96000 || videoTime <= audioTime))
        {
            pixels.AsSpan(0, 1280 * 720).Fill((byte)(32 + frame * 3));
            writer.OnVideo(TimeSpan.FromTicks(videoTime), pixels, 1280, 720);
            frame++;
        }
        else
        {
            int frames = Math.Min(1024, 96000 - sample);
            var pcm = new short[frames * 2];
            for (int i = 0; i < frames; i++)
            {
                pcm[i * 2] = (short)(6500 * Math.Sin((sample + i) * 440 * 2 * Math.PI / 48000));
                pcm[i * 2 + 1] = (short)(6500 * Math.Sin((sample + i) * 880 * 2 * Math.PI / 48000));
            }
            writer.OnAudio(TimeSpan.FromTicks(audioTime), pcm, 48000);
            sample += frames;
        }
    }
    writer.Dispose(); writer.Dispose();
    Expect<ObjectDisposedException>(() => writer.OnVideo(TimeSpan.Zero, pixels, 1280, 720));
    byte[] original = File.ReadAllBytes(path);
    Expect<IOException>(() => new MacMp4Recording(path, 1280, 720));
    if (!File.ReadAllBytes(path).SequenceEqual(original)) throw new Exception("Existing recording was modified.");
}
string empty = Path.Combine(directory, "empty.mp4");
var unfinished = new MacMp4Recording(empty, 1280, 720);
Expect<IOException>(unfinished.Dispose);
if (File.Exists(empty)) throw new Exception("Empty recording was published.");
string failed = Path.Combine(directory, "failed.mp4");
using (var writer = new MacMp4Recording(failed, 1280, 720, includeAudio: false))
{
    var pixels = new byte[1280 * 720 * 3 / 2];
    Task.Run(() => Expect<InvalidOperationException>(writer.Dispose)).GetAwaiter().GetResult();
    Expect<ArgumentException>(() => writer.OnVideo(TimeSpan.Zero, pixels.AsSpan(1), 1280, 720));
    writer.OnVideo(TimeSpan.Zero, pixels, 1280, 720);
    Expect<IOException>(() => writer.OnVideo(TimeSpan.Zero, pixels, 1280, 720));
}
if (File.Exists(failed) || Directory.EnumerateFiles(directory, "*.partial").Any()) throw new Exception("Failed recording was published or left a partial file.");
Console.WriteLine("PASS MP4 audio/video, video-only, ownership, thread guard, timestamps, empty/failure cleanup and existing destination protection");

static void Expect<T>(Action action) where T : Exception
{
    try { action(); } catch (T) { return; }
    throw new Exception("Expected " + typeof(T).Name);
}
