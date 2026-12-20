using System.Reflection;
using System.Runtime.CompilerServices;
using HaishinKit.Codecs;
using HaishinKit.Streaming.Rtmp;
using HaishinKit.Mixer.Graphics;

// Exercise the Windows RTMP termination paths without loading Media Foundation.
internal static class HlgDrainCheck
{
    public static void Run()
    {
        var type = typeof(RtmpInput).Assembly.GetType("HaishinKit.Streaming.Rtmp.RtmpMediaDecoder", true)!;
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        foreach (bool sequenceEnd in new[] { false, true })
        {
            // Bypass the audio runtime. Neither termination path needs a transport or audio.
            var receiver = RuntimeHelpers.GetUninitializedObject(type);
            var delayed = new Delayed();
            type.GetField("hlgDecoder", flags)!.SetValue(receiver, delayed);
            var drain = type.GetMethod("Drain", flags)!.CreateDelegate<Action<CancellationToken>>(receiver);
            try { drain(new CancellationToken(true)); throw new InvalidDataException("Drain ignored cancellation."); }
            catch (OperationCanceledException) { }
            if (delayed.Drains != 0) throw new InvalidDataException("Canceled input emitted a late frame.");
            if (sequenceEnd)
            {
                var decode = type.GetMethod("DecodeHlgVideo", flags)!;
                typeof(HlgDrainCheck).GetMethod(nameof(PushSequenceEnd), BindingFlags.Static | BindingFlags.NonPublic)!
                    .MakeGenericMethod(decode.GetParameters()[1].ParameterType)
                    .Invoke(null, [receiver, decode]);
            }
            // RtmpInput calls Drain at EOF, closeStream and Play.Stop.
            drain(CancellationToken.None);
            if (delayed.Drains != 1 || delayed.Disposed != sequenceEnd)
                throw new InvalidDataException("Missing or duplicate final Windows HEVC HLG frame.");
        }
        CheckRegisteredDrain(type);
        Console.WriteLine("PASS: Windows HLG drains once with or without SequenceEnd, and skips canceled input.");
    }

    // MediaStamp is private and SequenceEnd ignores its value. A typed delegate
    // lets us pass the span without boxing it for reflection.
    static void PushSequenceEnd<TStamp>(object receiver, MethodInfo decode) where TStamp : struct
    {
        var push = decode.CreateDelegate<Action<ReadOnlySpan<byte>, TStamp>>(receiver);
        push([0x92, .. "hvc1"u8], default);
    }

    static void CheckRegisteredDrain(Type receiverType)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var receiver = RuntimeHelpers.GetUninitializedObject(receiverType);
        var field = receiverType.GetField("enhancedVideo", flags)!;
        var contract = typeof(IVideoDecoder).Assembly.GetType("HaishinKit.Codecs.ICancellableVideoDecoder", true)!;
        var pending = (PendingDrain)DispatchProxy.Create(contract, typeof(PendingDrain));
        using var stop = new CancellationTokenSource();
        pending.Stop = stop;
        Func<GpuVideoDecoderOutput, VideoDecoderOutput, (IVideoDecoder, int)> open =
            (_, _) => ((IVideoDecoder)pending, 1);
        VideoDecoderOutput discard = (_, _, _) => { };
        using var adapter = (IVideoDecoder)typeof(GpuPlaybackDecoderFactory)
            .GetMethod("CreatePlayback", BindingFlags.NonPublic | BindingFlags.Static)!
            .Invoke(null, [discard, open, 1])!;
        field.SetValue(receiver, adapter);
        var drain = receiverType.GetMethod("Drain", flags)!.CreateDelegate<Action<CancellationToken>>(receiver);
        try { drain(stop.Token); throw new InvalidDataException("Lost cancellation during GPU decoder drain."); }
        catch (OperationCanceledException error) when (error.CancellationToken == stop.Token) { }
        Console.WriteLine("PASS: cancellation during registered RTMP GPU decoder drain");
    }

    public class PendingDrain : DispatchProxy
    {
        public CancellationTokenSource Stop = null!;
        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (method?.Name == "Drain" && args is [CancellationToken token])
            {
                Stop.Cancel();
                token.ThrowIfCancellationRequested();
            }
            return null;
        }
    }

    sealed class Delayed : IVideoDecoder
    {
        public int Drains;
        public bool Disposed;
        public void Drain() { ObjectDisposedException.ThrowIf(Disposed, this); Drains++; }
        public void Push(ReadOnlySpan<byte> data, TimeSpan pts, TimeSpan? dts = null) => throw new NotSupportedException();
        public void Reset() => throw new NotSupportedException();
        public void Dispose() => Disposed = true;
    }
}
