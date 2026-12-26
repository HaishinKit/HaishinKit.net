using System.Buffers.Binary;
using HaishinKit.Codecs;
using HaishinKit.Playback;

static class Mp4ReadCheck
{
    // Both fixtures contain the same two IDRs. Enlarge mdat and put a large
    // unused child before the tracks in moov without allocating the padding.
    public static void Run(string path, bool fragmented)
    {
        const int gap = 33 * 1024 * 1024;
        byte[] data = File.ReadAllBytes(path);
        if (!fragmented) CheckFlatTiming(data.ToArray());
        using var audio = new FileMediaAudioDecoder(new FileMediaAudioBuffer(), () => { });
        using var original = new MemoryStream(data);
        using var reference = new TimestampDecoder();
        new Mp4VideoTrack(original).Decode(reference, audio, default);

        int movie = data.AsSpan().IndexOf("moov"u8) - 4;
        int media = data.AsSpan().LastIndexOf("mdat"u8) - 4;
        int movieSize = BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(movie));
        BinaryPrimitives.WriteInt32BigEndian(data.AsSpan(movie), movieSize + gap);
        using var file = File.Create(path + ".sparse");
        if (fragmented)
        {
            BinaryPrimitives.WriteInt32BigEndian(data.AsSpan(media), data.Length - media + gap);
            file.Write(data.AsSpan(0, movie + 8));
        }
        else
        {
            BinaryPrimitives.WriteInt64BigEndian(data.AsSpan(media + 8), movie - media + gap);
            file.Write(data.AsSpan(0, movie));
            file.Position += gap;
            file.Write(data.AsSpan(movie, 8));
        }
        Span<byte> free = stackalloc byte[8];
        BinaryPrimitives.WriteInt32BigEndian(free, gap);
        "free"u8.CopyTo(free[4..]);
        file.Write(free);
        file.Position += gap - free.Length;
        file.Write(data.AsSpan(movie + 8));
        if (fragmented) file.SetLength(file.Position + gap);
        file.Position = 0;

        using var input = new CountingStream(file, readLimit: 13);
        using var decoder = new VerifyDecoder(reference);
        long before = GC.GetAllocatedBytesForCurrentThread();
        var track = new Mp4VideoTrack(input);
        track.Decode(decoder, audio, default);
        long first = GC.GetAllocatedBytesForCurrentThread() - before;
        decoder.Reset();
        before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 16; i++)
        {
            track.Decode(decoder, audio, default);
            decoder.Reset();
        }
        long loops = GC.GetAllocatedBytesForCurrentThread() - before;
        if (first > 64 * 1024 || loops != 0 || input.BytesRead > 64 * 1024)
            throw new IOException($"Unexpected MP4 allocation or I/O: {first} initial, {loops} loops, {input.BytesRead} bytes read.");
        Console.WriteLine($"PASS: 66 MiB sparse MP4 (fragmented={fragmented}), {first} B index + first pass, {loops} B for 16 repeats, {input.BytesRead} B read with short reads.");
    }

    public static void CheckUnsupportedAudio(byte[] recording)
    {
        // Point every audio chunk at the same payload, larger than the reader's cache page.
        const int size = 8192;
        byte[] data = [.. recording, 0, 0, 0, 0, .. "mdat"u8, .. new byte[size]];
        int config = recording.AsSpan().IndexOf((byte[])[5, 2, 0x11, 0x90]);
        if (config < 0) throw new IOException("Missing AAC configuration.");
        data[config + 2] = 0; // Unsupported audio object type.
        int sizes = recording.AsSpan().LastIndexOf("stsz"u8);
        int chunks = recording.AsSpan().LastIndexOf("stco"u8);
        int count = BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(chunks + 8));
        for (int i = 0; i < count; i++)
        {
            BinaryPrimitives.WriteInt32BigEndian(data.AsSpan(sizes + 16 + 4 * i), size);
            BinaryPrimitives.WriteInt32BigEndian(data.AsSpan(chunks + 12 + 4 * i), recording.Length + 8);
        }
        using var source = new MemoryStream(data);
        using var input = new CountingStream(source);
        var track = new Mp4VideoTrack(input);
        for (int pass = 0; pass < 2; pass++)
        {
            int errors = 0;
            using var audio = new FileMediaAudioDecoder(new FileMediaAudioBuffer(), () =>
            {
                errors++;
                track.SkipRemainingAudio();
            });
            using var video = new TimestampDecoder();
            input.BytesRead = 0;
            track.Decode(video, audio, default);
            if (errors != 1 || input.BytesRead != size || video.Times.Count != 3)
                throw new IOException($"Unsupported audio pass {pass}: {errors} errors, {input.BytesRead} bytes, {video.Times.Count} pictures.");
        }
        Console.WriteLine("PASS: unsupported MP4 audio reads one packet per pass and keeps all pictures.");
    }

    static void CheckFlatTiming(byte[] data)
    {
        // Insert a signed composition-offset table into the trailing movie.
        foreach (string kind in new[] { "moov", "trak", "mdia", "minf", "stbl" })
        {
            var size = data.AsSpan(data.AsSpan().IndexOf(System.Text.Encoding.ASCII.GetBytes(kind)) - 4);
            BinaryPrimitives.WriteInt32BigEndian(size, BinaryPrimitives.ReadInt32BigEndian(size) + 32);
        }
        var ctts = new byte[32];
        BinaryPrimitives.WriteInt32BigEndian(ctts, 32);
        "ctts"u8.CopyTo(ctts.AsSpan(4));
        ctts[8] = 1;
        ctts[15] = 2;
        ctts[19] = ctts[27] = 1;
        BinaryPrimitives.WriteInt32BigEndian(ctts.AsSpan(20), 400000);
        BinaryPrimitives.WriteInt32BigEndian(ctts.AsSpan(28), -400000);
        int stbl = data.AsSpan().IndexOf("stbl"u8) + 4;
        byte[] reordered = [.. data.AsSpan(0, stbl), .. ctts, .. data.AsSpan(stbl)];
        using var source = new MemoryStream(reordered);
        using var decoder = new TimestampDecoder();
        using var audio = new FileMediaAudioDecoder(new FileMediaAudioBuffer(), () => { });
        new Mp4VideoTrack(source).Decode(decoder, audio, default);
        var second = TimeSpan.FromMilliseconds(40);
        if (!decoder.Times.SequenceEqual([second, TimeSpan.Zero]) || !decoder.DecodeTimes.SequenceEqual([TimeSpan.Zero, second]))
            throw new IOException("Lost signed composition offsets or decode timestamps.");

        foreach (var (field, value) in new[] { ("stco", 1), ("stco", -1), ("stsz", 0), ("stsz", 8 * 1024 * 1024 + 1) })
        {
            byte[] invalid = reordered.ToArray();
            int offset = invalid.AsSpan().IndexOf(System.Text.Encoding.ASCII.GetBytes(field)) + (field == "stco" ? 12 : 16);
            BinaryPrimitives.WriteInt32BigEndian(invalid.AsSpan(offset), value);
            using var input = new MemoryStream(invalid);
            try { _ = new Mp4VideoTrack(input); }
            catch (InvalidDataException) { continue; }
            throw new IOException($"Accepted malformed {field}.");
        }
        Console.WriteLine("PASS: MP4 signed composition offsets, DTS and flat sample boundaries.");
    }

    sealed class VerifyDecoder(TimestampDecoder reference) : IVideoDecoder
    {
        int count;
        public void Push(ReadOnlySpan<byte> data, TimeSpan presentationTime, TimeSpan? decodeTime = null)
        {
            if (presentationTime != reference.Times[count] || !data.SequenceEqual(count == 0 ? reference.FirstPicture : reference.LastPicture))
                throw new IOException("Seek or repeat changed MP4 sample data.");
            count++;
        }
        public void Reset()
        {
            if (count != 2) throw new IOException("Lost MP4 samples.");
            count = 0;
        }
        public void Drain() { }
        public void Dispose() { }
    }
}

sealed class CountingStream(Stream source, int readLimit = int.MaxValue) : Stream
{
    public int BytesRead, Reads;
    public long FailAt { get; set; } = -1;
    public override bool CanRead => true;
    public override bool CanSeek => true;
    public override bool CanWrite => false;
    public override long Length => source.Length;
    public override long Position { get => source.Position; set => source.Position = value; }
    public override int Read(Span<byte> buffer)
    {
        if (Position == FailAt) return 0;
        int count = source.Read(buffer[..Math.Min(readLimit, buffer.Length)]);
        BytesRead += count;
        Reads++;
        return count;
    }
    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
    public override long Seek(long offset, SeekOrigin origin) => source.Seek(offset, origin);
    public override void Flush() { }
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
