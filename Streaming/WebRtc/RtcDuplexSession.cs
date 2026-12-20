using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Channels;
using HaishinKit.Codecs;
using static HaishinKit.Streaming.WebRtc.DataChannel;

namespace HaishinKit.Streaming.WebRtc;

/// <summary>
/// A single WebRTC call with bidirectional Opus and an ordered, reliable text data channel.
/// Register the HaishinKit.Codecs.Opus package before starting duplex audio.
/// The host supplies signaling and routes the capture and playback audio independently.
/// </summary>
public sealed class RtcDuplexSession
{
    private const int MaxTextBytes = 256 * 1024;
    private const int MaxBufferedTextBytes = 512 * 1024;
    private const int MaxSequenceDropout = 3000;
    private const int MaxSequenceMisorder = 100;
    private readonly object sendGate = new();
    private readonly TaskCompletionSource connected = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource failed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Channel<byte[]> incomingPackets = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(64)
    {
        SingleReader = true,
        FullMode = BoundedChannelFullMode.DropOldest
    });
    private readonly Channel<string> incomingText = Channel.CreateBounded<string>(new BoundedChannelOptions(64)
    {
        FullMode = BoundedChannelFullMode.Wait
    });
    private readonly ChannelMessageCallback onAudio, onText;
    private readonly ChannelClosedCallback onClosed;
    private readonly int audioChannels, audioBitrate;
    private AudioCodec? encoder;
    private int audioTrack, dataChannel;
    private uint nextAudioTimestamp;
    private int used, readingAudio;

    /// <param name="audioChannels">The number of channels in outgoing PCM, one or two.</param>
    /// <param name="audioBitrate">The outgoing Opus bitrate in bits per second.</param>
    public RtcDuplexSession(int audioChannels = 1, int audioBitrate = 64_000)
    {
        if (audioChannels is not (1 or 2))
            throw new ArgumentOutOfRangeException(nameof(audioChannels));
        ArgumentOutOfRangeException.ThrowIfLessThan(audioBitrate, 500);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(audioBitrate, 512_000);
        this.audioChannels = audioChannels;
        this.audioBitrate = audioBitrate;
        onAudio = (_, data, size, _) =>
        {
            // Bound the copy before crossing from the libdatachannel callback.
            if (size is >= 13 and <= ushort.MaxValue && data != 0)
            {
                var packet = new byte[size];
                Marshal.Copy(data, packet, 0, size);
                incomingPackets.Writer.TryWrite(packet);
            }
        };
        onText = (_, data, size, _) =>
        {
            // libdatachannel signals UTF-8 text by a negative size including its terminating NUL.
            if (size >= 0 || data == 0)
                return;
            if (size < -(MaxTextBytes + 1) ||
                !incomingText.Writer.TryWrite(Marshal.PtrToStringUTF8(data, -size - 1) ?? ""))
                failed.TrySetException(new IOException("The duplex text message or receive queue limit was exceeded."));
        };
        onClosed = (_, _) => failed.TrySetException(new IOException("A duplex channel closed."));
    }

    /// <summary>Completes after the audio track and text channel have opened.</summary>
    public Task Connected => connected.Task;

    /// <summary>
    /// Exchanges a complete local SDP offer for the application's remote answer and runs until
    /// cancellation or failure. Create a new instance for each call. Consume both incoming streams
    /// during the call. Playback frames are stereo 48 kHz PCM16.
    /// </summary>
    public async Task RunAsync(string dataChannelLabel, Func<string, CancellationToken, Task<string>> exchange,
        IReadOnlyList<string>? iceServers = null, TimeSpan? timeout = null, CancellationToken cancellation = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataChannelLabel);
        if (dataChannelLabel.Contains('\0') || Encoding.UTF8.GetByteCount(dataChannelLabel) > ushort.MaxValue)
            throw new ArgumentException("The data channel label must fit in an SCTP channel open message.", nameof(dataChannelLabel));
        ArgumentNullException.ThrowIfNull(exchange);
        TimeSpan connectTimeout = timeout ?? TimeSpan.FromSeconds(30);
        if (connectTimeout <= TimeSpan.Zero || connectTimeout.TotalMilliseconds > uint.MaxValue - 1)
            throw new ArgumentOutOfRangeException(nameof(timeout));
        if (Interlocked.Exchange(ref used, 1) != 0)
            throw new InvalidOperationException("Create a new duplex session for each call.");

        Exception? failure = null;
        try
        {
            cancellation.ThrowIfCancellationRequested();
            // Capture, playback and disposal may run on different threads. Keep the duplex
            // session on libopus, since application factories may require thread affinity.
            using var sendEncoder = AudioCodec.CreateEncoder(AudioStreamCodec.Opus, new(48_000, audioChannels, audioBitrate),
                factoryIdentifier: AudioCodecRegistry.OpusIdentifier);
            var format = sendEncoder.GetStreamFormat();
            if (format.Codec != AudioStreamCodec.Opus || format.SampleRate != 48_000 ||
                format.Channels != audioChannels || sendEncoder.SamplesPerFrame != 960)
                throw new NotSupportedException("WebRTC duplex audio requires 20 ms Opus frames at 48 kHz.");
            using var peer = new WebRtcPeer(iceServers ?? []);
            int track = peer.AddTrack(video: false, send: true, "haishinkit", audioChannels: audioChannels,
                duplexAudio: true);
            int channel = peer.CreateDataChannel(dataChannelLabel);
            try
            {
                Check(rtcSetMessageCallback(track, onAudio), "register duplex audio callback");
                Check(rtcSetMessageCallback(channel, onText), "register duplex text callback");
                Check(rtcSetClosedCallback(channel, onClosed), "register duplex channel close callback");
                Check(rtcSetClosedCallback(track, onClosed), "register duplex audio close callback");
                using var opening = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
                opening.CancelAfter(connectTimeout);
                Task handshake = peer.ConnectDuplexAsync(exchange, track, channel, opening.Token);
                try
                {
                    Task first = await Task.WhenAny(handshake, failed.Task).ConfigureAwait(false);
                    await first.ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancellation.IsCancellationRequested && opening.IsCancellationRequested)
                {
                    throw new TimeoutException("The WebRTC duplex session did not open before its timeout.");
                }
                finally
                {
                    opening.Cancel();
                    if (!handshake.IsCompleted)
                    {
                        // Do not race an in-flight native SDP operation with peer disposal.
                        await handshake.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                    }
                }

                lock (sendGate)
                {
                    encoder = sendEncoder;
                    audioTrack = track;
                    dataChannel = channel;
                }
                connected.TrySetResult();
                Task ended = await Task.WhenAny(peer.Completion, failed.Task).WaitAsync(cancellation).ConfigureAwait(false);
                await ended.ConfigureAwait(false);
            }
            finally
            {
                lock (sendGate)
                    encoder = null;
                rtcDeleteDataChannel(channel);
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            connected.TrySetCanceled(cancellation);
            throw;
        }
        catch (Exception error)
        {
            failure = error;
            connected.TrySetException(error);
            throw;
        }
        finally
        {
            incomingText.Writer.TryComplete(failure);
            incomingPackets.Writer.TryComplete(failure);
            // Keep native callback delegates rooted until both peer and its channel have been deleted.
            GC.KeepAlive(onAudio);
            GC.KeepAlive(onText);
            GC.KeepAlive(onClosed);
            _ = connected.Task.Exception;
            _ = failed.Task.Exception;
        }
    }

    /// <summary>Sends one 20 ms frame of interleaved 48 kHz PCM16 after <see cref="Connected"/>.</summary>
    public bool SendAudio(ReadOnlySpan<short> pcm)
    {
        lock (sendGate)
        {
            if (encoder is null)
                throw new InvalidOperationException("The duplex session is not connected.");
            ReadOnlySpan<byte> packet = encoder.BufferedEncoder is { } buffered
                ? buffered.EncodeBorrowed(pcm).Span : encoder.Encode(pcm);
            bool sent = WebRtcPeer.Send(audioTrack, packet, nextAudioTimestamp);
            nextAudioTimestamp = unchecked(nextAudioTimestamp + (uint)encoder.SamplesPerFrame);
            return sent;
        }
    }

    /// <summary>
    /// Sends a nonempty, ordered, reliable UTF-8 text message after <see cref="Connected"/>.
    /// Returns false when the native send queue is full. Retry the same message later.
    /// </summary>
    public unsafe bool SendText(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        // Empty messages do not contribute to the native buffered-byte counter.
        if (text.Length == 0 || text.Contains('\0') || Encoding.UTF8.GetByteCount(text) > MaxTextBytes)
            throw new ArgumentException("Text must be nonempty, fit the message limit, and cannot contain NUL.", nameof(text));
        byte[] utf8 = Encoding.UTF8.GetBytes(text + '\0');
        lock (sendGate)
        {
            if (encoder is null || !rtcIsOpen(dataChannel))
                throw new InvalidOperationException("The duplex session is not connected.");
            int maxSize = Check(rtcMaxMessageSize(dataChannel), "read data channel message limit");
            if (maxSize > 0 && utf8.Length - 1 > maxSize)
                throw new ArgumentException("Text exceeds the negotiated message size.", nameof(text));
            int buffered = Check(rtcGetBufferedAmount(dataChannel), "read buffered data channel bytes");
            if (buffered > MaxBufferedTextBytes - (utf8.Length - 1))
                return false;
            fixed (byte* data = utf8)
                Check(rtcSendMessage(dataChannel, data, -1), "send duplex text");
            return true;
        }
    }

    /// <summary>Reads ordered text messages from the remote peer.</summary>
    public IAsyncEnumerable<string> ReadTextAsync(CancellationToken cancellation = default) =>
        incomingText.Reader.ReadAllAsync(cancellation);

    /// <summary>Reads incoming frames of interleaved stereo 48 kHz PCM16 for playback.</summary>
    public async IAsyncEnumerable<short[]> ReadAudioAsync(
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellation = default)
    {
        if (Interlocked.Exchange(ref readingAudio, 1) != 0)
            throw new InvalidOperationException("Only one consumer can read incoming duplex audio.");
        try
        {
            using var decoder = AudioCodec.CreateDecoder(AudioStreamCodec.Opus, AudioCodecRegistry.Shared,
                AudioCodecRegistry.OpusIdentifier);
            ushort latestSequence = 0;
            uint? currentSource = null;
            (uint Source, ushort Sequence, byte[] Packet, int Offset, int Length)? candidate = null;
            await foreach (byte[] packet in incomingPackets.Reader.ReadAllAsync(cancellation).ConfigureAwait(false))
            {
                if (!TryOpusPayload(packet, out int offset, out int length))
                    continue;

                ushort sequence = BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(2));
                uint source = BinaryPrimitives.ReadUInt32BigEndian(packet.AsSpan(8));
                if (currentSource == source)
                {
                    int delta = unchecked((ushort)(sequence - latestSequence));
                    if (delta == 0 || delta > ushort.MaxValue - MaxSequenceMisorder)
                        continue;
                    if (delta < MaxSequenceDropout)
                    {
                        latestSequence = sequence;
                        if (candidate?.Source == source)
                            candidate = null;
                        if (decoder.DecodePlaybackOnly(packet.AsSpan(offset, length)) is { } continuingFrame)
                            yield return continuingFrame;
                        continue;
                    }
                }

                if (currentSource is not null)
                {
                    // A different SSRC or a large same-source sequence jump needs
                    // two consecutive packets. One delayed packet cannot reset playback.
                    if (candidate is not { } first || first.Source != source ||
                        unchecked((ushort)(first.Sequence + 1)) != sequence)
                    {
                        candidate = (source, sequence, packet, offset, length);
                        continue;
                    }

                    decoder.Reset();
                    candidate = null;
                    if (decoder.DecodePlaybackOnly(first.Packet.AsSpan(first.Offset, first.Length)) is { } firstFrame)
                        yield return firstFrame;
                }

                currentSource = source;
                latestSequence = sequence;
                if (decoder.DecodePlaybackOnly(packet.AsSpan(offset, length)) is { } frame)
                    yield return frame;
            }
        }
        finally
        {
            Volatile.Write(ref readingAudio, 0);
        }
    }

    private static bool TryOpusPayload(ReadOnlySpan<byte> rtp, out int offset, out int length)
    {
        offset = length = 0;
        if (rtp.Length < 13 || rtp[0] >> 6 != 2 || (rtp[1] & 0x7f) != 111)
            return false;
        offset = 12 + 4 * (rtp[0] & 0x0f);
        if (offset >= rtp.Length)
            return false;
        if ((rtp[0] & 0x10) != 0)
        {
            if (rtp.Length - offset < 4)
                return false;
            offset += 4 + 4 * BinaryPrimitives.ReadUInt16BigEndian(rtp[(offset + 2)..]);
        }
        int padding = (rtp[0] & 0x20) != 0 ? rtp[^1] : 0;
        if ((rtp[0] & 0x20) != 0 && padding == 0)
            return false;
        length = rtp.Length - offset - padding;
        return length > 0;
    }
}
