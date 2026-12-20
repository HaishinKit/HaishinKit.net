using HaishinKit.Codecs;
using HaishinKit.Containers.MpegTs;
using HaishinKit.Playback;
#if WINDOWS
using HaishinKit.Codecs.MediaFoundation;
#endif

namespace HaishinKit.Streaming.Srt;

internal sealed class SrtPlaybackDecoder : IDisposable
{
    private readonly TransportStreamReader transport;
    private readonly DecodedMediaPlayback playback;
    private readonly VideoCodecRegistry codecs;
    private VideoCodec? video;
    private VideoCodec? hevc;
    private readonly byte[][] hevcParameters = [[], [], []];
    private bool waitingForHevc = true;
    private int hevcGeneration = -1;
    private int videoGeneration;
    private bool videoNeedsReset;
    private SrtOpusPlayback? opus;
#if WINDOWS
    private MediaFoundationAudioDecoder? native;
#else
    private AdtsAacPlayback? aac;
#endif

    public SrtPlaybackDecoder(DecodedMediaPlayback playback, VideoCodecRegistry codecs, byte videoTrackId, byte audioTrackId)
    {
        transport = new(videoTrackId, audioTrackId);
        this.playback = playback;
        this.codecs = codecs;
        transport.TimelineReset += ResetTimeline;
    }

    public void Push(ReadOnlySpan<byte> message) => transport.Push(message, Decode);

    public void Finish()
    {
        transport.Finish(Decode);
        if (!videoNeedsReset && videoGeneration == transport.VideoGeneration && transport.VideoType == 0x1b)
            video?.Drain();
        else if (transport.VideoType == 0x24 && hevcGeneration == transport.VideoGeneration)
            hevc?.Drain();
    }

    private void Decode(bool isVideo, ReadOnlySpan<byte> data, TimeSpan? pts, TimeSpan? dts, bool discontinuity)
    {
        playback.ObserverTimestampOffset = transport.PresentationEpoch;
        if (isVideo)
        {
            if (transport.VideoType == 0x1b)
            {
                DecodeAvc(data, pts, dts, discontinuity);
                return;
            }
            if (transport.VideoType == 0x24 && pts is { } timestamp)
                DecodeHevc(data, timestamp, dts, discontinuity);
            return;
        }

        if (discontinuity)
            ResetAudio();
        if (transport.AudioType == 0x06)
        {
            (opus ??= new SrtOpusPlayback(playback)).Push(data, pts);
            return;
        }
#if WINDOWS
        (native ??= new(playback, initializeRuntime: false)).DecodeAdts(data, pts);
#else
        (aac ??= new(playback)).Push(data, pts);
#endif
    }

    private void DecodeAvc(ReadOnlySpan<byte> data, TimeSpan? pts, TimeSpan? dts, bool discontinuity)
    {
        videoNeedsReset |= discontinuity || (video is not null && videoGeneration != transport.VideoGeneration);
        videoGeneration = transport.VideoGeneration;
        if (pts is not { } timestamp)
            return;
        video ??= VideoCodec.CreateDecoder(VideoStreamCodec.H264AnnexB,
            playback.QueueVideo, codecs);
        if (videoNeedsReset)
        {
            video.Reset();
            videoNeedsReset = false;
        }
        video.Push(data, timestamp, dts);
    }

    private void DecodeHevc(ReadOnlySpan<byte> data, TimeSpan pts, TimeSpan? dts, bool discontinuity)
    {
        bool newVideo = hevcGeneration != transport.VideoGeneration;
        if (discontinuity || newVideo)
            ResetHevc(clearParameters: newVideo);
        hevcGeneration = transport.VideoGeneration;

        bool irap = false;
        bool hasPicture = false;
        bool changed = false;
        int parametersInUnit = 0;
        int start = AnnexB.FindStartCode(data, 0, out int prefix);
        while (start + prefix + 1 < data.Length)
        {
            int nal = start + prefix;
            int type = (data[nal] >> 1) & 63;
            int next = AnnexB.FindStartCode(data, nal + 2, out int nextPrefix);
            if (type is >= 32 and <= 34)
            {
                parametersInUnit |= 1 << (type - 32);
                var parameter = data[nal..next];
                if (!parameter.SequenceEqual(hevcParameters[type - 32]))
                {
                    hevcParameters[type - 32] = parameter.ToArray();
                    changed = true;
                }
            }
            if (type <= 31 && !hasPicture)
            {
                hasPicture = true;
                irap = type is >= 16 and <= 21;
            }
            start = next;
            prefix = nextPrefix;
        }
        if (changed && hevc is not null)
            ResetHevc(clearParameters: false);
        if (!hasPicture)
            return;
        if (waitingForHevc)
        {
            if (!irap || Array.Exists(hevcParameters, parameter => parameter.Length == 0))
                return;
            if (parametersInUnit != 7)
                data = (byte[])[0, 0, 0, 1, .. hevcParameters[0], 0, 0, 0, 1, .. hevcParameters[1],
                    0, 0, 0, 1, .. hevcParameters[2], .. data];
            waitingForHevc = false;
        }
        (hevc ??= VideoCodec.CreateDecoder(VideoStreamCodec.HevcAnnexB,
            playback.QueueVideo, codecs)).Push(data, pts, dts);
    }

    private void ResetHevc(bool clearParameters)
    {
        hevc?.Dispose();
        hevc = null;
        waitingForHevc = true;
        if (clearParameters)
            Array.Fill(hevcParameters, []);
    }

    private void ResetTimeline()
    {
        videoNeedsReset = true;
        ResetHevc(clearParameters: true);
        ResetAudio();
        playback.Clear();
    }

    private void ResetAudio()
    {
        opus?.Dispose();
        opus = null;
#if WINDOWS
        native?.ResetAudio();
#else
        aac?.Dispose();
        aac = null;
#endif
    }

    public void Dispose()
    {
        using (video)
        using (hevc)
        using (opus)
        {
#if WINDOWS
            native?.Dispose();
#else
            aac?.Dispose();
#endif
        }
    }
}
