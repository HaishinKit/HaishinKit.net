using System.Reflection;
using System.Runtime.CompilerServices;
using HaishinKit.Codecs;
using HaishinKit.Streaming;
using HaishinKit.Streaming.Rtmp;
using HaishinKit.Mixer.Graphics;

// Exercise the default Windows RTMP HLG path without loading Media Foundation.
internal static class HlgDrainCheck
{
    const BindingFlags Hidden = BindingFlags.Instance | BindingFlags.NonPublic;

    public static void Run()
    {
        var type = typeof(RtmpInput).Assembly.GetType("HaishinKit.Streaming.Rtmp.RtmpMediaDecoder", true)!;
        foreach (bool sequenceEnd in new[] { false, true })
        {
            using var receiver = CreateReceiver(type);
            var decoder = type.GetField("video", Hidden)!;
            var decode = type.GetMethod("Decode", Hidden)!.CreateDelegate<Action<byte, uint, Span<byte>>>(receiver);
            var drain = type.GetMethod("Drain", Hidden)!.CreateDelegate<Action<CancellationToken>>(receiver);

            var first = new Delayed();
            decode(9, 1000, SequenceStart(1, 4));
            decoder.SetValue(receiver, first);
            decode(9, 1000, [0x93, .. "hvc1"u8, 0, 0, 0, 3, 0x26, 1, 0x80]);
            decode(9, 1010, SequenceStart(1, 4));
            decode(9, 1010, [0x90, .. "hvc1"u8]);
            var invalid = SequenceStart(2, 2);
            invalid[5 + 17] = 0; // 8-bit luma
            try { decode(9, 1010, invalid); throw new IOException("Accepted an 8-bit HEVC update."); }
            catch (NotSupportedException) { }
            try { decode(9, 1010, SequenceStart(2, 2)[..^1]); throw new IOException("Accepted a partial SPS."); }
            catch (InvalidDataException) { }
            try { decode(9, 1010, [0x90, .. "av01"u8, 0x81, 0, 0, 0]); throw new IOException("Accepted a codec switch."); }
            catch (NotSupportedException) { }
            decode(9, 1040, [0xa3, .. "hvc1"u8, 0, 0, 0, 3, 0x02, 1, 0x80]);
            if (first.Pushes != 2 || first.Drains != 0 || first.Disposed)
                throw new InvalidDataException("An empty, repeated or rejected header reset the active decoder.");

            // No SequenceEnd. Replace both the SPS and NAL length size.
            decode(9, 1080, SequenceStart(2, 2));
            decode(9, 1080, [0xa3, .. "hvc1"u8, 0, 3, 0x02, 1, 0x80]);
            if (first.Drains != 0 || first.Disposed || first.Pushes != 2)
                throw new InvalidDataException("Replaced the decoder before the keyframe.");
            var next = new Delayed();
            type.GetField("<videoCodecs>P", Hidden)!.SetValue(receiver,
                new VideoCodecRegistry { HlgDecoder = new Replacement(next) });
            decode(9, 1120, [0x91, .. "hvc1"u8, 0xff, 0xff, 0xec, 0, 3, 0x26, 1, 0x80]);
            if (first.Drains != 1 || !first.Disposed || decoder.GetValue(receiver) != next)
                throw new InvalidDataException("The outgoing decoder was not drained and released once.");
            if (next.Pushes != 1 || !next.LastData.SequenceEqual(new byte[] { 0, 0, 0, 1, 0x42, 1, 2, 0, 0, 0, 1, 0x26, 1, 0x80 }) ||
                next.Dts != TimeSpan.FromMilliseconds(120) || next.Pts != TimeSpan.FromMilliseconds(100))
                throw new InvalidDataException("Expected the next keyframe with the new SPS and continuous DTS/PTS.");
            try { drain(new CancellationToken(true)); throw new InvalidDataException("Drain ignored cancellation."); }
            catch (OperationCanceledException) { }
            if (next.Drains != 0) throw new InvalidDataException("Canceled input emitted a late frame.");
            if (sequenceEnd) decode(9, 1150, [0x92, .. "hvc1"u8]);
            // RtmpInput calls Drain at EOF, closeStream and Play.Stop.
            drain(CancellationToken.None);
            if (next.Drains != 1 || next.Disposed != sequenceEnd)
                throw new InvalidDataException("Missing or duplicate final Windows HEVC HLG frame.");
        }
        CheckRegisteredDrain(type, replace: false);
        CheckRegisteredDrain(type, replace: true);
        Console.WriteLine("PASS: Windows HEVC HLG sequence replacement, keyframe, timestamps and final drain.");
    }

    static IDisposable CreateReceiver(Type type)
    {
        // Bypass audio initialization, but let Decode parse complete Enhanced RTMP tags.
        var receiver = (IDisposable)RuntimeHelpers.GetUninitializedObject(type);
        var playback = type.GetField("<playback>P", Hidden)!;
        playback.SetValue(receiver, Activator.CreateInstance(playback.FieldType, [48000, 2, TimeProvider.System]));
        type.GetField("<hlg>P", Hidden)!.SetValue(receiver, true);
        return receiver;
    }

    static byte[] SequenceStart(byte marker, int lengthSize)
    {
        var config = new byte[23];
        config[0] = config[16] = config[22] = 1;
        config[1] = config[17] = config[18] = 2;
        config[21] = (byte)(lengthSize - 1);
        return [0x90, .. "hvc1"u8, .. config, 0xa1, 0, 1, 0, 3, 0x42, 1, marker];
    }

    static void CheckRegisteredDrain(Type type, bool replace)
    {
        using var receiver = CreateReceiver(type);
        var decode = type.GetMethod("Decode", Hidden)!.CreateDelegate<Action<byte, uint, Span<byte>>>(receiver);
        decode(9, 1000, SequenceStart(1, 4));
        // DispatchProxy cannot forward a ReadOnlySpan. Prime the picture DTS before injecting the adapter.
        var decoder = type.GetField("video", Hidden)!;
        var first = new Delayed();
        decoder.SetValue(receiver, first);
        decode(9, 1000, [0x93, .. "hvc1"u8, 0, 0, 0, 3, 0x26, 1, 0x80]);
        var contract = typeof(IVideoDecoder).Assembly.GetType("HaishinKit.Codecs.ICancellableVideoDecoder", true)!;
        var pending = (PendingDrain)DispatchProxy.Create(contract, typeof(PendingDrain));
        using var stop = new CancellationTokenSource();
        pending.Stop = stop;
        type.GetProperty("Cancellation", Hidden)!.SetValue(receiver, stop.Token);
        Func<GpuVideoDecoderOutput, VideoDecoderOutput, (IVideoDecoder, int)> open =
            (_, _) => ((IVideoDecoder)pending, 1);
        VideoDecoderOutput discard = (_, _, _) => { };
        var adapter = (IVideoDecoder)typeof(GpuPlaybackDecoderFactory)
            .GetMethod("CreatePlayback", BindingFlags.NonPublic | BindingFlags.Static)!
            .Invoke(null, [discard, open, 1, false])!;
        decoder.SetValue(receiver, adapter);
        first.Dispose();
        var drain = type.GetMethod("Drain", Hidden)!.CreateDelegate<Action<CancellationToken>>(receiver);
        try
        {
            if (replace)
            {
                decode(9, 1100, SequenceStart(2, 2));
                decode(9, 1100, [0x93, .. "hvc1"u8, 0, 3, 0x26, 1, 0x80]);
            }
            else drain(stop.Token);
            throw new InvalidDataException("Lost cancellation during GPU decoder drain.");
        }
        catch (OperationCanceledException error) when (error.CancellationToken == stop.Token) { }
        if (pending.Disposed != replace) throw new InvalidDataException("Incorrect GPU decoder ownership after cancellation.");
        Console.WriteLine($"PASS: cancellation during registered RTMP GPU decoder drain (replace={replace})");
    }

    public class PendingDrain : DispatchProxy
    {
        public CancellationTokenSource Stop = null!;
        public bool Disposed;
        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (method?.Name == "Dispose")
            {
                ObjectDisposedException.ThrowIf(Disposed, this);
                Disposed = true;
            }
            if (method?.Name == "Drain" && args is [CancellationToken token])
            {
                Stop.Cancel();
                token.ThrowIfCancellationRequested();
            }
            return null;
        }
    }

    sealed class Replacement(IVideoDecoder decoder) : IVideoDecoderFactory
    {
        public string Identifier => "replacement";
        public IReadOnlyCollection<VideoStreamCodec> Codecs => [VideoStreamCodec.HevcAnnexB];
        public bool IsAvailable(VideoStreamCodec codec) => codec == VideoStreamCodec.HevcAnnexB;
        public IVideoDecoder Create(VideoStreamCodec codec, VideoDecoderOutput output) => decoder;
    }

    sealed class Delayed : IVideoDecoder
    {
        public int Drains, Pushes;
        public bool Disposed;
        public byte[] LastData = [];
        public TimeSpan? Pts, Dts;
        public void Drain() { ObjectDisposedException.ThrowIf(Disposed, this); Drains++; }
        public void Push(ReadOnlySpan<byte> data, TimeSpan pts, TimeSpan? dts = null)
        {
            ObjectDisposedException.ThrowIf(Disposed, this);
            Pushes++;
            LastData = data.ToArray();
            Pts = pts;
            Dts = dts;
        }
        public void Reset() => throw new NotSupportedException();
        public void Dispose()
        {
            ObjectDisposedException.ThrowIf(Disposed, this);
            Disposed = true;
        }
    }
}
