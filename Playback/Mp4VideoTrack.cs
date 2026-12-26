using System.Buffers.Binary;
using System.Numerics;
using HaishinKit.Codecs;

namespace HaishinKit.Playback;

// Read inline AVC and AAC samples from standard MP4 sample tables
// or the one-sample fragments emitted by the Studio recorder.
sealed class Mp4VideoTrack
{
    const int MaxAccessUnitBytes = 8 * 1024 * 1024;
    const int MaxVideoSamples = 108000;
    // AAC-LC at 48 kHz needs 168,750 packets per hour, independent of video fps.
    const int MaxAudioSamples = 180000;
    readonly Reader reader;
    readonly MemoryStream packet = new();
    readonly byte[] headers;
    readonly int lengthSize;
    readonly int scale;
    readonly List<Sample> samples = [];
    readonly List<Sample> sound = [];
    readonly byte[] audioConfig = [];
    readonly int audioScale;
    int nextAudio;
    public bool AudioUnavailable { get; private set; }

    readonly record struct Sample(int Offset, int Size, long Dts, long Pts)
    {
        public void Validate(Box media)
        {
            if (Offset < media.Start || Size is <= 0 or > MaxAccessUnitBytes || Offset > media.End - Size)
                throw new InvalidDataException("Invalid MP4 sample range.");
        }
    }

    // The worker owns the stream for all passes. Small windows cover the interleaved
    // table cursors and audio lead without a seek for each field or tiny fragment.
    // A returned span is borrowed only until the next read.
    sealed class Reader(Stream input, CancellationToken token)
    {
        const int Window = 4096;
        readonly byte[] cache = new byte[8 * Window];
        readonly int[] starts = [-1, -1, -1, -1, -1, -1, -1, -1];
        int next;
        byte[] scratch = [];
        public readonly int Length = checked((int)input.Length);

        public ReadOnlySpan<byte> Read(int offset, int size)
        {
            if (offset < 0 || size is < 0 or > MaxAccessUnitBytes || offset > Length - size)
                throw new InvalidDataException();
            int local = offset % Window;
            if (size <= Window - local) return Page(offset - local).Slice(local, size);
            if (scratch.Length < size) scratch = new byte[BitOperations.RoundUpToPowerOf2((uint)size)];
            var result = scratch.AsSpan(0, size);
            if (size > Window)
                ReadAt(offset, result);
            else
            {
                // Keep pages aligned so overlapping audio and video reads do not
                // reload the same bytes at each sample crossing a page boundary.
                int first = Window - local;
                Page(offset - local)[local..].CopyTo(result);
                Page(offset + first)[..(size - first)].CopyTo(result[first..]);
            }
            return result;
        }

        ReadOnlySpan<byte> Page(int offset)
        {
            for (int i = 0; i < starts.Length; i++)
                if (starts[i] == offset) return cache.AsSpan(i * Window, Window);
            int slot = next;
            next = (next + 1) % starts.Length;
            var window = cache.AsSpan(slot * Window, Math.Min(Window, Length - offset));
            starts[slot] = -1;
            ReadAt(offset, window);
            starts[slot] = offset;
            return window;
        }

        void ReadAt(int offset, Span<byte> destination)
        {
            token.ThrowIfCancellationRequested();
            if (input.Position != offset) input.Position = offset;
            input.ReadExactly(destination);
        }
    }

    // Use absolute bounds even for nested boxes. A trun data offset is relative
    // to the start of the moof header, including when that header is extended.
    readonly record struct Box(Reader Source, int Offset, int Start, int End)
    {
        public int Length => End - Start;
        public ReadOnlySpan<byte> Read(int offset, int size)
        {
            if (offset < 0 || offset > Length - size) throw new InvalidDataException();
            return Source.Read(Start + offset, size);
        }
        public int Int(int offset) => BinaryPrimitives.ReadInt32BigEndian(Read(offset, 4));
        public long Long(int offset) => BinaryPrimitives.ReadInt64BigEndian(Read(offset, 8));
        public int VersionedInt() => Int(Read(0, 1)[0] == 1 ? 20 : 12);

        public bool TryNext(ReadOnlySpan<byte> kind, ref int position, out Box child, ReadOnlySpan<byte> stopBefore = default)
        {
            int type = BinaryPrimitives.ReadInt32BigEndian(kind);
            while (position < Length)
            {
                int p = position;
                long size = Int(p);
                int header = size == 1 ? 16 : 8;
                if (size == 1) size = Long(p + 8);
                else if (size == 0) size = Length - p;
                if (size < header || size > Length - p) throw new InvalidDataException();
                int nextType = Int(p + 4);
                if (!stopBefore.IsEmpty && nextType == BinaryPrimitives.ReadInt32BigEndian(stopBefore)) break;
                position += (int)size;
                if (nextType != type) continue;
                child = new Box(Source, Start + p, Start + p + header, Start + position);
                return true;
            }
            child = default;
            return false;
        }

        public Box Child(ReadOnlySpan<byte> kind, int skip = 0) =>
            TryNext(kind, ref skip, out var child) ? child : throw new InvalidOperationException("Missing MP4 box.");

        public Box OptionalChild(ReadOnlySpan<byte> kind, int skip = 0) =>
            TryNext(kind, ref skip, out var child) ? child : default;

        public bool TryTrack(ReadOnlySpan<byte> handler, out Box track)
        {
            int type = BinaryPrimitives.ReadInt32BigEndian(handler);
            int position = 0;
            while (TryNext("trak"u8, ref position, out track))
                if (track.Child("mdia"u8).Child("hdlr"u8).Int(8) == type)
                    return true;
            return false;
        }
    }

    public Mp4VideoTrack(Stream input, CancellationToken token = default)
    {
        reader = new Reader(input, token);
        var root = new Box(reader, 0, 0, reader.Length);
        var movie = root.Child("moov"u8);
        if (!movie.TryTrack("vide"u8, out var track)) throw new InvalidOperationException("Missing MP4 video track.");
        int id = track.Child("tkhd"u8).VersionedInt();
        var media = track.Child("mdia"u8);
        scale = media.Child("mdhd"u8).VersionedInt();
        if (scale <= 0) throw new InvalidDataException();
        var table = media.Child("minf"u8).Child("stbl"u8);
        var avc = table.Child("stsd"u8).Child("avc1"u8, 8).Child("avcC"u8, 78);
        (lengthSize, headers) = LengthPrefixedNal.ReadAvcConfiguration(avc.Read(0, avc.Length), requireValidSets: false, MaxAccessUnitBytes);
        int? videoFragments = ReadTrack(root, table, id, samples, MaxVideoSamples, InitialDelay(movie, track, scale));
        bool hasAudio = false;
        int? audioFragments = null;
        try
        {
            if (movie.TryTrack("soun"u8, out var audio))
            {
                hasAudio = true;
                int audioId = audio.Child("tkhd"u8).VersionedInt();
                var am = audio.Child("mdia"u8);
                audioScale = am.Child("mdhd"u8).VersionedInt();
                if (audioScale <= 0) throw new InvalidDataException();
                var at = am.Child("minf"u8).Child("stbl"u8);
                var esds = at.Child("stsd"u8).Child("mp4a"u8, 8).Child("esds"u8, 28);
                var es = Descriptor(esds.Read(4, esds.Length - 4), 3);
                if (es[2] != 0) throw new InvalidDataException();
                var decoder = Descriptor(es[3..], 4);
                if (decoder[0] != 0x40) throw new InvalidDataException();
                audioConfig = Descriptor(decoder[13..], 5).ToArray();
                audioFragments = ReadTrack(root, at, audioId, sound, MaxAudioSamples, InitialDelay(movie, audio, audioScale));
                // With video already indexed, even a missing fragment header affects only audio.
                if (videoFragments == null && audioFragments != null)
                    ReadFragments(root, null, audioFragments);
            }
        }
        catch (Exception ex) when (InvalidAudio(ex))
        {
            hasAudio = true;
            sound.Clear();
        }
        if (videoFragments != null)
            ReadFragments(root, videoFragments, audioFragments);
        AudioUnavailable = hasAudio && sound.Count == 0;
    }

    static bool InvalidAudio(Exception ex) => ex is InvalidOperationException or InvalidDataException or
        ArgumentOutOfRangeException or OverflowException or IndexOutOfRangeException or IOException;

    static ReadOnlySpan<byte> Descriptor(ReadOnlySpan<byte> data, byte tag)
    {
        if (data[0] != tag) throw new InvalidDataException();
        int size = 0;
        for (int i = 1; i <= 4; i++)
        {
            size = size * 128 + (data[i] & 127);
            if (data[i] < 128) return data.Slice(i + 1, size);
        }
        throw new InvalidDataException();
    }

    // Portable MP4 uses a leading empty edit and one untrimmed, normal-rate media edit.
    // Preserve that track offset without applying partial support to arbitrary edit sequences.
    static long InitialDelay(Box movie, Box track, int scale)
    {
        var edits = track.OptionalChild("edts"u8).OptionalChild("elst"u8);
        if (edits.Length != 48 || edits.Int(0) != 0x01000000 || edits.Int(4) != 2 ||
            edits.Long(16) != -1 || edits.Int(24) != 0x10000 || edits.Long(36) != 0 || edits.Int(44) != 0x10000)
            return 0;
        int movieScale = movie.Child("mvhd"u8).VersionedInt();
        long delay = edits.Long(8);
        if (movieScale <= 0 || delay < 0 || delay > 3600L * movieScale) throw new InvalidDataException();
        return (long)(((Int128)delay * scale + movieScale / 2) / movieScale);
    }

    // A track with an empty sample table takes its samples from moof boxes.
    static int? ReadTrack(Box root, Box table, int id, List<Sample> samples, int limit, long initialTime)
    {
        int total = table.Child("stsz"u8).Int(8);
        if (total < 0 || total > limit) throw new InvalidDataException();
        if (total == 0) return id;
        ReadSamples(table, total, samples, initialTime);

        // Walk mdat extents in file order without storing an unbounded list of
        // boxes. Only non-monotonic chunk layouts need a sorted copy of the index.
        for (int i = 1; i < total; i++)
            if (samples[i].Offset < samples[i - 1].Offset)
            {
                samples = [.. samples];
                samples.Sort(static (a, b) => a.Offset.CompareTo(b.Offset));
                break;
            }
        int position = 0, index = 0;
        while (root.TryNext("mdat"u8, ref position, out var media))
        {
            while (index < total && samples[index].Offset < media.End)
                samples[index++].Validate(media);
            if (index == total) return null;
        }
        throw new InvalidDataException("Missing MP4 sample data.");
    }

    // Scan the recorder's alternating moof/mdat pairs once for both tracks.
    void ReadFragments(Box root, int? videoId, int? audioId)
    {
        int position = 0;
        while (root.TryNext("moof"u8, ref position, out var fragment))
        {
            var traf = fragment.Child("traf"u8);
            int id = traf.Child("tfhd"u8).Int(4);
            if (id != videoId && id != audioId) continue;
            bool video = id == videoId;
            try
            {
                var target = video ? samples : sound;
                var run = traf.Child("trun"u8);
                if (run.Int(0) != 0x701 || run.Int(4) != 1 || target.Count >= (video ? MaxVideoSamples : MaxAudioSamples))
                    throw new InvalidDataException();
                long time = traf.Child("tfdt"u8).Long(4);
                // Skip padding but never consume the next moof when an audio
                // fragment has lost its mdat. Commit the cursor only on success.
                int mediaPosition = position;
                int relative = run.Int(8);
                if (relative < 0 || relative > root.Length - fragment.Offset ||
                    !root.TryNext("mdat"u8, ref mediaPosition, out var media, stopBefore: "moof"u8))
                    throw new InvalidDataException();
                var sample = new Sample(fragment.Offset + relative, run.Int(16), time, time);
                sample.Validate(media);
                target.Add(sample);
                position = mediaPosition;
            }
            catch (Exception ex) when (!video && InvalidAudio(ex))
            {
                sound.Clear();
                audioId = null;
            }
        }
    }

    static void ReadSamples(Box table, int total, List<Sample> samples, long time)
    {
        int[] Expand(Box entries)
        {
            var result = new int[total];
            int p = 0, runs = entries.Int(4);
            for (int i = 0; i < runs; i++)
            {
                int count = entries.Int(8 + i * 8);
                if (count <= 0 || count > total - p) throw new InvalidDataException();
                result.AsSpan(p, count).Fill(entries.Int(12 + i * 8));
                p += count;
            }
            if (p != total) throw new InvalidDataException();
            return result;
        }
        var sizes = table.Child("stsz"u8);
        var chunks = table.Child("stco"u8);
        var mapping = table.Child("stsc"u8);
        var delays = Expand(table.Child("stts"u8));
        var composition = table.OptionalChild("ctts"u8);
        var offsets = composition.Length == 0 ? null : Expand(composition);
        samples.EnsureCapacity(total);
        int entry = 0, index = 0, chunkCount = chunks.Int(4), entries = mapping.Int(4), fixedSize = sizes.Int(4);
        for (int chunk = 1; chunk <= chunkCount && index < total; chunk++)
        {
            if (entry + 1 < entries && mapping.Int(20 + 12 * entry) == chunk) entry++;
            int offset = chunks.Int(4 + 4 * chunk);
            int count = mapping.Int(12 + 12 * entry);
            if (count <= 0) throw new InvalidDataException();
            for (int i = 0; i < count && index < total; i++, index++)
            {
                int size = fixedSize == 0 ? sizes.Int(12 + index * 4) : fixedSize;
                samples.Add(new Sample(offset, size, time, time + (offsets?[index] ?? 0)));
                // stts deltas are unsigned, even when ctts composition offsets are signed.
                time += unchecked((uint)delays[index]);
                offset = checked(offset + size);
            }
        }
        if (index != total) throw new InvalidDataException();
    }

    // Called synchronously when the decoder disables itself. A new decoder can retry on the next pass.
    public void SkipRemainingAudio() => nextAudio = sound.Count;

    public void Decode(IVideoDecoder decoder, FileMediaAudioDecoder audio, CancellationToken token, Action? onAudioError = null)
    {
        packet.SetLength(0);
        packet.Write(headers);
        nextAudio = 0;
        foreach (var sample in samples)
        {
            token.ThrowIfCancellationRequested();
            double position = (double)sample.Pts / scale;
            // Video delivery can block this worker until presentation. Keep the
            // mixer supplied even with a low-latency decoder or sparse pictures.
            while (nextAudio < sound.Count && (double)sound[nextAudio].Pts / audioScale <= position + 0.5)
            {
                token.ThrowIfCancellationRequested();
                var block = sound[nextAudio++];
                try
                {
                    audio.Aac(audioConfig, reader.Read(block.Offset, block.Size), TimeSpan.FromSeconds((double)block.Pts / audioScale));
                }
                catch (Exception ex) when (InvalidAudio(ex))
                {
                    sound.Clear();
                    AudioUnavailable = true;
                    onAudioError?.Invoke();
                }
            }
            int required = (int)packet.Length + sample.Size;
            if (required > MaxAccessUnitBytes) throw new InvalidDataException();
            var data = reader.Read(sample.Offset, sample.Size);
            if (packet.Capacity < required) packet.Capacity = (int)BitOperations.RoundUpToPowerOf2((uint)required);
            while (!data.IsEmpty)
                LengthPrefixedNal.Append(packet, ref data, lengthSize, MaxAccessUnitBytes);
            decoder.Push(packet.GetBuffer().AsSpan(0, (int)packet.Length),
                TimeSpan.FromSeconds(position), TimeSpan.FromSeconds((double)sample.Dts / scale));
            packet.SetLength(0);
        }
    }
}
