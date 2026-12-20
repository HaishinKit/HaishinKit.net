using System.IO;
using System.Threading.Channels;
using HaishinKit.Containers.MpegTs;

namespace HaishinKit.Streaming.Srt;

// OBS MPEG-TS: one Annex B access unit per video PES, one or more ADTS frames per audio PES.
internal sealed class RelayRemuxer
{
    private static readonly int[] Rates = [96000, 88200, 64000, 48000, 44100, 32000, 24000, 22050, 16000, 12000, 11025, 8000, 7350];
    private TransportStreamReader reader = CreateReader();
    private static TransportStreamReader CreateReader()
    {
        var reader = new TransportStreamReader();
        reader.TimelineReset += () => throw new InvalidDataException();
        return reader;
    }
    private readonly Queue<(bool Video, StreamSample Sample)> pending = new();
    private readonly Queue<StreamSample> earlyAudio = new();
    private AudioStreamFormat? audio;
    private TimeSpan? origin;
    private int buffered;

    public async Task PublishAsync(string url, ChannelReader<byte[]> packets,
        Action<SrtRelayState> status, Func<bool> connected, CancellationToken stop)
    {
        using var publisher = new Rtmp.RtmpStreamSession(url);
        bool started = false;
        bool sending = false;
        await foreach (var packet in packets.ReadAllAsync(stop))
        {
            stop.ThrowIfCancellationRequested();
            reader.Push(packet, ReadUnit);
            if (audio == null || origin == null) continue;
            if (!started)
            {
                status(SrtRelayState.Connecting);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
                timeout.CancelAfter(TimeSpan.FromSeconds(10));
                // AVC dimensions and timing are carried in-band by OBS in the SPS.
                var video = new VideoStreamFormat(VideoStreamCodec.H264AnnexB, 0, 0, 0, default);
                await publisher.PublishAsync(new(video, audio), timeout.Token);
                started = true;
                if (connected())
                {
                    reader = CreateReader();
                    origin = null;
                    pending.Clear();
                    earlyAudio.Clear();
                    buffered = 0;
                    status(SrtRelayState.WaitingForKeyFrame);
                    continue;
                }
            }
            if (!sending)
            {
                status(SrtRelayState.PublishingRtmp);
                sending = true;
            }
            if (publisher.Completion.IsCompleted) throw new IOException();
            await DrainAsync();
        }
        if (started)
        {
            reader.Finish(ReadUnit);
            await DrainAsync();
            await publisher.CloseAsync(stop);
        }

        async Task DrainAsync()
        {
            while (pending.TryDequeue(out var item))
            {
                if (item.Video) await publisher.SendVideoAsync(item.Sample, stop);
                else await publisher.SendAudioAsync(item.Sample, stop);
            }
            buffered = 0;
        }
    }

    private void ReadUnit(bool video, ReadOnlySpan<byte> data, TimeSpan? pts, TimeSpan? dts, bool lost)
    {
        if (lost || pts == null || reader.VideoType != 0x1b || reader.AudioType != 0x0f)
            throw new InvalidDataException();
        if (video)
        {
            var decode = dts ?? pts.Value;
            if (origin == null)
            {
                if (!IsStart(data)) return;
                origin = decode;
            }
            buffered += data.Length;
            if (buffered > 16 * 1024 * 1024) throw new InvalidDataException();
            pending.Enqueue((true, new(data.ToArray(), pts.Value - origin.Value, decode - origin.Value)));
            while (earlyAudio.TryDequeue(out var sample))
                QueueAudio(sample);
            return;
        }

        int frame = 0;
        while (!data.IsEmpty)
        {
            if (data.Length < 7 || data[0] != 255 || (data[1] & 0xf6) != 0xf0 ||
                data[2] >> 6 != 1 || (data[6] & 3) != 0) throw new InvalidDataException();
            int index = (data[2] >> 2) & 15;
            int channels = (data[2] & 1) << 2 | data[3] >> 6;
            int header = (data[1] & 1) == 1 ? 7 : 9;
            int size = (data[3] & 3) << 11 | data[4] << 3 | data[5] >> 5;
            if (index >= Rates.Length || channels is < 1 or > 2 || size <= header || size > data.Length)
                throw new InvalidDataException();
            audio ??= new(AudioStreamCodec.AacRaw, Rates[index], channels,
                new byte[] { (byte)(16 | index >> 1), (byte)((index & 1) << 7 | channels << 3) });
            if (audio.SampleRate != Rates[index] || audio.Channels != channels) throw new InvalidDataException();
            var time = pts.Value + TimeSpan.FromTicks(frame++ * 1024L * TimeSpan.TicksPerSecond / audio.SampleRate);
            QueueAudio(new(data[header..size].ToArray(), time));
            data = data[size..];
        }
    }

    private void QueueAudio(StreamSample sample)
    {
        // An unbounded video PES is only emitted at the next video start.
        if (origin == null)
        {
            if (earlyAudio.Count == 64) earlyAudio.Dequeue();
            earlyAudio.Enqueue(sample);
        }
        else if (sample.PresentationTime >= origin.Value)
            pending.Enqueue((false, sample with { PresentationTime = sample.PresentationTime - origin.Value }));
    }

    // Require repeated SPS/PPS at an IDR so a reconnect never publishes a partial GOP.
    private static bool IsStart(ReadOnlySpan<byte> data)
    {
        bool sps = false, pps = false;
        for (int i = 3; i < data.Length; i++)
        {
            if (data[i-3] != 0 || data[i-2] != 0 || data[i-1] != 1) continue;
            switch (data[i] & 31)
            {
                case 7: sps = true; break;
                case 8: pps = true; break;
                case 5: return sps && pps;
            }
        }
        return false;
    }
}
