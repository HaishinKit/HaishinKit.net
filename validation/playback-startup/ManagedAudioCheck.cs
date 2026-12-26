using System.Net;
using System.Reflection;
using System.Runtime.CompilerServices;
using HaishinKit.Mixer.Screens;
using HaishinKit.Playback;
using HaishinKit.Streaming;
using HaishinKit.Streaming.Rtmp;
using HaishinKit.Streaming.Srt;
using HaishinKit.Streaming.WebRtc;

internal static class ManagedAudioCheck
{
    private const BindingFlags Hidden = BindingFlags.Instance | BindingFlags.NonPublic;

    internal static async Task Run()
    {
        CheckInput(new RtmpInput());
        CheckInput(new SrtListener());
        // Exercise WHEP's playback implementation without opening a native peer.
        CheckInput((WhepPlayback)RuntimeHelpers.GetUninitializedObject(typeof(WhepPlayback)));
        CheckNestedRead();
        await CheckLoop();
        await CheckRegisteredPlayback();
    }

    private static Action<TimeSpan, short[]> Prepare(IStreamPlayback input, TimeProvider? time = null)
    {
        var field = input.GetType().GetField("playback", Hidden)!;
        var sink = Activator.CreateInstance(field.FieldType, [48000, 2, time ?? new ManualTime()])!;
        field.SetValue(input, sink);
        field.FieldType.GetMethod("AddVideo")!.Invoke(sink,
            [TimeSpan.Zero, TimeSpan.FromMinutes(1), new ScreenFrame(new byte[6], 2, 2), null]);
        return field.FieldType.GetMethod("AddAudio")!.CreateDelegate<Action<TimeSpan, short[]>>(sink);
    }

    private static short[] Pcm(int count, short value) => Enumerable.Repeat(value, count * 2).ToArray();

    internal static object CreateReader(IStreamPlayback input)
    {
        var type = typeof(StreamSession).Assembly.GetType("HaishinKit.Playback.PlaybackAudioReader")!;
        return Activator.CreateInstance(type, BindingFlags.Public | Hidden, null, [input], null)!;
    }

    private static Func<long, int, ScreenAudioFrame?> Bind(object reader) =>
        reader.GetType().GetMethod("Read", Hidden)!.CreateDelegate<Func<long, int, ScreenAudioFrame?>>(reader);

    private static void CheckNestedRead()
    {
        var source = new RtmpInput();
        var nested = new SrtListener(); // Its public GetAudio also uses the managed clock.
        var time = new NestedTime();
        Prepare(source, time)(TimeSpan.Zero, Pcm(48000, 3));
        Prepare(nested)(TimeSpan.Zero, Pcm(48000, 7));
        var read = Bind(CreateReader(source));
        var first = read(0, 960)!.Value;
        ReadOnlyMemory<short> retained = default;
        time.OnRead = () => retained = nested.GetAudio(0, 960)!.Value.Samples;
        var second = read(960, 960)!.Value;
        try { read(-1, 960); throw new IOException("Accepted a negative sample position."); }
        catch (ArgumentOutOfRangeException) { }
        var afterFailure = nested.GetAudio(960, 960)!.Value;
        var other = Bind(CreateReader(source))(1920, 960)!.Value;
        if (!first.Samples.Equals(second.Samples) || first.Samples.Equals(other.Samples) ||
            retained.Length != 1920 || retained.Span.IndexOfAnyExcept((short)7) >= 0 ||
            first.Samples.Span.IndexOfAnyExcept((short)3) >= 0 || first.Samples.Equals(afterFailure.Samples))
            throw new IOException("Managed PCM escaped its read or crossed playback loops.");
        Console.WriteLine("PASS: nested public pull and failed managed read keep PCM local to each loop");
    }

    private sealed class NestedTime : TimeProvider
    {
        public Action? OnRead;
        public override long GetTimestamp()
        {
            Interlocked.Exchange(ref OnRead, null)?.Invoke();
            return 0;
        }
    }

    private static void CheckInput(IStreamPlayback input)
    {
        var add = Prepare(input);
        var clock = typeof(StreamSession).Assembly.GetType("HaishinKit.Streaming.IManagedPlaybackClock")!;
        var reader = CreateReader(input);
        var read = Bind(reader);
        var storage = reader.GetType().GetField("buffer", Hidden)!;
        if (read(0, 960) != null || storage.GetValue(reader) != null) throw new IOException("Allocated before startup.");
        add(TimeSpan.Zero, Pcm(19200, 3));
        add(TimeSpan.FromMilliseconds(405), Pcm(240, 4));
        add(TimeSpan.FromMilliseconds(415), Pcm(120, 5));
        add(TimeSpan.FromMilliseconds(440), Pcm(960, 0));
        add(TimeSpan.FromMilliseconds(460), Pcm(48000, 6));
        var first = read(0, 960)!.Value;
        var partial = read(19200, 960)!.Value;
        var expected = new short[1920];
        expected.AsSpan(480, 480).Fill(4);
        expected.AsSpan(1440, 240).Fill(5);
        if (partial.Channels != 2 || !first.Samples.Equals(partial.Samples) ||
            !partial.Samples.Span.SequenceEqual(expected) ||
            read(20160, 960) != null ||
            read(21120, 960) is not { } silence || silence.Samples.Span.IndexOfAnyExcept((short)0) >= 0 ||
            read(22080, 480)?.Samples.Length != 960 ||
            read(22560, 24000)?.Samples.Length != 48000 || storage.GetValue(reader) != null)
            throw new IOException("Managed PCM gap, silence, sample jump, resize or retention failure.");

        var owned = clock.GetMethod("GetManagedAudio")!.CreateDelegate<Func<long, int, ScreenAudioFrame?>>(input);
        var retained = owned(46560, 960)!.Value;
        if (retained.Samples.Equals(owned(47520, 960)!.Value.Samples) ||
            input.GetAudio(48480, 960)!.Value.Samples.Equals(input.GetAudio(49440, 960)!.Value.Samples))
            throw new IOException("Legacy or direct pulls reused borrowed PCM.");

        // No reflection, producer allocations or async scheduling inside the measurement.
        add = Prepare(input);
        var block = Pcm(960, 7);
        for (int i = 0; i < 20; i++) add(TimeSpan.FromMilliseconds(i * 20), block);
        void Tick(int i)
        {
            add(TimeSpan.FromMilliseconds((i + 20) * 20), block);
            if (read(i * 960L, 960) is not { } frame || frame.Samples.Length != 1920 ||
                frame.Samples.Span.IndexOfAnyExcept((short)7) >= 0 || frame.Samples.Equals((ReadOnlyMemory<short>)block))
                throw new IOException("Missing or aliased managed audio.");
        }
        for (int i = 0; i < 64; i++) Tick(i);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 64; i < 1064; i++) Tick(i);
        long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
        if (bytes != 0) throw new IOException($"Managed audio allocated {bytes} bytes.");
        Console.WriteLine($"PASS: {input.GetType().Name} managed PCM gaps, silence and resize, {bytes} bytes per 1000 stereo blocks");
    }

    private static async Task CheckLoop()
    {
        // Use the built-in connector path with a new, prefilled listener on every attempt.
        Func<Action<IStreamPlayback>, Func<IStreamPlaybackObserver?>, Action<IPEndPoint, bool>, CancellationToken,
            Task<(IStreamPlayback, Task)>> connect = (_, _, _, _) =>
        {
            var input = new SrtListener();
            var add = Prepare(input);
            for (int i = 0; i < 100; i++) add(TimeSpan.FromMilliseconds(i * 20), Pcm(960, (short)(i + 1)));
            return Task.FromResult(((IStreamPlayback)input, Task.Delay(Timeout.Infinite)));
        };
        await using var session = (StreamSession)Activator.CreateInstance(typeof(StreamSession), Hidden, null,
            [connect, PlaybackCatchUpPolicy.None], null)!;
        ReadOnlyMemory<short> manual = default;
        var output = new Output((_, frame) => manual = frame.Samples);
        session.RegisterPlaybackOutput(output);
        await session.ConnectAsync();
        var retained = session.GetAudio(0, 960)!.Value;
        session.DeliverPlayback(960, 960);
        var second = manual;
        session.DeliverPlayback(1920, 960);
        session.UnregisterPlaybackOutput(output);
        await session.CloseAsync();
        if (retained.Samples.Span[0] != 1 || second.Span[0] != 2 || manual.Span[0] != 3)
            throw new IOException("A later pull overwrote public or manual PCM.");

        session.SetAutomaticPlayback(samplesPerChannel: 960);
        ReadOnlyMemory<short> previous = default;
        for (int attempt = 0; attempt < 2; attempt++)
        {
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            ReadOnlyMemory<short> current = default;
            long start = -1;
            var slow = new Output((sample, frame) =>
            {
                current = frame.Samples;
                start = sample;
                Thread.Sleep(50); // The next tick must skip an overdue block.
                throw new IOException("Simulated output failure.");
            });
            var observer = new Output((sample, frame) =>
            {
                if (!frame.Samples.Equals(current) || current.Equals(previous) ||
                    frame.Samples.Span.IndexOfAnyExcept((short)(1 + (sample - start) / 960)) >= 0)
                    done.TrySetException(new IOException("Output storage or sample clock changed during delivery."));
                if (sample == start) session.UnregisterPlaybackOutput(slow);
                else if (sample - start >= 1920) done.TrySetResult();
            });
            session.RegisterPlaybackOutput(slow);
            session.RegisterPlaybackOutput(observer);
            await session.ConnectAsync();
            await done.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await session.CloseAsync();
            session.UnregisterPlaybackOutput(observer);
            previous = current;
        }
        Console.WriteLine("PASS: owned public and manual PCM, automatic fan-out, slow output, detach and reconnect");
    }

    private static async Task CheckRegisteredPlayback()
    {
        var registry = new StreamSessionRegistry();
        var samples = Pcm(960, 9);
        registry.RegisterPlayback("fixture", (_, _) =>
            Task.FromResult(((IStreamPlayback)new SharedSource(samples), Task.Delay(Timeout.Infinite))));
        await using var session = registry.CreatePlaybackSession("fixture://host/play");
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ReadOnlyMemory<short> first = default;
        session.RegisterPlaybackOutput(new Output((_, frame) =>
        {
            if (frame.Samples.Equals((ReadOnlyMemory<short>)samples) || frame.Samples.Equals(first))
                done.TrySetException(new IOException("Aliased PCM from a registered source."));
            if (first.IsEmpty) first = frame.Samples;
            else done.TrySetResult();
        }));
        session.SetAutomaticPlayback(samplesPerChannel: 960);
        await session.ConnectAsync();
        await done.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Console.WriteLine("PASS: registered playback still copies external PCM");
    }

    private sealed class SharedSource(short[] samples) : IStreamPlayback
    {
        public ScreenAudioFrame? GetAudio(long firstSample, int samplesPerChannel) => new(samples, 2);
        public ScreenFrame? GetVideo() => null;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class Output(Action<long, ScreenAudioFrame> receive) : IStreamPlaybackOutput
    {
        public void OnAudio(long firstSample, ScreenAudioFrame frame) => receive(firstSample, frame);
        public void OnVideo(ScreenFrame frame) { }
    }
}
