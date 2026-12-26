using HaishinKit.Codecs;
using HaishinKit.Containers.MpegTs;
using HaishinKit.Playback;

namespace HaishinKit.Streaming.Srt;

internal sealed class SrtPlaybackDecoder : IDisposable
{
    private const int MaxParameterBytes = 64 * 1024;
    private readonly TransportStreamReader transport;
    private readonly DecodedMediaPlayback playback;
    private readonly VideoCodecRegistry codecs;
    private readonly MpegTsAvcRecovery avcRecovery = new();
    private IVideoDecoder? avc;
    private IVideoDecoder? hevc;
    private readonly byte[][] hevcParameters = [[], [], []];
    private readonly MpegTsAudioPlayback audio;

    public SrtPlaybackDecoder(DecodedMediaPlayback playback, VideoCodecRegistry codecs, byte videoTrackId, byte audioTrackId)
    {
        transport = new(videoTrackId, audioTrackId) { IncludeUntimedAvc = true, IncludeUntimedHevc = true };
        this.playback = playback;
        audio = new(playback);
        this.codecs = codecs;
        transport.TimelineReset += ResetTimeline;
    }

    internal CancellationToken Cancellation { get; init; }

    public void Push(ReadOnlySpan<byte> message)
    {
        transport.Push(message, Decode);
        // A new PMT can remove the selected video without another video PES.
        ObserveVideoTrack();
    }

    private void ObserveVideoTrack()
    {
        if (!avcRecovery.ObserveTrack(transport.VideoGeneration)) return;

        // Reset can retain parameter sets inside a decoder. Never carry those
        // across a PID or codec change, even when the PID later returns.
        var previous = avc;
        avc = null;
        previous?.Dispose();
        ResetHevc(clearParameters: true);
        Cancellation.ThrowIfCancellationRequested();
    }

    public void Finish()
    {
        Cancellation.ThrowIfCancellationRequested();
        transport.Finish(Decode);
        audio.Finish();
        if (avcRecovery.Generation != transport.VideoGeneration) return;
        if (!avcRecovery.WaitingForIdr && transport.VideoType == 0x1b)
            playback.DrainVideo(avc, Cancellation);
        else if (transport.VideoType == 0x24)
            playback.DrainVideo(hevc, Cancellation);
    }

    private void Decode(bool isVideo, ReadOnlySpan<byte> data, TimeSpan? pts, TimeSpan? dts, bool discontinuity)
    {
        playback.ObserverTimestampOffset = transport.PresentationEpoch;
        if (isVideo)
        {
            Cancellation.ThrowIfCancellationRequested();
            ObserveVideoTrack();
            if (transport.VideoType == 0x1b)
            {
                DecodeAvc(data, pts, dts, discontinuity);
                return;
            }
            if (transport.VideoType == 0x24)
                DecodeHevc(data, pts, dts, discontinuity);
            return;
        }

        audio.Push(transport.AudioType, data, pts, discontinuity);
    }

    private void DecodeAvc(ReadOnlySpan<byte> data, TimeSpan? pts, TimeSpan? dts, bool discontinuity)
    {
        data = avcRecovery.Prepare(data, pts.HasValue, discontinuity, out var restart);
        if (pts is not { } timestamp || data.IsEmpty) return;
        Cancellation.ThrowIfCancellationRequested();
        avc ??= codecs.CreateDecoder(VideoStreamCodec.H264AnnexB, playback.QueueVideo);
        if (restart == AvcRestart.Reset)
        {
            Cancellation.ThrowIfCancellationRequested();
            avc.Reset();
        }
        playback.PushVideo(avc, data, timestamp, dts, Cancellation);
    }

    private void DecodeHevc(ReadOnlySpan<byte> data, TimeSpan? pts, TimeSpan? dts, bool discontinuity)
    {
        if (discontinuity) ResetHevc(clearParameters: false);

        bool irap = false;
        bool hasPicture = false;
        bool changed = false;
        bool invalidParameter = false;
        int afterAud = 0, afterVps = 0, afterSps = 0;
        bool hasPps = false;
        int start = AnnexB.FindStartCode(data, 0, out int prefix);
        while (start + prefix < data.Length)
        {
            int nal = start + prefix;
            int type = (data[nal] >> 1) & 63;
            int next = AnnexB.FindStartCode(data, nal + 1, out int nextPrefix);
            var unit = data[nal..next].TrimEnd((byte)0);
            bool valid = unit.Length > 2 && (unit[0] & 0x80) == 0 && (unit[1] & 7) != 0;
            // Only headers preceding the first VCL NAL can configure this picture.
            if (type <= 31)
            {
                hasPicture = valid;
                irap = type is >= 16 and <= 21;
                break;
            }
            if (type is >= 32 and <= 34)
            {
                ref var cached = ref hevcParameters[type - 32];
                // Include the normalized four-byte start code in the per-set cache limit.
                if (!valid || unit.Length + 4 > MaxParameterBytes)
                {
                    // Later sets in this PES can still replace or invalidate other cached entries.
                    cached = [];
                    invalidParameter = true;
                }
                // Ignore Annex B padding and start-code length when comparing repeated sets.
                else if (cached.Length == 0 || !unit.SequenceEqual(cached.AsSpan(4)))
                {
                    cached = [0, 0, 0, 1, .. unit];
                    changed = true;
                }
                if (type == 32) afterVps = next;
                else if (type == 33) afterSps = next;
                else hasPps = true;
            }
            else if (type == 35) afterAud = next;
            start = next;
            prefix = nextPrefix;
        }
        // Only a clean parameter change can drain the previous sequence.
        if (hevc is not null && (changed || invalidParameter))
            ResetHevc(clearParameters: false, drain: !invalidParameter);
        // Stopping inside Dispose must not start the replacement.
        Cancellation.ThrowIfCancellationRequested();
        if (invalidParameter || pts is not { } timestamp || !hasPicture)
            return;
        if (hevc is null)
        {
            if (!irap || Array.Exists(hevcParameters, parameter => parameter.Length == 0))
                return;
            if (afterVps == 0 || afterSps == 0 || !hasPps)
            {
                // Keep the AUD first and avoid duplicating sets already present in the IRAP.
                var vps = afterVps == 0 ? hevcParameters[0] : [];
                var sps = afterSps == 0 ? hevcParameters[1] : [];
                var pps = hasPps ? [] : hevcParameters[2];
                afterVps = Math.Max(afterAud, afterVps);
                afterSps = Math.Max(afterVps, afterSps);
                data = (byte[])[.. data[..afterAud], .. vps, .. data[afterAud..afterVps], .. sps,
                    .. data[afterVps..afterSps], .. pps, .. data[afterSps..]];
            }
            hevc = codecs.CreateDecoder(VideoStreamCodec.HevcAnnexB, playback.QueueVideo);
        }
        playback.PushVideo(hevc, data, timestamp, dts, Cancellation);
    }

    private void ResetHevc(bool clearParameters, bool drain = false)
    {
        using var previous = hevc;
        hevc = null;
        if (clearParameters)
            Array.Fill(hevcParameters, []);
        if (drain) playback.DrainVideo(previous, Cancellation);
    }

    private void ResetTimeline()
    {
        avcRecovery.Interrupt();
        ResetHevc(clearParameters: true);
        audio.Reset();
        playback.Clear();
    }

    public void Dispose()
    {
        using (avc)
        using (hevc)
        {
            audio.Dispose();
        }
    }
}
