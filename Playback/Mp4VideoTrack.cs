using System.Buffers.Binary;
using HaishinKit.Codecs;

namespace HaishinKit.Playback;

// Read inline AVC and AAC samples from standard MP4 sample tables
// or the one-sample fragments emitted by the Studio recorder.
sealed class Mp4VideoTrack
{
    readonly byte[] bytes;
    readonly byte[] headers;
    readonly int lengthSize;
    readonly int scale;
    readonly List<(int Offset, int Size, long Dts, long Pts)> samples = [];
    readonly List<(int Offset, int Size, long Dts, long Pts)> sound = [];
    readonly byte[] audioConfig = [];
    readonly int audioScale;
    public bool AudioUnavailable { get; }
    readonly record struct Box(ReadOnlyMemory<byte> Data, int Offset)
    {
        public int Int(int offset) => BinaryPrimitives.ReadInt32BigEndian(Data.Span[offset..]);
        public long Long(int offset) => BinaryPrimitives.ReadInt64BigEndian(Data.Span[offset..]);
        public IEnumerable<Box> Find(string kind, int skip = 0)
        {
            int type = BinaryPrimitives.ReadInt32BigEndian(System.Text.Encoding.ASCII.GetBytes(kind));
            for (int p = skip; p < Data.Length;)
            {
                int size = Int(p);
                int header = size == 1 ? 16 : 8;
                if (size == 1) size = checked((int)Long(p + 8));
                if (size == 0) size = Data.Length - p;
                if (size < header || size > Data.Length - p) throw new InvalidDataException();
                if (Int(p + 4) == type)
                    yield return new Box(Data.Slice(p + header, size - header), Offset + p + header);
                p += size;
            }
        }
        public Box Child(string kind, int skip = 0) => Find(kind, skip).First();
    }

    public Mp4VideoTrack(Stream input)
    {
        bytes = new byte[checked((int)input.Length)];
        input.ReadExactly(bytes);
        var root = new Box(bytes, 0);
        var track = root.Child("moov").Find("trak").First(t => t.Child("mdia").Child("hdlr").Int(8) == 0x76696465);
        var tk = track.Child("tkhd");
        int id = tk.Int(tk.Data.Span[0] == 1 ? 20 : 12);
        var media = track.Child("mdia");
        var mdhd = media.Child("mdhd");
        scale = mdhd.Int(mdhd.Data.Span[0] == 1 ? 20 : 12);
        if (scale <= 0) throw new InvalidDataException();
        var table = media.Child("minf").Child("stbl");
        var avc = table.Child("stsd").Child("avc1", 8).Child("avcC", 78).Data.Span;
        lengthSize = 1 + (avc[4] & 3);
        using var config = new MemoryStream();
        int cursor = 5;
        for (int set = 0; set < 2; set++)
        {
            int count = avc[cursor++] & (set == 0 ? 31 : 255);
            for (int i = 0; i < count; i++)
            {
                int n = BinaryPrimitives.ReadUInt16BigEndian(avc[cursor..]);
                cursor += 2;
                config.Write([0, 0, 0, 1]);
                config.Write(avc.Slice(cursor, n));
                cursor += n;
            }
        }
        headers = config.ToArray();
        ReadTrack(root, table, id, samples, 108000, InitialDelay(root, track, scale));
        try
        {
            var audio = root.Child("moov").Find("trak").First(t => t.Child("mdia").Child("hdlr").Int(8) == 0x736f756e);
            AudioUnavailable = true;
            var ath = audio.Child("tkhd");
            int audioId = ath.Int(ath.Data.Span[0] == 1 ? 20 : 12);
            var am = audio.Child("mdia");
            var ah = am.Child("mdhd");
            audioScale = ah.Int(ah.Data.Span[0] == 1 ? 20 : 12);
            if (audioScale <= 0) return;
            var at = am.Child("minf").Child("stbl");
            var esds = at.Child("stsd").Child("mp4a", 8).Child("esds", 28).Data.Span;
            var es = Descriptor(esds[4..], 3);
            if (es[2] != 0) return;
            var decoder = Descriptor(es[3..], 4);
            if (decoder[0] != 0x40) return;
            audioConfig = Descriptor(decoder[13..], 5).ToArray();
            // AAC-LC at 48 kHz needs 168,750 packets per hour, independent of video fps.
            ReadTrack(root, at, audioId, sound, 180000, InitialDelay(root, audio, audioScale));
            AudioUnavailable = sound.Count == 0;
        }
        catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException or
            ArgumentOutOfRangeException or OverflowException or IndexOutOfRangeException)
        {
            // Files without a supported audio track are still playable.
            sound.Clear();
        }
    }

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
    static long InitialDelay(Box root, Box track, int scale)
    {
        var edits = track.Find("edts").FirstOrDefault().Find("elst").FirstOrDefault();
        if (edits.Data.Length != 48 || edits.Int(0) != 0x01000000 || edits.Int(4) != 2 ||
            edits.Long(16) != -1 || edits.Int(24) != 0x10000 || edits.Long(36) != 0 || edits.Int(44) != 0x10000)
            return 0;
        var header = root.Child("moov").Child("mvhd");
        int movieScale = header.Int(header.Data.Span[0] == 1 ? 20 : 12);
        long delay = edits.Long(8);
        if (movieScale <= 0 || delay < 0 || delay > 3600L * movieScale) throw new InvalidDataException();
        return (long)(((Int128)delay * scale + movieScale / 2) / movieScale);
    }

    static void ReadTrack(Box root, Box table, int id, List<(int Offset, int Size, long Dts, long Pts)> samples, int limit, long initialTime)
    {
        int total = table.Child("stsz").Int(8);
        if (total < 0 || total > limit) throw new InvalidDataException();
        if (total != 0) ReadSamples(table, total, samples, initialTime);
        else foreach (var fragment in root.Find("moof"))
        {
            var traf = fragment.Child("traf");
            if (traf.Child("tfhd").Int(4) != id) continue;
            var run = traf.Child("trun");
            if (run.Int(0) != 0x701 || run.Int(4) != 1 || samples.Count >= limit) throw new InvalidDataException();
            long time = traf.Child("tfdt").Long(4);
            samples.Add((checked(fragment.Offset - 8 + run.Int(8)), run.Int(16), time, time));
        }
    }

    static void ReadSamples(Box table, int total, List<(int Offset, int Size, long Dts, long Pts)> samples, long time)
    {
        int[] Expand(Box entries)
        {
            var result = new int[total];
            if (entries.Data.IsEmpty) return result;
            int p = 0;
            for (int i = 0; i < entries.Int(4); i++)
            {
                int count = entries.Int(8 + i * 8);
                result.AsSpan(p, count).Fill(entries.Int(12 + i * 8));
                p += count;
            }
            if (p != total) throw new InvalidDataException();
            return result;
        }
        var sizes = table.Child("stsz");
        var chunks = table.Child("stco");
        var mapping = table.Child("stsc");
        var delays = Expand(table.Child("stts"));
        var offsets = Expand(table.Find("ctts").FirstOrDefault());
        int entry = 0, index = 0;
        for (int chunk = 1; chunk <= chunks.Int(4) && index < total; chunk++)
        {
            if (entry + 1 < mapping.Int(4) && mapping.Int(20 + 12 * entry) == chunk) entry++;
            int offset = chunks.Int(4 + 4 * chunk);
            for (int i = 0; i < mapping.Int(12 + 12 * entry) && index < total; i++, index++)
            {
                int size = sizes.Int(4) == 0 ? sizes.Int(12 + index * 4) : sizes.Int(4);
                samples.Add((offset, size, time, time + offsets[index]));
                // stts deltas are unsigned, even when ctts composition offsets are signed.
                time += unchecked((uint)delays[index]);
                offset = checked(offset + size);
            }
        }
        if (index != total) throw new InvalidDataException();
    }

    public void Decode(IVideoDecoder decoder, HaishinKit.Playback.FileMediaAudioDecoder audio, CancellationToken token)
    {
        using var packet = new MemoryStream();
        packet.Write(headers);
        int nextAudio = 0;
        foreach (var sample in samples)
        {
            token.ThrowIfCancellationRequested();
            double position = (double)sample.Pts / scale;
            // Video delivery can block this worker until presentation. Keep the
            // mixer supplied even with a low-latency decoder or sparse pictures.
            while (nextAudio < sound.Count && (double)sound[nextAudio].Pts / audioScale <= position + 0.5)
            {
                var block = sound[nextAudio++];
                audio.Aac(audioConfig, bytes.AsSpan(block.Offset, block.Size), TimeSpan.FromSeconds((double)block.Pts / audioScale));
            }
            var data = bytes.AsSpan(sample.Offset, sample.Size);
            while (!data.IsEmpty)
            {
                int n = 0;
                for (int i = 0; i < lengthSize; i++) n = checked(n * 256 + data[i]);
                data = data[lengthSize..];
                if (n <= 0 || packet.Length + n > 8 * 1024 * 1024) throw new InvalidDataException();
                packet.Write([0, 0, 0, 1]);
                packet.Write(data[..n]);
                data = data[n..];
            }
            decoder.Push(packet.GetBuffer().AsSpan(0, (int)packet.Length),
                TimeSpan.FromSeconds((double)sample.Pts / scale), TimeSpan.FromSeconds((double)sample.Dts / scale));
            packet.SetLength(0);
        }
    }
}
