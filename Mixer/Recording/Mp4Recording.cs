using HaishinKit.Codecs.Aac;
using HaishinKit.Streaming;
using static HaishinKit.Mixer.Recording.Mp4Box;

namespace HaishinKit.Mixer.Recording;

/// <summary>Records Annex B H.264 without B-frames and/or raw AAC-LC into a non-fragmented MP4.</summary>
/// <remarks>Submit each track in increasing presentation order, with an IDR as the first picture.
/// Repeat the same SPS and PPS or omit them after the first picture. Changes abort the recording.
/// Calls must be serialized. Media streams directly to disk; only the sample index stays in memory.
/// CloseAsync commits a complete recording without overwriting a file. Dispose alone discards it.</remarks>
public sealed class Mp4Recording(string path, MediaRecordingTracks tracks = MediaRecordingTracks.AudioVideo)
    : IStreamSession, IAbortableRecording
{
    private readonly Mp4RecordingFile recording = new(path);
    private long mediaStart;
    private Mp4VideoSamples? pictures;
    private SampleTable? video, audio;
    public bool Saved => recording.Saved;
    public Task Completion => recording.Completion;
    void IAbortableRecording.Abort() => recording.Abort();

    public Task PublishAsync(StreamPublishFormat format, CancellationToken cancellation)
    {
        if (format is { IsMultitrack: true })
            throw new NotSupportedException("MP4 recording supports one video and one audio track.");
        cancellation.ThrowIfCancellationRequested();
        recording.CheckCanPublish();
        ArgumentNullException.ThrowIfNull(format);
        if (tracks is not (MediaRecordingTracks.Video or MediaRecordingTracks.Audio or MediaRecordingTracks.AudioVideo))
            throw new ArgumentOutOfRangeException(nameof(tracks));
        if (tracks.HasFlag(MediaRecordingTracks.Video))
        {
            pictures = new(format.Video);
            video = new SampleTable(Clock, Clock / (uint)format.Video.FrameRate);
        }
        if (tracks.HasFlag(MediaRecordingTracks.Audio))
        {
            var a = format.Audio;
            if (a.Codec != AudioStreamCodec.AacRaw || a.SampleRate > ushort.MaxValue || a.DecoderConfiguration.Length > 64 ||
                AacLc.Parse(a.DecoderConfiguration.Span) != (a.SampleRate, a.Channels))
                throw new NotSupportedException("MP4 requires raw AAC-LC with matching sample rate and channel configuration.");
            audio = new SampleTable((uint)a.SampleRate, 1024) { Entry = AudioEntry(a) };
        }

        var file = recording.Open();
        try
        {
            var writer = new Mp4Box(file);
            writer.AddBox("ftyp", b =>
            {
                b.FourCc("isom"); b.U32(0); b.FourCc("isom"); b.FourCc("iso2");
                if (video != null) b.FourCc("avc1");
                b.FourCc("mp41");
            });
            // Reserve the extended size now so crossing 4 GiB never moves sample data.
            mediaStart = file.Position;
            writer.U32(1); writer.FourCc("mdat"); writer.U64(0);
        }
        catch (Exception error) { Finish(error); throw; }
        return Task.CompletedTask;
    }

    public Task<bool> SendVideoAsync(StreamSample sample, CancellationToken cancellation)
    {
        if (sample.TrackId != 0) throw new ArgumentException("MP4 accepts only track 0.", nameof(sample));
        try
        {
            var stream = recording.Active(cancellation);
            if (video == null) return Task.FromResult(false);
            var frame = pictures!.Pack(sample.Data, out bool key, out var entry);
            if (frame.IsEmpty) return Task.FromResult(false);
            if (entry != null) video.Entry = entry;
            video.Write(stream, sample.PresentationTime.Ticks, frame, key);
            return Task.FromResult(true);
        }
        catch (Exception error) { Finish(error); throw; }
    }

    public Task SendAudioAsync(StreamSample sample, CancellationToken cancellation)
    {
        if (sample.TrackId != 0) throw new ArgumentException("MP4 accepts only track 0.", nameof(sample));
        try
        {
            var stream = recording.Active(cancellation);
            audio?.Write(stream, sample.PresentationTime.Ticks, sample.Data.Span, false);
            return Task.CompletedTask;
        }
        catch (Exception error) { Finish(error); throw; }
    }

    public Task CloseAsync(CancellationToken cancellation)
    {
        try { return recording.CloseAsync(cancellation, video?.Empty != true && audio?.Empty != true, WriteIndex); }
        finally { ReleaseBuffers(); }
    }

    private void WriteIndex(FileStream file)
    {
        long end = file.Position;
        var writer = new Mp4Box(file);
        file.Position = mediaStart + 8;
        writer.U64((ulong)(end - mediaStart));
        file.Position = end;
        long origin = Math.Min(video?.Start ?? long.MaxValue, audio?.Start ?? long.MaxValue);
        writer.AddBox("moov", movie =>
        {
            movie.MovieHeader(audio != null, Math.Max(video?.End(origin) ?? 0, audio?.End(origin) ?? 0));
            video?.WriteTrack(movie, origin, pictures!.Format);
            audio?.WriteTrack(movie, origin, null);
        });
    }

    public void Dispose() => Finish(null);

    private void Finish(Exception? error)
    {
        ReleaseBuffers();
        recording.Finish(error);
    }

    private void ReleaseBuffers()
    {
        video = audio = null;
        pictures = null;
    }

    // One sample per chunk permits arbitrary audio/video interleaving. Keep
    // sizes and positions, never buffers belonging to the encoder.
    private sealed class SampleTable(uint scale, uint lastDuration)
    {
        private readonly record struct Sample(long Offset, uint Size, uint Duration);
        // Append in fixed pages. Long recordings must not repeatedly copy the entire
        // sample index or put successively larger arrays on the large object heap.
        private sealed class Pages<T>
        {
            private const int Size = 4096;
            private readonly List<T[]> pages = [];
            public int Count { get; private set; }
            public ref T this[int index] => ref pages[index / Size][index % Size];

            public void Add(T entry)
            {
                if (Count % Size == 0) pages.Add(new T[Size]);
                this[Count] = entry;
                Count++;
            }
        }

        private readonly Pages<Sample> samples = new();
        private readonly Pages<uint> keys = new();
        private ulong lastTime;
        public byte[] Entry { get; set; } = [];
        public bool Empty => samples.Count == 0;
        public long Start { get; private set; }

        public void Write(FileStream file, long ticks, ReadOnlySpan<byte> bytes, bool key)
        {
            if (bytes.IsEmpty) throw new InvalidDataException("An MP4 sample cannot be empty.");
            if (Empty) Start = ticks;
            else
            {
                // Scale the elapsed time once per sample to avoid accumulating rounding error.
                ulong time = checked((ulong)((((Int128)ticks - Start) * scale + Clock / 2) / Clock));
                if (time <= lastTime) throw new InvalidDataException("MP4 requires increasing timestamps within each track.");
                samples[^1] = samples[^1] with { Duration = checked((uint)(time - lastTime)) };
                lastTime = time;
            }
            samples.Add(new(file.Position, (uint)bytes.Length, lastDuration));
            if (key) keys.Add((uint)samples.Count);
            file.Write(bytes);
        }

        private ulong Delay(long origin) => checked((ulong)((Int128)Start - origin));
        public ulong End(long origin) => checked(Delay(origin) + MovieTicks(lastTime + lastDuration, scale));

        public void WriteTrack(Mp4Box movie, long origin, VideoStreamFormat? format) =>
            movie.Track(format == null ? AudioTrack : VideoTrack, format?.Width ?? 0, format?.Height ?? 0,
                Entry, WriteTables, scale, checked(lastTime + lastDuration), Delay(origin));

        private void WriteTables(Mp4Box table)
        {
            table.AddBox("stts", b =>
            {
                uint runs = 1;
                for (int i = 1; i < samples.Count; i++)
                    if (samples[i].Duration != samples[i - 1].Duration) runs++;
                b.U32(0); b.U32(runs);
                for (int i = 0; i < samples.Count;)
                {
                    uint duration = samples[i].Duration;
                    int first = i++;
                    while (i < samples.Count && samples[i].Duration == duration) i++;
                    b.U32((uint)(i - first)); b.U32(duration);
                }
            });
            table.AddBox("stsc", b => { b.U32(0); b.U32(1); b.U32(1); b.U32(1); b.U32(1); });
            table.AddBox("stsz", b =>
            {
                b.U32(0); b.U32(0); b.U32((uint)samples.Count);
                for (int i = 0; i < samples.Count; i++) b.U32(samples[i].Size);
            });
            bool large = samples[^1].Offset > uint.MaxValue;
            table.AddBox(large ? "co64" : "stco", b =>
            {
                b.U32(0); b.U32((uint)samples.Count);
                for (int i = 0; i < samples.Count; i++)
                {
                    long offset = samples[i].Offset;
                    if (large) b.U64((ulong)offset); else b.U32((uint)offset);
                }
            });
            if (keys.Count > 0)
                table.AddBox("stss", b =>
                {
                    b.U32(0); b.U32((uint)keys.Count);
                    for (int i = 0; i < keys.Count; i++) b.U32(keys[i]);
                });
        }
    }
}
