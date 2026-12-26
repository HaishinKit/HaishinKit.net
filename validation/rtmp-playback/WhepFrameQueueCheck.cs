using System.Buffers;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using HaishinKit.Codecs;
using HaishinKit.Streaming;
using HaishinKit.Streaming.WebRtc;

// Exercise the native copy, bounded queue and synchronous decoder without opening a peer.
internal sealed class WhepInput : TimeProvider
{
    private const BindingFlags Hidden = BindingFlags.NonPublic | BindingFlags.Instance;
    private static readonly Type Receiver = typeof(WhepPlayback);
    private readonly object queue;
    private readonly Action<bool, nint, int, uint> enqueue;
    private long arrival;
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public override long GetTimestamp() => arrival;
    internal readonly Func<bool, ConnectionStatistics> Statistics;
    internal readonly Action Complete;

    internal WhepInput(ArrayPool<byte>? pool = null)
    {
        pool ??= (ArrayPool<byte>)Receiver.GetField("FrameBuffers", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        var type = Receiver.GetNestedType("FrameQueue", BindingFlags.NonPublic)!;
        queue = Activator.CreateInstance(type, [pool, this])!;
        enqueue = type.GetMethod("Enqueue")!.CreateDelegate<Action<bool, nint, int, uint>>(queue);
        Statistics = type.GetMethod("GetStatistics")!.CreateDelegate<Func<bool, ConnectionStatistics>>(queue);
        Complete = type.GetMethod("Complete")!.CreateDelegate<Action>(queue);
    }

    internal void Send(bool video, byte[] data, int index = 0)
    {
        var pin = GCHandle.Alloc(data, GCHandleType.Pinned);
        try
        {
            arrival = TimeSpan.FromMilliseconds(90 + (video ? 40 : 20) * index).Ticks;
            enqueue(video, pin.AddrOfPinnedObject(), data.Length, 90000u + (uint)index * (video ? 3600u : 960u));
        }
        finally { pin.Free(); }
    }

    internal WhepPlayback Decode(object playback, VideoCodecRegistry registry, CancellationTokenSource stop,
        VideoStreamCodec codec, bool canObserve = true)
    {
        var receiver = RuntimeHelpers.GetUninitializedObject(Receiver);
        Receiver.GetField("queue", Hidden)!.SetValue(receiver, queue);
        Receiver.GetField("playback", Hidden)!.SetValue(receiver, playback);
        Receiver.GetField("videoCodec", Hidden)!.SetValue(receiver, codec);
        Receiver.GetField("stop", Hidden)!.SetValue(receiver, stop);
        var decode = Receiver.GetMethod("Decode", Hidden)!.CreateDelegate<Action<bool, VideoCodecRegistry>>(receiver);
        decode(canObserve, registry);
        return (WhepPlayback)receiver;
    }
}

internal sealed class WhepFrameQueueCheck : IAudioDecoderFactory, IAudioDecoder
{
    private readonly VideoCodecRegistry registry = new();
    private readonly IOException failure = new("WHEP decoder failure.");
    private Action? creating;
    private Action<ReadOnlySpan<byte>> decoding = null!;

    internal static void Run()
    {
        var check = new WhepFrameQueueCheck();
        AudioCodecRegistry.Shared.Register(check);
        check.registry.Register(new WhepAvcRecoveryCheck());
        check.CheckFullQueue();
        check.CheckStop();
        check.CheckAllocation(video: true, 98305);
        check.CheckAllocation(video: false, 173);
        Console.WriteLine("PASS: WHEP native copy, packet lengths, queue drops, stop, failures and buffer returns.");
    }

    private void Decode(WhepInput input, CancellationTokenSource stop)
    {
        var type = typeof(VideoCodec).Assembly.GetType("HaishinKit.Playback.DecodedMediaPlayback", true)!;
        var playback = Activator.CreateInstance(type, [48000, 2, TimeProvider.System])!;
        input.Decode(playback, registry, stop, VideoStreamCodec.H264AnnexB, canObserve: false);
    }

    private void CheckFullQueue()
    {
        var pool = new TrackingPool();
        var input = new WhepInput(pool);
        byte[] packet = [0, 1, 2];
        for (byte i = 0; i < 100; i++)
        {
            packet[0] = i;
            input.Send(false, packet, i);
        }
        packet[0] = 255;
        var stats = input.Statistics(true);
        if (pool.Active != 96 || stats.ReceiveQueueDrops != 4 || stats.Total != new MediaTraffic(300, 0, 100, 0))
            throw new IOException($"Incorrect WHEP queue overflow: {stats}, {pool.Active} active.");

        // Complete the writer between Rent and TryWrite, while the reader still has a backlog.
        pool.OnRent = input.Complete;
        input.Send(false, packet);
        var after = input.Statistics(false);
        if (pool.Active != 96 || after.ReceiveQueueDrops != 4 || after.Interval != new MediaTraffic(3, 0, 1, 0))
            throw new IOException("WHEP failed to return a rejected write or counted it as an eviction.");

        int expected = 4;
        decoding = data =>
        {
            if (data is not [var value, 1, 2] || value != expected++)
                throw new IOException("Opus received stale bytes, padding or the wrong packet.");
        };
        using var stop = new CancellationTokenSource();
        Decode(input, stop);
        if (expected != 100 || pool.Active != 0) throw new IOException("WHEP lost a packet or leaked a buffer.");
    }

    private void CheckStop()
    {
        var oversized = new byte[4 * 1024 * 1024 + 1];
        foreach (string at in new[] { "create", "decode", "cancel" })
        {
            var pool = new TrackingPool();
            var input = new WhepInput(pool);
            input.Send(false, [1]);
            input.Send(true, [1]);
            input.Send(true, oversized);
            if (pool.Active != 2 || input.Statistics(false).Total != new MediaTraffic(1, oversized.Length + 1, 1, 2))
                throw new IOException("WHEP changed the 4 MiB frame limit or traffic accounting.");

            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            creating = at == "create" ? () => throw failure : null;
            decoding = _ =>
            {
                if (at == "decode") throw failure;
                stop.Cancel();
                input.Complete();
            };
            // Hold a native callback inside Rent until the decoder has drained and exited.
            using var rented = new ManualResetEventSlim();
            using var resume = new ManualResetEventSlim();
            pool.OnRent = () => { rented.Set(); resume.Wait(); };
            var pending = Task.Run(() => input.Send(false, [2]));
            bool failed = false;
            try
            {
                if (!rented.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException("No WHEP callback.");
                Decode(input, stop);
            }
            catch (IOException error) when (error == failure) { failed = true; }
            finally
            {
                resume.Set();
                pending.GetAwaiter().GetResult();
            }
            if (failed != (at != "cancel") || stop.IsCancellationRequested != (at == "cancel") ||
                pool.Active != 0 || input.Statistics(false).ReceiveQueueDrops != 0)
                throw new IOException($"WHEP shutdown during {at} lost a failure or leaked {pool.Active} buffers.");
        }
    }

    private void CheckAllocation(bool video, int length)
    {
        var input = new WhepInput();
        var data = new byte[length];
        for (int i = 0; i < 128; i++) input.Send(video, data);
        const int count = 1024;
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < count; i++) input.Send(video, data);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        Decode(input, stop);
        if (allocated > 16 * count || input.Statistics(false).ReceiveQueueDrops != count + 32)
            throw new IOException($"WHEP allocated {allocated} bytes or changed drop behavior.");
        Console.WriteLine($"WHEP full queue: {allocated} managed bytes for {count} callbacks of {length} bytes after warmup.");
    }

    public string Identifier => "whep-frame-queue";
    public IReadOnlyCollection<AudioStreamCodec> Codecs => [AudioStreamCodec.Opus];
    public bool IsAvailable(AudioStreamCodec codec) => true;
    public IAudioDecoder Create(AudioStreamCodec codec) { creating?.Invoke(); return this; }
    public int SampleRate => 48000;
    public int PlaybackChannels => 2;
    public short[]? Decode(ReadOnlySpan<byte> packet, out ReadOnlySpan<short> pcm, out int channels)
    {
        decoding(packet);
        pcm = default;
        channels = 2;
        return null;
    }
    public void Reset() { }
    public void Dispose() { }

    private sealed class TrackingPool : ArrayPool<byte>
    {
        private readonly HashSet<byte[]> active = [];
        public int Active { get { lock (active) return active.Count; } }
        public Action? OnRent;
        public override byte[] Rent(int minimumLength)
        {
            var buffer = new byte[minimumLength + 7];
            lock (active) active.Add(buffer);
            OnRent?.Invoke();
            return buffer;
        }
        public override void Return(byte[] array, bool clearArray = false)
        {
            lock (active)
                if (!active.Remove(array)) throw new IOException("WHEP double return.");
            Array.Fill(array, (byte)255);
        }
    }
}
