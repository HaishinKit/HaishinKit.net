using HaishinKit.Codecs;
using HaishinKit.Playback;

namespace HaishinKit.Mixer.Screens;

/// <summary>Plays a local MP4, M4V or MPEG-TS file on the decoder's presentation clock.</summary>
/// <remarks>Use one audio consumer per asset at 48 kHz. Video placements can share the asset.
/// Removing a placement does not dispose the worker. The owner must dispose it after use.</remarks>
public sealed class AssetScreenObject : IDisposable, IAsyncDisposable
{
    public const string TypeIdentifier = "asset";
    readonly FileMediaPlayer player;
    int disposed;
    long windowStart;
    int windowFrames;
    short[] samples = [];

    /// <summary>Opens a file, preferring registered H.264 decoders over the platform file decoder.</summary>
    public AssetScreenObject(string path, bool loop = false, VideoCodecRegistry? videoDecoders = null)
    {
        IsLooping = loop;
        player = new FileMediaPlayer(path, loop, videoDecoders);
    }

    public bool IsLooping { get; }
    public bool IsReading => Volatile.Read(ref disposed) == 0 && !Completion.IsCompleted;
    public bool Paused { get => player.Paused; set => player.Paused = value; }
    public bool Failed => player.Failed;
    public bool AudioUnavailable => player.AudioUnavailable;
    public bool AudioDecoded => player.Audio.Decoded;
    public long CompletedLoops => player.CompletedLoops;
    public Task Completion => player.Completion;
    public ScreenFrame? Latest => Volatile.Read(ref disposed) == 0 ? player.Latest : null;
    public ScreenFrame? GetFrame(long frameIndex) => Latest;

    /// <summary>Creates a placement. Opt in to the clip's stereo audio on one placement only.</summary>
    public ScreenObject CreateScreenObject(Guid id, string name, ScreenPlacement placement,
        int zIndex = 0, bool includeAudio = false) =>
        new(id, name, placement, Video: GetFrame, Audio: includeAudio ? GetAudio : null, ZIndex: zIndex);

    bool CanMix => Volatile.Read(ref disposed) == 0 && !Paused && !Failed && AudioDecoded;

    /// <summary>Adds unmuted 48 kHz stereo PCM to a host mixer instead of using the placement's audio.</summary>
    public void MixAudio(Span<short> stereo, int gain = 100)
    {
        if (CanMix) player.Audio.Mix(stereo, gain);
    }

    /// <summary>Samples a single forward mixer timeline, including overlapping resampler windows.</summary>
    /// <remarks>The block remains valid until the next distinct request. The sample index identifies
    /// the mixer's window. It does not seek the file or change the video presentation clock.</remarks>
    public ScreenAudioFrame? GetAudio(long firstSample, int samplesPerChannel)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(firstSample);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(samplesPerChannel);
        if (!CanMix) return null;
        int length = checked(samplesPerChannel * 2);
        // The resampler requests look-ahead samples again at the start of its next block.
        // FileMediaAudioBuffer.Mix advances a cursor, so read only the unseen tail.
        long offset = firstSample - windowStart;
        int retained = 0;
        if (offset >= 0 && offset < windowFrames)
        {
            retained = windowFrames - (int)offset;
            if (samplesPerChannel <= retained)
                return new ScreenAudioFrame(samples.AsMemory((int)offset * 2, length), 2);
        }

        var next = length <= samples.Length ? samples : new short[length];
        if (retained != 0)
            samples.AsSpan((int)offset * 2, retained * 2).CopyTo(next);
        var tail = next.AsSpan(retained * 2, length - retained * 2);
        tail.Clear();
        player.Audio.Mix(tail, 100);
        samples = next;
        windowStart = firstSample;
        windowFrames = samplesPerChannel;
        return new ScreenAudioFrame(samples.AsMemory(0, length), 2);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) == 0) player.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        Dispose();
        await Completion.ConfigureAwait(false);
    }
}
