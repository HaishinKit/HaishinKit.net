using HaishinKit.Codecs.Aac;
using HaishinKit.Codecs;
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
    private readonly string destination = Path.GetFullPath(path);
    private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private FileStream? file;
    private string? temporary;
    private long mediaStart;
    private VideoStreamFormat? videoFormat;
    private AvcPacketizer? packetizer;
    private readonly MemoryStream videoPacket = new();
    private SampleTable? video, audio;
    private volatile bool aborted;
    public bool Saved { get; private set; }
    public Task Completion => completion.Task;
    void IAbortableRecording.Abort() => aborted = true;

    public Task PublishAsync(StreamPublishFormat format, CancellationToken cancellation)
    {
        if (format is { IsMultitrack: true })
            throw new NotSupportedException("MP4 recording supports one video and one audio track.");
        cancellation.ThrowIfCancellationRequested();
        if (file != null || Completion.IsCompleted || aborted)
            throw new InvalidOperationException("Create a new MP4 session for each recording.");
        ArgumentNullException.ThrowIfNull(format);
        if (tracks is not (MediaRecordingTracks.Video or MediaRecordingTracks.Audio or MediaRecordingTracks.AudioVideo))
            throw new ArgumentOutOfRangeException(nameof(tracks));
        if (tracks.HasFlag(MediaRecordingTracks.Video))
        {
            var v = format.Video;
            if (v.Codec != VideoStreamCodec.H264AnnexB || v.MaxBFrames != 0)
                throw new NotSupportedException("MP4 requires H.264 without B-frames.");
            if (v.FrameRate is < 1 or > (int)Clock || v.Width is < 1 or > ushort.MaxValue || v.Height is < 1 or > ushort.MaxValue)
                throw new ArgumentOutOfRangeException(nameof(format));
            videoFormat = v;
            packetizer = new(v.DecoderConfiguration.ToArray(), fixedParameterSets: true);
            video = new SampleTable(Clock, Clock / (uint)v.FrameRate);
        }
        if (tracks.HasFlag(MediaRecordingTracks.Audio))
        {
            var a = format.Audio;
            if (a.Codec != AudioStreamCodec.AacRaw || a.SampleRate > ushort.MaxValue || a.DecoderConfiguration.Length > 64 ||
                AacLc.Parse(a.DecoderConfiguration.Span) != (a.SampleRate, a.Channels))
                throw new NotSupportedException("MP4 requires raw AAC-LC with matching sample rate and channel configuration.");
            audio = new SampleTable((uint)a.SampleRate, 1024) { Entry = AudioEntry(a) };
        }

        if (File.Exists(destination) || Directory.Exists(destination))
            throw new IOException("The recording destination already exists.");
        var stage = Path.Combine(Path.GetDirectoryName(destination)!, $".{Guid.NewGuid():N}.mp4.tmp");
        file = new FileStream(stage, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        temporary = stage;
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

    private FileStream Active(CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (aborted || file == null) throw new InvalidOperationException("The MP4 recording is not active.");
        return file;
    }

    public Task<bool> SendVideoAsync(StreamSample sample, CancellationToken cancellation)
    {
        if (sample.TrackId != 0) throw new ArgumentException("MP4 accepts only track 0.", nameof(sample));
        try
        {
            var stream = Active(cancellation);
            if (video == null) return Task.FromResult(false);
            videoPacket.SetLength(0);
            var config = packetizer!.WriteFrame(sample.Data, videoPacket, out bool key);
            if (videoPacket.Length == 0) return Task.FromResult(false);
            var frame = videoPacket.GetBuffer().AsSpan(0, checked((int)videoPacket.Length));
            if (config != null)
            {
                if (!key) throw new InvalidDataException("The first H.264 picture must be an IDR.");
                video.Entry = VideoEntry(videoFormat!, config);
            }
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
            var stream = Active(cancellation);
            audio?.Write(stream, sample.PresentationTime.Ticks, sample.Data.Span, false);
            return Task.CompletedTask;
        }
        catch (Exception error) { Finish(error); throw; }
    }

    public Task CloseAsync(CancellationToken cancellation)
    {
        if (Completion.IsCompleted) return Completion;
        try
        {
            cancellation.ThrowIfCancellationRequested();
            if (!aborted && file != null && video?.Empty != true && audio?.Empty != true)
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
                    video?.WriteTrack(movie, origin, videoFormat);
                    audio?.WriteTrack(movie, origin, null);
                });
                file.Dispose();
                file = null;
                cancellation.ThrowIfCancellationRequested();
                if (!aborted)
                {
                    File.Move(temporary!, destination);
                    temporary = null;
                    Saved = true;
                }
            }
        }
        catch (Exception error) { Finish(error); throw; }
        Finish(null);
        return Completion;
    }

    public void Dispose() => Finish(null);

    private void Finish(Exception? failure)
    {
        if (Completion.IsCompleted) return;
        try
        {
            try { file?.Dispose(); }
            finally
            {
                file = null;
                video = audio = null;
                packetizer = null;
                videoFormat = null;
                if (temporary != null) File.Delete(temporary);
            }
        }
        catch (Exception cleanup)
        {
            // Preserve the send/close error when cleanup also fails.
            if (failure == null)
            {
                completion.TrySetException(cleanup);
                throw;
            }
        }
        if (failure is OperationCanceledException cancelled)
            completion.TrySetCanceled(cancelled.CancellationToken);
        else if (failure != null)
            completion.TrySetException(failure);
        else
            completion.TrySetResult();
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
