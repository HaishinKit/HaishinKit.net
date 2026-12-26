using static HaishinKit.Mixer.Recording.Mp4Box;
using HaishinKit.Streaming;

namespace HaishinKit.Mixer.Recording;

/// <summary>Writes H.264/AAC samples to a new fragmented MP4 without buffering the recording in memory.</summary>
/// <remarks>Supply Annex B H.264 without B-frames, starting with an IDR. Changes to the SPS or PPS
/// abort the recording. Calls must be serialized. CloseAsync or Dispose publishes a successful
/// recording without overwriting an existing file.</remarks>
public sealed class FragmentedMp4Recording(string path, bool includeAudio) : IStreamSession, IAbortableRecording
{
    private readonly Mp4RecordingFile recording = new(path);
    private readonly List<StreamSample> earlyAudio = [];
    private Mp4VideoSamples? pictures;
    private AudioStreamFormat? audio;
    private readonly MemoryStream fragment = new(108);
    private Mp4Box? fragmentWriter;
    private uint sequence = 1;
    private long videoEnd;
    private long audioEnd;
    private int earlyAudioBytes;

    public bool Saved => recording.Saved;
    public Task Completion => recording.Completion;
    void IAbortableRecording.Abort() => recording.Abort();

    public Task PublishAsync(StreamPublishFormat value, CancellationToken cancellation)
    {
        if (value is { IsMultitrack: true })
            throw new NotSupportedException("MP4 recording supports one video and one audio track.");
        cancellation.ThrowIfCancellationRequested();
        recording.CheckCanPublish();
        ArgumentNullException.ThrowIfNull(value);
        if (includeAudio && (value.Audio.SampleRate is < 1 or > ushort.MaxValue || value.Audio.Channels is < 1 or > ushort.MaxValue))
            throw new ArgumentOutOfRangeException(nameof(value));
        if (includeAudio && (value.Audio.Codec != AudioStreamCodec.AacRaw || value.Audio.DecoderConfiguration.Length is < 2 or > 64))
            throw new NotSupportedException("Fragmented MP4 requires raw AAC when audio is enabled.");
        pictures = new(value.Video);
        audio = includeAudio ? value.Audio : null;
        recording.Open();
        return Task.CompletedTask;
    }

    public Task<bool> SendVideoAsync(StreamSample sample, CancellationToken cancellation)
    {
        if (sample.TrackId != 0) throw new ArgumentException("MP4 accepts only track 0.", nameof(sample));
        try
        {
            var file = recording.Active(cancellation);
            var picture = pictures!.Pack(sample.Data, out bool key, out var entry);
            if (picture.IsEmpty) return Task.FromResult(false);
            if (entry != null)
            {
                WriteHeader(file, entry);
                foreach (var pending in earlyAudio)
                    WriteAudio(file, pending);
                earlyAudio.Clear(); earlyAudioBytes = 0;
            }
            uint duration = Clock / (uint)pictures.Format.FrameRate;
            WriteSample(file, VideoTrack, sample.PresentationTime.Ticks, duration, picture, key, ref videoEnd);
            return Task.FromResult(true);
        }
        catch (Exception error) { Finish(error); throw; }
    }

    public Task SendAudioAsync(StreamSample sample, CancellationToken cancellation)
    {
        if (sample.TrackId != 0) throw new ArgumentException("MP4 accepts only track 0.", nameof(sample));
        try
        {
            var file = recording.Active(cancellation);
            if (!includeAudio)
                return Task.CompletedTask;
            if (videoEnd > 0)
                WriteAudio(file, sample);
            else if (earlyAudio.Count < 128 && sample.Data.Length <= 2 * 1024 * 1024 - earlyAudioBytes)
            {
                earlyAudio.Add(sample with { Data = sample.Data.ToArray() });
                earlyAudioBytes += sample.Data.Length;
            }
            return Task.CompletedTask;
        }
        catch (Exception error) { Finish(error); throw; }
    }

    private void WriteAudio(FileStream file, StreamSample sample)
    {
        uint duration = checked((uint)(1024L * Clock / audio!.SampleRate));
        WriteSample(file, AudioTrack, sample.PresentationTime.Ticks, duration, sample.Data.Span, true, ref audioEnd);
    }

    private void WriteSample(FileStream file, uint track, long timestamp, uint duration, ReadOnlySpan<byte> media, bool sync, ref long end)
    {
        long time = Math.Max(timestamp, end);
        long nextEnd = checked(time + duration);
        uint size = checked((uint)media.Length);
        // One sample per fragment. Write the fixed 100-byte moof and 8-byte mdat
        // header into the same buffer for both tracks, without per-box closures.
        fragment.Position = 0;
        var b = fragmentWriter ??= new Mp4Box(fragment);
        b.U32(100); b.Add("moof"u8);
        b.U32(16); b.Add("mfhd"u8); b.U32(0); b.U32(sequence++);
        b.U32(76); b.Add("traf"u8);
        b.U32(16); b.Add("tfhd"u8); b.U32(0x020000); b.U32(track);
        b.U32(20); b.Add("tfdt"u8); b.U32(0x01000000); b.U64((ulong)time);
        b.U32(32); b.Add("trun"u8); b.U32(0x00000701); b.U32(1); b.U32(108);
        b.U32(duration); b.U32(size); b.U32(sync ? 0x02000000u : 0x01010000u);
        b.U32(size + 8); b.Add("mdat"u8);
        file.Write(fragment.GetBuffer().AsSpan(0, checked((int)fragment.Position)));
        file.Write(media);
        end = nextEnd;
    }

    private void WriteHeader(FileStream file, byte[] entry)
    {
        var video = pictures!.Format;
        file.Write(Box("ftyp", b => { b.FourCc("iso6"); b.U32(0); b.FourCc("iso6"); b.FourCc("avc1"); b.FourCc("mp41"); }));
        file.Write(Box("moov", movie =>
        {
            movie.MovieHeader(includeAudio);
            movie.Track(VideoTrack, video.Width, video.Height, entry, EmptyTables);
            if (includeAudio)
                movie.Track(AudioTrack, 0, 0, AudioEntry(audio!), EmptyTables);
            movie.Add(Box("mvex", mvex =>
            {
                mvex.Add(Trex(VideoTrack));
                if (includeAudio)
                    mvex.Add(Trex(AudioTrack));
            }));
        }));
    }

    private static void EmptyTables(Mp4Box table)
    {
        foreach (string entry in new[] { "stts", "stsc", "stco" })
            table.AddBox(entry, b => b.Zero(8));
        table.AddBox("stsz", b => b.Zero(12));
    }

    private static byte[] Trex(uint track) => Box("trex", b => { b.U32(0); b.U32(track); b.U32(1); b.Zero(12); });

    public Task CloseAsync(CancellationToken cancellation)
    {
        try { return recording.CloseAsync(cancellation, videoEnd > 0); }
        finally { ReleaseBuffers(); }
    }

    public void Dispose()
    {
        // Preserve the fragmented writer's implicit close on successful disposal.
        if (!Completion.IsCompleted) CloseAsync(default);
    }

    private void Finish(Exception error)
    {
        ReleaseBuffers();
        recording.Finish(error);
    }

    private void ReleaseBuffers()
    {
        earlyAudio.Clear();
        pictures = null;
        audio = null;
    }
}
