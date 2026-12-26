using System.Reflection;
using System.Runtime.CompilerServices;
using HaishinKit.Mixer.Audio;
using HaishinKit.Mixer.Devices;

static partial class AudioRuntimeChecks
{
    delegate void ReadBlocks(Action<short[]> receive, CancellationToken stop, Func<short[], bool> transfer,
        Action interrupt, TimeProvider? clock, CancellationToken disconnected, bool reuseBuffer);

    static void MicrophoneBuffers()
    {
        var read = typeof(MediaDeviceSession).Assembly.GetType("HaishinKit.Mixer.Devices.MicrophoneTimeout", true)!
            .GetMethod("ReadBlocks", BindingFlags.Static | BindingFlags.NonPublic)!.CreateDelegate<ReadBlocks>();

        // Direct PipeWire reads omit the timer. Public sessions on both platforms use it.
        foreach (var clock in new MicrophoneClock?[] { null, new() })
        {
            var retained = new List<short[]>();
            read(retained.Add, default, pcm =>
            {
                pcm.AsSpan().Fill((short)(retained.Count + 1));
                return retained.Count < 3;
            }, () => Check(false), clock, default, reuseBuffer: false);
            Check(retained.Count == 3 && retained.Distinct().Count() == 3);
            for (int i = 0; i < retained.Count; ++i)
                Check(retained[i].Length == 1920 && !retained[i].AsSpan().ContainsAnyExcept((short)(i + 1)));
        }

        // Feed the track's actual FIFO callback on this thread without opening a device.
        var mic = new MediaDevice("fixture:buffers", "Fixture", MediaDeviceKind.Microphone);
        Action<short[]>? append = null;
        using var track = CreateTrack(mic, null, receive =>
        {
            append = receive;
            return MediaDeviceSession.Microphone(receive, (_, _, token) => token.WaitHandle.WaitOne());
        });
        Check(append == null && track.Read(Span<short>.Empty, false) && append != null);

        // Count from one transfer to the next, including the FIFO and deadline.
        short[]? scratch = null;
        int blocks = 0;
        long before = 0, allocated = -1;
        read(pcm => { append!(pcm); blocks++; }, default, pcm =>
        {
            scratch ??= pcm;
            Check(ReferenceEquals(scratch, pcm) && pcm.Length == 1920);
            if (blocks == 128) before = GC.GetAllocatedBytesForCurrentThread();
            if (blocks == 128 + 1024)
            {
                allocated = GC.GetAllocatedBytesForCurrentThread() - before;
                return false;
            }
            pcm.AsSpan().Fill((short)(blocks + 1));
            return true;
        }, () => Check(false), new MicrophoneClock(), default, reuseBuffer: true);
        Check(blocks == 128 + 1024 && allocated is >= 0 and < 1024 * 32);
        var result = new short[1920];
        for (int i = blocks - 4; i <= blocks; ++i)
        {
            Check(track.Read(result, false));
            Check(!result.AsSpan().ContainsAnyExcept((short)i));
        }
        append!(scratch!);
        Check(track.Read(result, true) && !result.AsSpan().ContainsAnyExcept((short)0));
        append!(scratch!);
        Check(track.Read(result, false) && !result.AsSpan().ContainsAnyExcept((short)0));
        track.Stop();

        // A stop or device loss during a transfer suppresses the in-flight block.
        foreach (bool stop in new[] { false, true })
        {
            using var cancel = new CancellationTokenSource();
            var clock = new MicrophoneClock();
            try
            {
                read(_ => Check(false), stop ? cancel.Token : default, pcm =>
                {
                    Check(!ReferenceEquals(scratch, pcm));
                    cancel.Cancel();
                    return true;
                }, () => Check(false), clock, stop ? default : cancel.Token, reuseBuffer: true);
                throw new InvalidOperationException("Missed capture cancellation.");
            }
            catch (OperationCanceledException error) when (error.CancellationToken == cancel.Token) { }
            Check(clock.Disposed);
        }
        Console.WriteLine($"PASS: retained public PCM blocks, track mute, stop and disconnect, {allocated} bytes per 1024 simulated transfers.");
    }

    [UnsafeAccessor(UnsafeAccessorKind.Constructor)]
    static extern PcmInputBuffer CreateBuffer(int sampleRate);

    static void PcmRing()
    {
        foreach (int rate in new[] { 11_025, 48_000, 96_000 })
        {
            var fifo = CreateBuffer(rate);
            var expected = new Queue<short>();
            int capacity = (int)Math.Ceiling(rate * 0.1);
            int value = 0;
            void Write(int frames)
            {
                var input = new short[frames * 2];
                for (int i = 0; i < input.Length; i++) expected.Enqueue(input[i] = (short)(++value % short.MaxValue));
                while (expected.Count > capacity * 2) expected.Dequeue();
                fifo.Append(input);
                Array.Clear(input);
            }
            void Read(int frames)
            {
                var actual = new short[frames * 2];
                actual.AsSpan().Fill(-1);
                fifo.Read(actual);
                foreach (short sample in actual)
                    Check(sample == (expected.TryDequeue(out short next) ? next : 0));
            }
            Write(capacity - 1);
            Read(capacity / 3);
            Write(0);
            Write(10); // Wrap without losing data.
            Read(0);
            Read(capacity - capacity / 3 + 3); // Cross the wrap, leaving six frames.
            Write(capacity - 1); // Drop just five old frames.
            fifo.Muted = false;
            Read(1);
            Read(capacity);
            Write(17);
            Write(capacity * 3 + 1);
            Read(capacity + 100);
            Write(capacity);
            Read(7);
            Write(8);
            fifo.Muted = true;
            fifo.Append([10, 11]);
            fifo.Muted = false;
            expected.Clear();
            Read(10);
            Write(12);
            fifo.Clear();
            expected.Clear();
            Read(10);
            Write(2);
            Read(3);
        }
        Console.WriteLine("PASS: 100 ms PCM ring wrap, overflow, partial and oversized transfers, clearing and zero-fill.");
    }
}
