using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using HaishinKit.Codecs;
using HaishinKit.Codecs.MediaFoundation;
using HaishinKit.Interop.MediaFoundation;
using HaishinKit.Mixer.Graphics;
using HaishinKit.Mixer.Screens;
using HaishinKit.Streaming;

// Drive the real synchronous and asynchronous drain loops without Windows or a GPU.
// The transform supplies delayed samples during Drain.
internal static unsafe class MediaFoundationDrainCheck
{
    const BindingFlags Hidden = BindingFlags.Instance | BindingFlags.NonPublic;
    struct Sample
    {
        public void** Methods;
        public long Pts, Duration;
        public uint Length;
        public fixed byte Data[18];
        public byte* External;
        public int Locks, Unlocks;
    }
    struct Transform
    {
        public void** Methods;
        public Sample* Packets;
        public int Count;
        public int Messages, Polls, Pulls;
        public long WarmBytes;
        public int WarmCollections;
        public bool Fail;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    static int Query(nint self, Guid* id, nint* value)
    {
        *value = 0;
        return unchecked((int)0x80004002); // No IMFShutdown or IMFDXGIBuffer.
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    static uint Release(nint self) => 0;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    static int Message(Transform* self, uint message, nuint parameter)
    {
        if (++self->Messages == 1 && message == 0x10000002) return 0;
        if (self->Messages == 2 && message == 1 && !self->Fail) return 0;
        return unchecked((int)0x80004005);
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    static int OutputInfo(nint self, uint stream, uint* info) { *info = 0x100; return 0; }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    static int OutputType(nint self, uint stream, nint* type) { *type = self; return 0; }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    static int BlobLength(nint self, Guid* key, uint* size) { *size = 0; return 0; }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    static int Pull(Transform* self, uint flags, uint count, nint* output, uint* status)
    {
        int index = self->Pulls++;
        if (index >= self->Count) return unchecked((int)0xC00D6D72); // Need more input.
        if (index == 32)
        {
            self->WarmCollections = GC.CollectionCount(2);
            self->WarmBytes = GC.GetAllocatedBytesForCurrentThread();
        }
        output[1] = (nint)(self->Packets + index); // MFT_OUTPUT_DATA_BUFFER.pSample
        return 0;
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    static int GetEvent(nint self, uint flags, nint* message) { *message = self; return 0; }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    static int EventType(Transform* self, uint* type)
    {
        *type = ++self->Polls == 1 ? 602u : 603u; // Have output, drain complete.
        return 0;
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    static int Status(nint self, int* status) { *status = 0; return 0; }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    static int Time(Sample* self, long* time) { *time = self->Pts; return 0; }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    static int Duration(Sample* self, long* duration)
    {
        if (self->Duration == -1) return unchecked((int)0x80004005); // Duration unavailable.
        *duration = self->Duration;
        return 0;
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    static int BufferByIndex(nint self, uint index, nint* buffer) { *buffer = self; return 0; }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    static int DecodeTime(nint self, Guid* key, ulong* time) { *time = 30; return 0; }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    static int Buffer(nint self, nint* buffer) { *buffer = self; return 0; }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    static int Lock(Sample* self, byte** bytes, uint* capacity, uint* length)
    {
        self->Locks++;
        *bytes = self->External == null ? self->Data : self->External;
        *length = self->Length;
        return 0;
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    static int Unlock(Sample* self) { self->Unlocks++; return 0; }

    public static void Run(bool fullHd = false)
    {
        void** mft = stackalloc void*[36];
        mft[0] = (delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)&Query;
        mft[2] = (delegate* unmanaged[Stdcall]<nint, uint>)&Release;
        mft[3] = (delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)&GetEvent;
        mft[7] = (delegate* unmanaged[Stdcall]<nint, uint, uint*, int>)&OutputInfo;
        mft[14] = (delegate* unmanaged[Stdcall]<nint, Guid*, uint*, int>)&BlobLength;
        mft[18] = (delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)&OutputType;
        mft[23] = (delegate* unmanaged[Stdcall]<Transform*, uint, nuint, int>)&Message;
        mft[25] = (delegate* unmanaged[Stdcall]<Transform*, uint, uint, nint*, uint*, int>)&Pull;
        mft[33] = (delegate* unmanaged[Stdcall]<Transform*, uint*, int>)&EventType;
        mft[35] = (delegate* unmanaged[Stdcall]<nint, int*, int>)&Status;
        void** sample = stackalloc void*[42];
        sample[0] = mft[0];
        sample[2] = mft[2];
        sample[3] = (delegate* unmanaged[Stdcall]<Sample*, byte**, uint*, uint*, int>)&Lock;
        sample[4] = (delegate* unmanaged[Stdcall]<Sample*, int>)&Unlock;
        sample[8] = (delegate* unmanaged[Stdcall]<nint, Guid*, ulong*, int>)&DecodeTime;
        sample[35] = (delegate* unmanaged[Stdcall]<Sample*, long*, int>)&Time;
        sample[37] = (delegate* unmanaged[Stdcall]<Sample*, long*, int>)&Duration;
        sample[40] = (delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)&BufferByIndex;
        sample[41] = (delegate* unmanaged[Stdcall]<nint, nint*, int>)&Buffer;

        foreach (var codec in new[] { VideoStreamCodec.H264AnnexB, VideoStreamCodec.HevcAnnexB, VideoStreamCodec.Av1 })
        foreach (bool dxgiOutput in new[] { false, true })
        {
            if (!dxgiOutput && codec == VideoStreamCodec.Av1) continue;
            CheckDecoder(mft, sample, codec, dxgiOutput, hlg: false);
            if (codec != VideoStreamCodec.H264AnnexB)
                CheckDecoder(mft, sample, codec, dxgiOutput, hlg: true);
        }
        foreach (bool dxgiOutput in new[] { false, true })
        foreach (bool hlg in new[] { false, true })
            CheckReuse(mft, sample, dxgiOutput, hlg, fullHd);
        CheckFallback(mft);

        var dxgi = typeof(MediaFoundationDxgiVideoCodec);
        var sync = dxgi.Assembly.GetType("HaishinKit.Codecs.MediaFoundation.MediaFoundationVideoCodec", true)!;
        foreach (var type in new[] { sync, dxgi })
        foreach (bool fail in new[] { false, true })
        {
            var packet = new Sample { Methods = sample, Pts = 42, Length = 1 };
            packet.Data[0] = 0x65;
            var native = new Transform { Methods = mft, Packets = &packet, Count = 1, Fail = fail };
            using var encoder = (IVideoEncoder)RuntimeHelpers.GetUninitializedObject(type);
            var transform = (type == sync ? type.BaseType! : type).GetField("transform", Hidden)!;
            var reference = Activator.CreateInstance(transform.FieldType, [(nint)(&native)]);
            transform.SetValue(encoder, reference);
            if (type == dxgi) dxgi.GetField("events", Hidden)!.SetValue(encoder, reference);

            if (fail)
                Reject<COMException>(() => encoder.Drain());
            else if (encoder.Drain() is not [{ Timestamp: 42, DecodeTimestamp: 30, Data: [0x65] }])
                throw new IOException("Missing delayed Media Foundation packet or timestamp.");
            if (encoder.Drain().Count != 0 || native.Messages != 2 ||
                native.Polls != (fail || type == sync ? 0 : 2) || native.Pulls != (fail ? 0 : type == sync ? 2 : 1))
                throw new IOException("Repeated Media Foundation drain or missing output.");
            if (!fail) _ = encoder.ReadSequenceHeader(); // Some muxers need this after the last packet.
            Reject<InvalidOperationException>(() => encoder.Encode(new byte[6], 0, 1));
            Reject<InvalidOperationException>(encoder.RequestKeyFrame);
            Reject<InvalidOperationException>(() => encoder.SetTargetBitrate(300000));
            encoder.Dispose();
            Reject<ObjectDisposedException>(() => encoder.ReadSequenceHeader());
            Reject<ObjectDisposedException>(() => encoder.Drain());
            Reject<ObjectDisposedException>(() => encoder.Encode(new byte[6], 0, 1));
            Reject<ObjectDisposedException>(encoder.RequestKeyFrame);
            Reject<ObjectDisposedException>(() => encoder.SetTargetBitrate(300000));
        }
        Console.WriteLine("PASS: synchronous and asynchronous MFT delayed packet, repeated drain, failure, input guards and disposal.");
    }

    // Bypass COM startup but exercise the real host and DXGI adapters.
    static IVideoDecoder Wrap(object core, bool dxgi, bool avc)
    {
        var type = dxgi ? typeof(MediaFoundationDxgiDecoder) : typeof(VideoCodec).Assembly.GetType(
            "HaishinKit.Codecs.MediaFoundation.MediaFoundationVideoDecoderFactory+Decoder", true)!;
        var decoder = (IVideoDecoder)RuntimeHelpers.GetUninitializedObject(type);
        type.GetField("decoder", Hidden)!.SetValue(decoder, core);
        type.GetField("runtime", Hidden)!.SetValue(decoder, RuntimeHelpers.GetUninitializedObject(typeof(MediaFoundationRuntime)));
        if (dxgi) type.GetField("requireIdr", Hidden)!.SetValue(decoder, avc);
        else type.GetField("<hevc>P", Hidden)!.SetValue(decoder, !avc);
        return decoder;
    }

    static object CreateCore(VideoStreamCodec codec, bool dxgi, bool hlg, VideoDecoderOutput receive,
        int width, int height, int stride)
    {
        bool av1 = codec == VideoStreamCodec.Av1;
        string name = hlg ? "HlgP010Decoder" : "H264PlaybackDecoder";
        var type = typeof(VideoCodec).Assembly.GetType("HaishinKit.Codecs.MediaFoundation." + name, true)!;
        // QueryInterface rejects texture export, so DXGI reads the same sample
        // back to the host without using this device or calling D3D11.
        var device = dxgi ? RuntimeHelpers.GetUninitializedObject(typeof(DxgiVideoDevice)) : null;
        var core = hlg ? RuntimeHelpers.GetUninitializedObject(type) : Activator.CreateInstance(type,
            [null, false, codec == VideoStreamCodec.HevcAnnexB, receive, device, null, av1, false])!;
        void Set(string field, object value) => type.GetField(field, Hidden)!.SetValue(core, value);
        Set("width", width);
        Set("height", height);
        Set("stride", stride);
        if (hlg)
        {
            var host = Nullable.GetUnderlyingType(type.GetField("host", Hidden)!.FieldType)!;
            Set("host", Activator.CreateInstance(host, Hidden, null, [receive], null)!);
            Set("av1", av1);
            if (device != null) Set("device", device);
        }
        return core;
    }

    sealed class Clock : TimeProvider
    {
        public long Ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Ticks;
    }

    static void CheckReuse(void** mft, void** sample, bool dxgi, bool hlg, bool fullHd)
    {
        const int count = 32 + 60;
        int width = fullHd ? 1920 : 128, height = fullHd ? 1080 : 72;
        int stride = (fullHd ? 2048 : 192) * (hlg ? 2 : 1);
        var sink = typeof(VideoCodec).Assembly.GetType("HaishinKit.Playback.DecodedMediaPlayback", true)!;
        var clock = new Clock();
        var playback = Activator.CreateInstance(sink, [48000, 2, clock])!;
        sink.GetProperty("AllowVideoOnly", Hidden)!.SetValue(playback, true);
        var queue = sink.GetMethod(hlg ? "QueueHlgVideo" : "QueueVideo", Hidden)!.CreateDelegate<VideoDecoderOutput>(playback);
        var core = CreateCore(VideoStreamCodec.HevcAnnexB, dxgi, hlg, queue, width, height, stride);
        var video = core.GetType().GetField("video", Hidden)!;
        if (hlg) core.GetType().GetField("colorChecked", Hidden)!.SetValue(core, true);
        var source = new byte[stride * height * 3 / 2];
        for (int y = 0; y < height * 3 / 2; y++)
            source.AsSpan(y * stride, width * (hlg ? 2 : 1)).Fill((byte)(1 + y % 251));
        Sample* pictures = stackalloc Sample[count];
        fixed (byte* data = source)
        {
            for (int i = 0; i < count; i++)
                pictures[i] = new() { Methods = sample, External = data, Length = (uint)source.Length, Pts = i * 400_000L };
            var native = new Transform { Methods = mft, Packets = pictures, Count = count };
            using var decoder = hlg ? (IVideoDecoder)core : Wrap(core, dxgi, false);
            video.SetValue(core, Activator.CreateInstance(video.FieldType, [(nint)(&native)]));
            decoder.Drain();
            long allocated = GC.GetAllocatedBytesForCurrentThread() - native.WarmBytes;
            int gen2 = GC.CollectionCount(2) - native.WarmCollections;
            if (native.Pulls != count + 1 || allocated > 60 * 4096)
                throw new IOException($"Unexpected padded host allocation or count: {allocated} B, {native.Pulls} pulls.");
            for (int i = 0; i < count; i++)
                if (pictures[i].Locks != 1 || pictures[i].Unlocks != 1)
                    throw new IOException("Unbalanced sample lock or repeated read.");
            Array.Clear(source);
            clock.Ticks = TimeSpan.FromMilliseconds(300).Ticks;
            var read = sink.GetMethod("ReadVideo")!.CreateDelegate<Func<ScreenFrame?>>(playback);
            var frame = read() ?? throw new IOException("Missing host picture.");
            int row = width * (hlg ? 2 : 1);
            if (frame.Pixels.Length != row * height * 3 / 2 || frame.Pixels.Span[0] != 1 ||
                frame.Pixels.Span[row] != 2 || frame.Pixels.Span[^1] != 1 + (height * 3 / 2 - 1) % 251)
                throw new IOException("Corrupt padded host output or borrowed MFT storage.");
            Console.WriteLine($"PASS MF {width}x{height} {(hlg ? "P010" : "NV12")} stride={stride} DXGI={dxgi} " +
                $"60 pictures after warmup: {allocated} B, Gen2={gen2}.");
        }
    }

    static void CheckDecoder(void** mft, void** sample, VideoStreamCodec codec, bool dxgi, bool hlg)
    {
        bool avc = codec == VideoStreamCodec.H264AnnexB;
        var frames = new List<(long Pts, long Duration)>();
        var retained = new HashSet<ReadOnlyMemory<byte>>();
        Sample* pictures = stackalloc Sample[5];
        IVideoDecoder? active = null;
        void Push() => active!.Push([0, 0, 1, 0x41, 0x80], TimeSpan.Zero);
        VideoDecoderOutput receive = (frame, pts, duration) =>
        {
            ref var picture = ref pictures[frames.Count % 5];
            if (picture.Locks == 0 || picture.Locks != picture.Unlocks || !retained.Add(frame.Pixels))
                throw new IOException("Called a public output with a locked sample or shared pixels.");
            frames.Add((pts.Ticks, duration.Ticks));
            if (frames.Count == 4)
            {
                active!.Drain();
                Reject<InvalidOperationException>(Push);
                active.Reset();
            }
            if (frames.Count == 6) active!.Dispose();
        };
        Transform native;
        var core = CreateCore(codec, dxgi, hlg, receive, 2, 2, hlg ? 6 : 4);
        var type = core.GetType();
        using var decoder = active = hlg ? (IVideoDecoder)core : Wrap(core, dxgi, avc);
        var video = type.GetField("video", Hidden)!;
        void Set(string field, object value) => type.GetField(field, Hidden)!.SetValue(core, value);
        // No transform yet, including while waiting for an H.264 IDR after Reset.
        decoder.Drain();
        decoder.Drain();
        Reject<InvalidOperationException>(Push);
        decoder.Reset();
        if (avc)
        {
            Push();
            if (video.GetValue(core) != null) throw new IOException("Reopened the MFT for a dependent picture.");
            decoder.Drain();
            Reject<InvalidOperationException>(Push);
            decoder.Reset();
        }
        long[] times = [0, 400_000, 1_066_666, 1_233_333, 1_633_333];
        long[] durations = [0, 416_667, -1, 0, 0];
        for (int i = 0; i < times.Length; i++)
            pictures[i] = new() { Methods = sample, Length = hlg ? 18u : 12u, Pts = times[i], Duration = durations[i] };

        // Reset inside the callback must stop the old output loop. Resume with
        // a fresh transform and the next picture to check for stale history.
        foreach (int first in new[] { 0, 4 })
        {
            native = new Transform { Methods = mft, Packets = pictures + first, Count = times.Length - first };
            if (hlg) Set("colorChecked", true);
            video.SetValue(core, Activator.CreateInstance(video.FieldType, [(nint)(&native)]));
            decoder.Drain();
            if (first != 0) decoder.Drain();
            if (native.Messages != 2 || native.Pulls != (first == 0 ? 4 : 2))
                throw new IOException($"Incorrect {type.Name} drain or callback reset.");
        }
        if (!frames.SequenceEqual([(0L, 333_333L), (400_000L, dxgi ? 416_667L : 400_000L),
            (1_066_666L, 666_666L), (1_233_333L, 166_667L), (1_633_333L, 333_333L)]))
            throw new IOException($"Incorrect {type.Name} frame durations: {string.Join(", ", frames)}.");
        Reject<InvalidOperationException>(Push);

        decoder.Reset();
        native = new Transform { Methods = mft, Fail = true };
        video.SetValue(core, Activator.CreateInstance(video.FieldType, [(nint)(&native)]));
        Reject<COMException>(decoder.Drain);
        decoder.Drain();
        Reject<InvalidOperationException>(Push);
        if (native.Messages != 2 || native.Pulls != 0) throw new IOException("Retried a failed MFT drain.");

        decoder.Reset();
        var truncated = new Sample { Methods = sample, Length = 1 };
        native = new Transform { Methods = mft, Packets = &truncated, Count = 1 };
        if (hlg) Set("colorChecked", true);
        video.SetValue(core, Activator.CreateInstance(video.FieldType, [(nint)(&native)]));
        Reject<InvalidDataException>(decoder.Drain);
        if (truncated.Locks != 1 || truncated.Unlocks != 1 || frames.Count != 5)
            throw new IOException("Truncated host sample leaked a lock or reached the callback.");

        decoder.Reset();
        native = new Transform { Methods = mft, Packets = pictures, Count = 2 };
        if (hlg) Set("colorChecked", true);
        video.SetValue(core, Activator.CreateInstance(video.FieldType, [(nint)(&native)]));
        decoder.Drain();
        if (native.Messages != 2 || native.Pulls != 1 || frames.Count != 6)
            throw new IOException("Continued to read after callback disposal.");
        Reject<ObjectDisposedException>(Push);
        Reject<ObjectDisposedException>(decoder.Reset);
        Reject<ObjectDisposedException>(decoder.Drain);
        decoder.Dispose();
        Console.WriteLine($"PASS {codec} delayed output, timing, drain failure, callback reset and disposal (DXGI={dxgi}, HLG={hlg}).");
    }

    static void CheckFallback(void** mft)
    {
        var type = typeof(VideoCodec).Assembly.GetType("HaishinKit.Codecs.MediaFoundation.HlgP010Decoder", true)!;
        using var decoder = (IVideoDecoder)RuntimeHelpers.GetUninitializedObject(type);
        var fallback = type.GetField("fallback", Hidden)!;
        var first = new Fallback();
        fallback.SetValue(decoder, first);
        decoder.Drain();
        decoder.Drain();
        Reject<InvalidOperationException>(() => decoder.Push([1], TimeSpan.Zero));
        decoder.Reset();
        if (first.Drains != 1 || first.Disposals != 1) throw new IOException("Incorrect HLG fallback lifecycle.");

        // A callback can Reset and open a new MFT before the fallback drain returns.
        var native = new Transform { Methods = mft };
        var video = type.GetField("video", Hidden)!;
        var next = Activator.CreateInstance(video.FieldType, [(nint)(&native)]);
        var second = new Fallback { OnDrain = () => { decoder.Reset(); video.SetValue(decoder, next); } };
        fallback.SetValue(decoder, second);
        decoder.Drain();
        if (native.Messages != 0 || second.Drains != 1 || second.Disposals != 1)
            throw new IOException("HLG fallback drain escaped into the new stream.");
        decoder.Drain();
        if (native.Messages != 2) throw new IOException("Lost the new HLG stream after callback reset.");
        Console.WriteLine("PASS: HLG fallback drain and MFT replacement inside the callback.");
    }

    sealed class Fallback : IVideoDecoder
    {
        internal int Drains, Disposals;
        internal Action? OnDrain;
        public void Drain() { Drains++; OnDrain?.Invoke(); }
        public void Dispose() => Disposals++;
        public void Push(ReadOnlySpan<byte> data, TimeSpan pts, TimeSpan? dts = null) => throw new IOException();
        public void Reset() => throw new IOException();
    }

    static void Reject<T>(Action call) where T : Exception
    {
        try { call(); }
        catch (T error) when (error.GetType() == typeof(T)) { return; }
        throw new IOException($"Expected {typeof(T).Name}.");
    }
}
