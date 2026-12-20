using System.Reflection;
using HaishinKit.Codecs;
using HaishinKit.Streaming;

internal sealed class AutomaticDecoderCheck(VideoStreamCodec codec)
{
    IVideoDecoder New(IVideoDecoderFactory[] candidates, Func<VideoDecoderOutput, IVideoDecoder> software,
        VideoDecoderOutput output) =>
        (IVideoDecoder)Activator.CreateInstance(typeof(VideoCodecRegistry).Assembly.GetType("HaishinKit.Codecs.AutomaticVideoDecoder")!,
            BindingFlags.Instance | BindingFlags.NonPublic, null, [codec, candidates, software, output], null)!;

    sealed class Factory(VideoStreamCodec expected, Func<VideoDecoderOutput, IVideoDecoder> create) : IVideoDecoderFactory
    {
        public string Identifier => "test-decoder";
        public IReadOnlyCollection<VideoStreamCodec> Codecs => [expected];
        public bool IsAvailable(VideoStreamCodec codec) => codec == expected;
        public IVideoDecoder Create(VideoStreamCodec codec, VideoDecoderOutput output) =>
            codec == expected ? create(output) : throw new Exception("Wrong codec passed to hardware.");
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
        byte[] headers = [0, 0, 0, 1, 0x67, 11, 0, 0, 1, 0x68, 12];
        byte[] idr = [0, 0, 1, 0x65, 13];
        byte[] first = [.. headers, .. idr];
        var packets = new List<byte[]>();
        using var player = New([new Factory(codec, send => new Decoder(send, 1))],
            _ => new Capture(packets), (_, _, _) => { });
        player.Push(first, TimeSpan.Zero);
        player.Reset();
        player.Push([0, 0, 1, 0x41, 14], TimeSpan.FromTicks(1));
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
        Console.WriteLine("PASS automatic AVC reset recovers on IDR with retained or replaced parameter sets");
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

    void Check()
    {
        if (codec == VideoStreamCodec.H264AnnexB) CheckAvcReset();
        var registry = new VideoCodecRegistry { SdrMaximumRetainedBytes = 1024 };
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
        using (var player = New([new Factory(codec, _ => throw new DllNotFoundException()),
            new Factory(codec, send => first = new Decoder(send, 3)), new Factory(codec, send => new Decoder(send, 1))],
            Software, Receive))
        {
            Submit(player, 1);
            Submit(player, 2);
            if (opened != 0) throw new Exception("Premature fallback.");
            Submit(player, 3);
            if (first is not { Released: true } || opened != 1 || !frames.SequenceEqual([1L, 2, 3]))
                throw new Exception("Lost or duplicated startup frames.");
            player.Reset();
            Submit(player, 4);
            player.Drain();
            player.Drain();
            if (opened != 2 || !frames.SequenceEqual([1L, 2, 3, 4])) throw new Exception("Drain lost startup input.");
        }

        using (var player = New([new Factory(codec, send => new Decoder(send))], Software, (_, _, _) => throw new IOException("output")))
        {
            try { Submit(player, 5); throw new Exception("Lost callback exception."); }
            catch (IOException error) when (error.Message == "output") { }
            if (opened != 2) throw new Exception("Replayed after consumer error.");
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
        Console.WriteLine($"PASS: automatic {codec} selection, startup replay, drain, bounds, overrides, cancellation and callback reset");
    }
}
