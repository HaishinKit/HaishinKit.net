using System.Buffers;
using System.Reflection;
using HaishinKit.Codecs;
using HaishinKit.Containers.MpegTs;
using HaishinKit.Playback;
using HaishinKit.Streaming;

// Exercise the file worker with a full read-ahead queue and no native decoder.
internal sealed class FilePictureCheck : IVideoDecoderFactory, IVideoDecoder
{
    private const int QueueSize = 32, Warmup = 32, Measured = 128, Count = Warmup + Measured + QueueSize;
    private const int MinLength = 98_305, Lengths = 17;
    private enum End { Eof, Failure, Cancel }
    private static ReadOnlySpan<byte> Header => [0, 0, 0, 1, 9, 0xf0, 0, 0, 1, 0x65, 0x80];
    private static int Length(int index) => MinLength + index % Lengths;
    private static TimeSpan Pts(int index) => TimeSpan.FromMilliseconds(index + 2 * (index % 2));
    private static TimeSpan? Dts(int index) => index % 2 == 0 ? null : TimeSpan.FromMilliseconds(index);
    private VideoDecoderOutput output = null!;
    private Action? duringPush;
    private int pushes;
    private long before, allocated;

    internal static async Task Run(string path)
    {
        using (var writer = new TransportStreamRecording(path))
        {
            await writer.PublishAsync(new(new(VideoStreamCodec.H264AnnexB, 16, 16, 30, default),
                new(AudioStreamCodec.AacRaw, 48000, 2, new byte[] { 0x11, 0x90 })), default);
            var data = new byte[MinLength + Lengths - 1];
            Header.CopyTo(data);
            for (int i = 0; i < Count; i++)
            {
                data.AsSpan(Header.Length).Fill((byte)(i + 1));
                await writer.SendVideoAsync(new(data.AsMemory(0, Length(i)), Pts(i), Dts(i)), default);
            }
            await writer.CloseAsync(default);
        }

        var check = new FilePictureCheck();
        var registry = new VideoCodecRegistry();
        registry.Register(check);
        await using var player = new FileMediaPlayer(path, loop: false, videoDecoders: registry);
        await player.Completion.WaitAsync(TimeSpan.FromSeconds(10));
        if (player.Failed || player.CompletedLoops != 1 || check.pushes != Count)
            throw new IOException($"File read-ahead corrupted a picture or timestamp after {check.pushes} pushes.");
        Console.WriteLine($"MPEG-TS file read-ahead: {check.allocated} managed bytes for {Measured} pictures after warmup.");
        if (check.allocated > 16 * Measured) throw new IOException("Per-picture MPEG-TS payload allocation.");
        foreach (var end in Enum.GetValues<End>()) CheckReturns(path, end);
        Console.WriteLine("PASS: MPEG-TS picture contents, timestamps and buffer returns at EOF, failure and cancellation.");
    }

    private static void CheckReturns(string path, End end)
    {
        // Supply a tracking pool to the same single-pass reader used by FileMediaPlayer.
        var pool = new TrackingPool();
        using var stop = new CancellationTokenSource();
        var failure = new IOException("Decoder failure.");
        var check = new FilePictureCheck();
        check.duringPush = () =>
        {
            if (pool.Active != Math.Min(QueueSize, Count - check.pushes + 1))
                throw new IOException("Released a queued picture before Push returned.");
            if (end == End.Failure) throw failure;
            if (end == End.Cancel) stop.Cancel();
        };
        var registry = new VideoCodecRegistry();
        registry.Register(check);
        var type = typeof(FileMediaPlayer).Assembly.GetType("HaishinKit.Playback.FileMpegTsPlayback", true)!;
        var decoderType = typeof(FileMediaPlayer).GetNestedType("FileDecoder", BindingFlags.NonPublic)!;
        int drained = 0;
        VideoDecoderOutput output = (_, _, _) => drained++;
        using var decoder = (IDisposable)Activator.CreateInstance(decoderType, [registry, output, stop.Token])!;
        using var audio = new FileMediaAudioDecoder(new(), () => throw new IOException("Unexpected audio."));
        var reader = Activator.CreateInstance(type,
            [decoder, audio, (Action<TimeSpan>)(_ => { }), (Action)(() => { }), stop.Token, pool])!;
        var decode = type.GetMethod("Decode", BindingFlags.Instance | BindingFlags.NonPublic)!
            .CreateDelegate<Action<Stream, byte[]>>(reader);
        using var input = File.OpenRead(path);
        try
        {
            decode(input, new byte[188 * 64]);
            if (end != End.Eof) throw new IOException("File reader ignored decoder failure or stop.");
        }
        catch (IOException error) when (error == failure) { }
        catch (OperationCanceledException error) when (end == End.Cancel && error.CancellationToken == stop.Token) { }
        if (pool.Active != 0 || check.pushes != (end == End.Eof ? Count : 1) || drained != (end == End.Eof ? 1 : 0))
            throw new IOException($"File {end}: {pool.Active} active buffers, {check.pushes} pushes, {drained} drains.");
    }

    public string Identifier => "file-pictures";
    public IReadOnlyCollection<VideoStreamCodec> Codecs => [VideoStreamCodec.H264AnnexB];
    public bool IsAvailable(VideoStreamCodec codec) => true;
    public IVideoDecoder Create(VideoStreamCodec codec, VideoDecoderOutput callback)
    {
        output = callback;
        return this;
    }

    public void Push(ReadOnlySpan<byte> data, TimeSpan pts, TimeSpan? dts = null)
    {
        int i = pushes;
        if (data.Length != Length(i) || !data.StartsWith(Header) ||
            data[Header.Length..].ContainsAnyExcept((byte)(i + 1)) || pts != Pts(i) || dts != Dts(i))
            throw new IOException("Unexpected picture, padding or decode order.");
        // Count the worker's allocations between callbacks, before the end-of-file drain.
        if (++pushes == Warmup) before = GC.GetAllocatedBytesForCurrentThread();
        if (pushes == Warmup + Measured) allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        duringPush?.Invoke();
    }

    public void Drain() => output(new(new byte[384], 16, 16), TimeSpan.Zero, TimeSpan.Zero);
    public void Reset() => throw new IOException("Unexpected reset.");
    public void Dispose() { }

    private sealed class TrackingPool : ArrayPool<byte>
    {
        private readonly HashSet<byte[]> active = [];
        internal int Active => active.Count;
        public override byte[] Rent(int minimumLength)
        {
            var buffer = new byte[minimumLength + 7];
            active.Add(buffer);
            return buffer;
        }
        public override void Return(byte[] array, bool clearArray = false)
        {
            if (!active.Remove(array)) throw new IOException("Duplicate picture buffer return.");
            Array.Fill(array, (byte)255);
        }
    }
}
