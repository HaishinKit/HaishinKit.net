using System.Reflection;
using HaishinKit.Codecs;
using HaishinKit.Mixer.Graphics;
using HaishinKit.Streaming;

internal sealed class AutomaticDecoderCheck(VideoStreamCodec codec)
{
    sealed class Reports : IProgress<VideoCodecSelection>
    {
        internal readonly List<VideoCodecSelection> Items = [];
        public void Report(VideoCodecSelection value) => Items.Add(value);
    }

    sealed class ClosedLog : System.Diagnostics.TraceListener, IProgress<VideoCodecSelection>
    {
        public void Report(VideoCodecSelection value) => throw new IOException("Observer is unavailable.");
        public override void Write(string? message) => throw new IOException("Trace sink is unavailable.");
        public override void WriteLine(string? message) => Write(message);
    }

    IVideoDecoder New(IVideoDecoderFactory[] candidates, Func<VideoDecoderOutput, IVideoDecoder> software,
        VideoDecoderOutput output, IProgress<VideoCodecSelection>? reports = null, bool hlg = false) =>
        (IVideoDecoder)Activator.CreateInstance(typeof(VideoCodecRegistry).Assembly.GetType("HaishinKit.Codecs.AutomaticVideoDecoder")!,
            BindingFlags.Instance | BindingFlags.NonPublic, null, [codec,
                candidates.Select((candidate, i) => ($"test-{i}", candidate)).ToArray(),
                software, output, hlg, reports], null)!;

    sealed class Factory(VideoStreamCodec expected, Func<VideoDecoderOutput, IVideoDecoder> create) : IVideoDecoderFactory
    {
        public string Identifier => "test-decoder";
        public IReadOnlyCollection<VideoStreamCodec> Codecs => [expected];
        public bool IsAvailable(VideoStreamCodec codec) => codec == expected;
        public IVideoDecoder Create(VideoStreamCodec codec, VideoDecoderOutput output) =>
            codec == expected ? create(output) : throw new Exception("Wrong codec passed to hardware.");
    }

    internal static IVideoDecoder RequireGpu(Func<VideoDecoderOutput, IVideoDecoder> open,
        VideoDecoderOutput output, bool hlg)
    {
        const VideoStreamCodec codec = VideoStreamCodec.HevcAnnexB;
        return new AutomaticDecoderCheck(codec).New([new Factory(codec, open)],
            _ => throw new IOException("Replayed after GPU host output."), output, hlg: hlg);
    }

    sealed class Decoder(VideoDecoderOutput output, int failAt = 0) : IVideoDecoder
    {
        int count;
        public bool Released { get; private set; }
        public void Push(ReadOnlySpan<byte> data, TimeSpan pts, TimeSpan? dts = null)
        {
            ObjectDisposedException.ThrowIf(Released, this);
            if (++count == failAt) throw new IOException("GPU rejected access unit");
            if (failAt != 0) return;
            if (pts.Ticks != data[0] || dts?.Ticks != data[0] - 1)
                throw new Exception("Replay corrupted the bitstream, PTS or DTS.");
            output(new(new byte[6], 2, 2), pts, TimeSpan.FromTicks(1));
        }
        public void Reset() => count = 0;
        public void Drain() { }
        public void Dispose() => Released = true;
    }

    sealed class Capture(List<byte[]> packets) : IVideoDecoder
    {
        public void Push(ReadOnlySpan<byte> data, TimeSpan pts, TimeSpan? dts = null) => packets.Add(data.ToArray());
        public void Reset() { }
        public void Drain() { }
        public void Dispose() { }
    }

    void CheckAvcReset()
    {
        byte[] aud = [0, 0, 0, 1, 9, 0xf0];
        byte[] sps = [0, 0, 0, 1, 0x67, 11];
        byte[] pps = [0, 0, 1, 0x68, 12];
        byte[] idr = [0, 0, 1, 0x65, 13];
        byte[] delta = [0, 0, 1, 0x41, 14];
        byte[] first = [.. sps, .. pps, .. idr];
        var packets = new List<byte[]>();
        using var player = New([new Factory(codec, send => new Decoder(send, 1))],
            _ => new Capture(packets), (_, _, _) => { });
        player.Push(first, TimeSpan.Zero);
        player.Reset();
        player.Push(delta, TimeSpan.FromTicks(1));
        player.Push(idr, TimeSpan.FromTicks(2));
        if (packets.Count != 2 || !packets[1].SequenceEqual(first))
            throw new Exception("Lost SPS/PPS or sent a dependent picture on AVC recovery.");
        player.Reset();
        byte[] updated = [0, 0, 1, 0x67, 15, 0, 0, 1, 0x68, 16];
        player.Push(updated, TimeSpan.FromTicks(3));
        player.Push(idr, TimeSpan.FromTicks(4));
        player.Reset();
        player.Push(first, TimeSpan.FromTicks(5));
        if (packets.Count != 4 || !packets[2].SequenceEqual(updated.Concat(idr)) || !packets[3].SequenceEqual(first))
            throw new Exception("Incorrect replacement or duplicate AVC headers after reset.");

        void Resume(byte[] input, byte[] expected)
        {
            packets.Clear();
            player.Reset();
            player.Push([.. delta, .. idr], TimeSpan.Zero);
            player.Push(input, TimeSpan.FromTicks(10));
            if (packets is not [var actual] || !actual.SequenceEqual(expected))
                throw new Exception("Incorrect AVC recovery bytes or first-slice IDR decision.");
        }

        byte[] nextSps = [0, 0, 1, 0x67, 17];
        byte[] nextPps = [0, 0, 0, 1, 0x68, 18];
        Resume([.. aud, .. idr], [.. aud, .. first]);
        Resume([.. aud, .. nextSps, .. idr], [.. aud, .. nextSps, .. pps, .. idr]);
        Resume([.. aud, .. nextPps, .. idr], [.. aud, .. nextSps, .. nextPps, .. idr]);
        Resume([.. aud, .. first], [.. aud, .. first]);

        // The limit includes the start code. A larger replacement invalidates
        // only its own cached set. Uninterrupted input still passes through.
        foreach (var header in new[] { sps, pps })
        {
            byte[] limit = [.. header, .. new byte[65536 - header.Length - 1], 19];
            player.Push(limit, TimeSpan.Zero);
            Resume(idr, header == sps ? [.. limit, .. pps, .. idr] : [.. sps, .. limit, .. idr]);
            byte[] oversized = [.. limit, 20];
            player.Push(oversized, TimeSpan.Zero);
            player.Push([.. aud, .. delta], TimeSpan.Zero);
            if (!packets[1].SequenceEqual(oversized) || !packets[2].AsSpan().SequenceEqual([.. aud, .. delta]))
                throw new Exception("Changed uninterrupted AVC input.");
            Resume(idr, idr);
            Resume([.. aud, .. header, .. idr], [.. aud, .. first]);

            // Use the oversized in-band set once and retain only its cached counterpart.
            Resume([.. aud, .. oversized, .. idr], header == sps
                ? [.. aud, .. oversized, .. pps, .. idr] : [.. aud, .. sps, .. oversized, .. idr]);
            Resume(idr, idr);
            Resume(first, first);
        }
        Console.WriteLine("PASS: automatic AVC reset, IDR, AUD, partial replacements and bounded SPS/PPS retention");
    }

    public static void Run()
    {
        try { _ = new VideoCodecRegistry { Av1MaximumRetainedBytes = 0 }; throw new Exception("Invalid budget."); }
        catch (ArgumentOutOfRangeException) { }
        try { _ = new VideoCodecRegistry { SdrMaximumRetainedBytes = 0 }; throw new Exception("Invalid budget."); }
        catch (ArgumentOutOfRangeException) { }
        foreach (var format in new[] { VideoStreamCodec.H264AnnexB, VideoStreamCodec.HevcAnnexB, VideoStreamCodec.Av1 })
            new AutomaticDecoderCheck(format).Check();
    }

    void CheckBindings(VideoCodecRegistry registry, int? budget)
    {
        // Inspect the candidates before Create so this also works without native decoder drivers.
        const BindingFlags hidden = BindingFlags.Instance | BindingFlags.NonPublic;
        var candidates = typeof(VideoCodecRegistry).GetMethod("PlaybackCandidates", hidden)!;
        var routes = ((string Backend, IVideoDecoderFactory Factory)[])candidates.Invoke(registry, [codec, false])!;
        if (!routes.Select(route => route.Backend).SequenceEqual(CodecCapabilities.GetPlaybackHardware(codec)))
            throw new Exception($"Incorrect {codec} SDR candidate order.");
        foreach (var (backend, factory) in routes)
        {
            var required = budget is int limit ? CodecCapabilities.CreateHardwareDecoderRegistry(backend, codec, limit)
                : CodecCapabilities.CreateHardwareDecoderRegistry(backend, codec);
            if (!factory.Codecs.Contains(codec) || factory.Identifier != required.Factories.Single().Identifier)
                throw new Exception($"Mismatched automatic and explicit {backend}/{codec} factories.");

            int? expected = backend switch
            {
                "media-foundation" => budget ?? 1,
                "nvdec" => budget ?? 0,
                "video-toolbox" when factory is not GpuPlaybackDecoderFactory => null,
                _ => budget
            };
#if WINDOWS
            if (backend is "media-foundation" or "nvdec")
            {
                var device = codec == VideoStreamCodec.Av1 ? registry.Av1PlaybackDevice ?? registry.SdrPlaybackDevice
                    : registry.SdrPlaybackDevice;
                var bound = factory is GpuPlaybackDecoderFactory ? factory.GetType().GetField("device", hidden)!.GetValue(factory)
                    : factory.GetType().GetProperty("Device", hidden)!.GetValue(factory);
                if (bound != device) throw new Exception($"Wrong {backend}/{codec} playback device.");
                if (backend == "nvdec" && device == null) expected = 0;
            }
#endif
            var actual = (int?)factory.GetType().GetProperty("MaximumRetainedBytes", hidden | BindingFlags.Public)?.GetValue(factory);
            if (actual != expected) throw new Exception($"Wrong {backend}/{codec} budget: {actual} (expected {expected}).");
        }
    }

    void Check()
    {
        if (codec == VideoStreamCodec.H264AnnexB) CheckAvcReset();
        CheckBindings(new(), null);
        CheckBindings(new() { SdrMaximumRetainedBytes = 1024, Av1MaximumRetainedBytes = 2048 },
            codec == VideoStreamCodec.Av1 ? 2048 : 1024);
#if WINDOWS
        // Device identities only. No D3D11 resources are created.
        static DxgiVideoDevice Device() => (DxgiVideoDevice)System.Runtime.CompilerServices.RuntimeHelpers
            .GetUninitializedObject(typeof(DxgiVideoDevice));
        CheckBindings(new() { SdrPlaybackDevice = Device() }, null);
        CheckBindings(new() { SdrPlaybackDevice = Device(), Av1PlaybackDevice = Device(), SdrMaximumRetainedBytes = 1024 }, 1024);
#endif
        var registry = new VideoCodecRegistry { SdrMaximumRetainedBytes = 1024 };
        CheckBindings(registry, 1024);
        registry.Register(new Factory(codec, _ => throw new IOException("custom")));
        foreach (var name in new string?[] { null, "test-decoder" })
        {
            try { using var forced = registry.CreateDecoder(codec, (_, _, _) => { }, name); throw new Exception("Ignored override."); }
            catch (IOException error) when (error.Message == "custom") { }
        }

        int opened = 0;
        var frames = new List<long>();
        Decoder? first = null;
        IVideoDecoder Software(VideoDecoderOutput output) { opened++; return new Decoder(output); }
        void Receive(HaishinKit.Mixer.Screens.ScreenFrame _, TimeSpan pts, TimeSpan duration) => frames.Add(pts.Ticks);
        static void Submit(IVideoDecoder decoder, byte i)
        {
            Span<byte> data = stackalloc byte[] { i };
            decoder.Push(data, TimeSpan.FromTicks(i), TimeSpan.FromTicks(i - 1));
            data.Clear();
        }
        var reports = new Reports();
        using (var sink = new ClosedLog())
        {
            Decoder? openedDecoder = null;
            System.Diagnostics.Trace.Listeners.Add(sink);
            try
            {
                using var player = New([new Factory(codec, send => openedDecoder = new Decoder(send))],
                    Software, Receive, sink);
            }
            finally { System.Diagnostics.Trace.Listeners.Remove(sink); }
            if (openedDecoder is not { Released: true } || opened != 0)
                throw new Exception("A diagnostic failure leaked or replaced the new decoder.");
        }
        var missing = new DllNotFoundException("test");
        var terminal = new NotSupportedException("Host decoder unavailable.");
        try
        {
            using var unavailable = New([new Factory(codec, _ => throw missing)], _ => throw terminal, Receive, reports);
            throw new Exception("Lost standard decoder error.");
        }
        catch (TargetInvocationException error) when (ReferenceEquals(error.InnerException, terminal)) { }
        if (reports.Items is not [{ Backend: null, Failures: [{ Backend: "test-0", Error: DllNotFoundException }] }])
            throw new Exception("Missing hardware diagnostics on terminal failure.");
        reports.Items.Clear();
        using (var player = New([new Factory(codec, _ => throw missing),
            new Factory(codec, send => first = new Decoder(send, 3)), new Factory(codec, send => new Decoder(send, 1))],
            Software, Receive, reports))
        {
            if (reports.Items is not [{ Backend: "test-1", Hlg: false, Failures: [{ Backend: "test-0",
                    Reason: GpuVideoFailure.LibraryMissing }] }] || reports.Items[0].Codec != codec ||
                !ReferenceEquals(reports.Items[0].Failures[0].Error, missing))
                throw new Exception("Lost the startup selection or native error.");
            Submit(player, 1);
            Submit(player, 2);
            if (opened != 0) throw new Exception("Premature fallback.");
            Submit(player, 3);
            if (first is not { Released: true } || opened != 1 || !frames.SequenceEqual([1L, 2, 3]))
                throw new Exception("Lost or duplicated startup frames.");
            if (reports.Items is not [{ Failures.Count: 1 }, { Backend: "test-2", Failures.Count: 2 },
                { Backend: null, Failures: [_, { Backend: "test-1", Error: IOException },
                    { Backend: "test-2", Error: IOException }] }])
                throw new Exception("Missing replay failure, reordered attempts or modified old snapshot.");
            player.Reset();
            if (reports.Items[^1] is not { Backend: "test-1", Failures.Count: 1 })
                throw new Exception("Reset retained stale diagnostics.");
            Submit(player, 4);
            player.Drain();
            player.Drain();
            if (reports.Items[^1] is not { Backend: null, Failures: [_, { Error: InvalidDataException }, _] })
                throw new Exception("Missing drain failure.");
            if (opened != 2 || !frames.SequenceEqual([1L, 2, 3, 4])) throw new Exception("Drain lost startup input.");
        }

        reports.Items.Clear();
        using (var player = New([new Factory(codec, send => new Decoder(send))], Software,
            (_, _, _) => throw new IOException("output"), reports))
        {
            try { Submit(player, 5); throw new Exception("Lost callback exception."); }
            catch (IOException error) when (error.Message == "output") { }
            if (opened != 2 || reports.Items is not [{ Backend: "test-0", Failures.Count: 0 }])
                throw new Exception("Replayed after consumer error.");
        }
        frames.Clear();
        using (var player = New([new Factory(codec, send => new Decoder(send, int.MaxValue))], Software, Receive))
        {
            for (byte i = 1; i <= 17; i++) Submit(player, i);
            if (frames.Count != 17 || opened != 3) throw new Exception("Stalled hardware held too many frames.");
        }
        IVideoDecoder? reset = null;
        using (reset = New([new Factory(codec, send => new Decoder(send, 2))], Software, (_, _, _) => reset!.Reset()))
        {
            Submit(reset, 1);
            Submit(reset, 2);
            if (opened != 4) throw new Exception("Callback reset replayed old input.");
            Submit(reset, 3);
            if (opened != 4) throw new Exception("Previous input survived a callback reset.");
        }
        using (var player = New([new Factory(codec, send => new Decoder(send, 1))], send =>
        {
            if (send != (VideoDecoderOutput)Receive) throw new Exception("Fallback lost the original playback callback.");
            return new Decoder(send);
        }, Receive)) Submit(player, 1);
        using (var player = New([new Factory(codec, send => new Decoder(send, int.MaxValue))], Software, Receive))
        {
            Submit(player, 1);
            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            var drain = player.GetType().GetMethod("Drain", [typeof(CancellationToken)])!;
            try { drain.Invoke(player, [cancelled.Token]); throw new Exception("Ignored cancellation."); }
            catch (TargetInvocationException error) when (error.InnerException is OperationCanceledException) { }
            if (opened != 4) throw new Exception("Cancellation triggered a fallback.");
        }
        if (codec != VideoStreamCodec.H264AnnexB)
        {
            reports.Items.Clear();
            using var hlg = New([new Factory(codec, _ => throw new UnauthorizedAccessException()),
                new Factory(codec, send => new Decoder(send))], Software, Receive, reports, hlg: true);
            Submit(hlg, 2);
            if (reports.Items is not [{ Hlg: true, Backend: "test-1", Failures: [{ Reason: GpuVideoFailure.AccessDenied }] }])
                throw new Exception("HLG startup diagnostics lost.");
        }
        Console.WriteLine($"PASS: automatic {codec} selection, startup replay, drain, bounds, overrides, cancellation and callback reset");
    }
}
