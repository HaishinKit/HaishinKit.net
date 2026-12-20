using System.IO;
using static HaishinKit.Mixer.Recording.Mp4Box;
using HaishinKit.Codecs;
using HaishinKit.Streaming;

namespace HaishinKit.Mixer.Recording;

/// <summary>Writes H.264/AAC samples to a new fragmented MP4 without buffering the recording in memory.</summary>
/// <remarks>The final destination is published only after a successful close; existing destinations are never overwritten.</remarks>
public sealed class FragmentedMp4Recording(string path, bool includeAudio) : IStreamSession, IAbortableRecording
{
    private readonly string destination = Path.GetFullPath(path);
    private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly List<StreamSample> earlyAudio = [];
    private StreamPublishFormat? format;
    private AvcPacketizer? packetizer;
    private readonly MemoryStream videoPacket = new();
    private readonly MemoryStream fragment = new(108);
    private Mp4Box? fragmentWriter;
    private FileStream? file;
    private string? temporary;
    private uint sequence = 1;
    private long videoEnd;
    private long audioEnd;
    private bool initialized;
    private bool closed;
    private volatile bool mediaWriteFailed;
    void IAbortableRecording.Abort() => mediaWriteFailed = true;
    private int earlyAudioBytes;

    public bool Saved { get; private set; }

    public Task Completion => completion.Task;

    public Task PublishAsync(StreamPublishFormat value, CancellationToken cancellation)
    {
        if (value is { IsMultitrack: true })
            throw new NotSupportedException("MP4 recording supports one video and one audio track.");
        cancellation.ThrowIfCancellationRequested();
        if (closed || format is not null)
            throw new InvalidOperationException("Create a new MP4 recording session for each file.");
        ArgumentNullException.ThrowIfNull(value);
        if (value.Video.FrameRate <= 0 || value.Video.FrameRate > Clock || value.Video.Width is < 1 or > ushort.MaxValue || value.Video.Height is < 1 or > ushort.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(value));
        if (includeAudio && (value.Audio.SampleRate is < 1 or > ushort.MaxValue || value.Audio.Channels is < 1 or > ushort.MaxValue))
            throw new ArgumentOutOfRangeException(nameof(value));
        if (value.Video.Codec != VideoStreamCodec.H264AnnexB || value.Video.MaxBFrames != 0 ||
            includeAudio && (value.Audio.Codec != AudioStreamCodec.AacRaw || value.Audio.DecoderConfiguration.Length is < 2 or > 64))
            throw new NotSupportedException("MP4 recording requires H.264 without B-frames and, when enabled, AAC.");
        if (File.Exists(destination) || Directory.Exists(destination))
            throw new IOException("The recording destination already exists.");
        string staging = Path.Combine(Path.GetDirectoryName(destination)!, $".{Guid.NewGuid():N}.mp4.tmp");
        file = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        temporary = staging;
        format = value;
        packetizer = new AvcPacketizer(value.Video.DecoderConfiguration.ToArray());
        return Task.CompletedTask;
    }

    public Task<bool> SendVideoAsync(StreamSample sample, CancellationToken cancellation)
    {
        if (sample.TrackId != 0) throw new ArgumentException("MP4 accepts only track 0.", nameof(sample));
        cancellation.ThrowIfCancellationRequested();
        RequirePublished();
        videoPacket.SetLength(0);
        var configuration = packetizer!.WriteFrame(sample.Data, videoPacket, out bool key);
        if (videoPacket.Length == 0) return Task.FromResult(false);
        var picture = videoPacket.GetBuffer().AsSpan(0, checked((int)videoPacket.Length));
        if (!initialized)
        {
            WriteHeader(configuration!);
            initialized = true;
            foreach (var pending in earlyAudio)
                WriteAudio(pending);
            earlyAudio.Clear(); earlyAudioBytes = 0;
        }
        uint duration = checked((uint)(Clock / format!.Video.FrameRate));
        WriteSample(VideoTrack, sample.PresentationTime.Ticks, duration, picture, key, ref videoEnd);
        return Task.FromResult(true);
    }

    public Task SendAudioAsync(StreamSample sample, CancellationToken cancellation)
    {
        if (sample.TrackId != 0) throw new ArgumentException("MP4 accepts only track 0.", nameof(sample));
        cancellation.ThrowIfCancellationRequested();
        RequirePublished();
        if (!includeAudio)
            return Task.CompletedTask;
        if (initialized)
            WriteAudio(sample);
        else if (earlyAudio.Count < 128 && sample.Data.Length <= 2 * 1024 * 1024 - earlyAudioBytes)
        {
            earlyAudio.Add(sample with { Data = sample.Data.ToArray() });
            earlyAudioBytes += sample.Data.Length;
        }
        return Task.CompletedTask;
    }

    private void RequirePublished()
    {
        if (closed || format == null) throw new InvalidOperationException("Publish the recording before sending media, and do not send after close.");
    }

    private void WriteAudio(StreamSample sample)
    {
        uint duration = checked((uint)(1024L * Clock / format!.Audio.SampleRate));
        WriteSample(AudioTrack, sample.PresentationTime.Ticks, duration, sample.Data.Span, true, ref audioEnd);
    }

    private void WriteSample(uint track, long timestamp, uint duration, ReadOnlySpan<byte> media, bool sync, ref long end)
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
        try
        {
            file!.Write(fragment.GetBuffer().AsSpan(0, checked((int)fragment.Position)));
            file.Write(media);
            end = nextEnd;
        }
        catch (IOException)
        {
            mediaWriteFailed = true;
            throw;
        }
    }

    private void WriteHeader(byte[] avcConfiguration)
    {
        var video = format!.Video;
        file!.Write(Box("ftyp", b => { b.FourCc("iso6"); b.U32(0); b.FourCc("iso6"); b.FourCc("avc1"); b.FourCc("mp41"); }));
        file.Write(Box("moov", movie =>
        {
            movie.MovieHeader(includeAudio);
            movie.Track(VideoTrack, video.Width, video.Height, VideoEntry(video, avcConfiguration), EmptyTables);
            if (includeAudio)
                movie.Track(AudioTrack, 0, 0, AudioEntry(format.Audio), EmptyTables);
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
        cancellation.ThrowIfCancellationRequested();
        if (closed)
            return Task.CompletedTask;
        Dispose();
        return Task.CompletedTask;
    }

    public void Dispose()
    {
        if (closed)
            return;
        closed = true;
        try
        {
            file?.Dispose();
            file = null;
            if (!mediaWriteFailed && initialized && videoEnd > 0 && temporary is { } staging)
            {
                File.Move(staging, destination);
                temporary = null;
                Saved = true;
            }
        }
        finally
        {
            try { if (temporary is { } staging) File.Delete(staging); }
            finally { completion.TrySetResult(); }
        }
    }
}
