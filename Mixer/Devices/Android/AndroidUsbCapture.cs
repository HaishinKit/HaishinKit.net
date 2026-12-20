using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using System.Security.Cryptography;
using HaishinKit.Mixer.Screens;
using HaishinKit.Streaming;
using Decoder = HaishinKit.Codecs.VideoCodec;

namespace HaishinKit.Mixer.Devices.Android;

/// <summary>One capture session for a USB Android device using a locally running ADB server.</summary>
public sealed class AndroidUsbCapture : IAsyncDisposable
{
    private readonly int adbPort;
    private readonly string? decoderFactory;

    public AndroidUsbCapture(string? decoderFactory = null) : this(5037, decoderFactory) { }

    internal AndroidUsbCapture(int adbPort, string? decoderFactory = null)
    {
        this.adbPort = adbPort;
        this.decoderFactory = decoderFactory;
    }

    public static Task<AndroidDevice[]> ListDevicesAsync(CancellationToken cancellationToken = default) =>
        AndroidAdb.DevicesAsync(cancellationToken);

    public const string ServerVersion = "5.0.1";
    private const string ServerHash = "764EB6F79811D5211FE9DF341120882BA9994C7A61B897D7BF3FB662E53BC536";
    private const ulong SessionFlag = 1UL << 63;
    private const ulong ConfigFlag = 1UL << 62;
    private const int MaxPacket = 8 * 1024 * 1024;
    private const string PcmFormat = "48 kHz / PCM";
    private readonly CancellationTokenSource stop = new();
    private readonly object lifecycleGate = new();
    private bool stopping;
    private readonly PcmBuffer pcm = new();
    private ScreenFrame? frame;
    private string status = "Connecting over USB…";
    private string audioStatus = "";
    private Task? worker;
    public string Status => Volatile.Read(ref status);
    public string AudioStatus
    {
        get
        {
            string current = Volatile.Read(ref audioStatus);
            return current == PcmFormat && !pcm.Receiving
                ? "Device audio has stopped arriving." : current;
        }
    }
    public ulong Transport { get; private set; }

    public bool Finished => Volatile.Read(ref worker)?.IsCompleted == true;
    public Task Completion => Volatile.Read(ref worker) ?? Task.CompletedTask;

    /// <summary>Begins capture with a verified server. A session can only be started once.</summary>
    public void Start(AndroidDevice device, AndroidUsbServer server, bool audio) =>
        StartVerified(device, server.Bytes, audio);

    internal void StartVerified(AndroidDevice device, byte[] server, bool audio)
    {
        lock (lifecycleGate)
        {
            if (worker is not null || stopping)
                throw new InvalidOperationException("Android USB capture sessions are single-use.");
            Transport = device.Transport;
            Volatile.Write(ref worker, Task.Run(() => RunAsync(device, server, audio)));
        }
    }

    public async Task StopAsync()
    {
        Task? running;
        lock (lifecycleGate)
        {
            stopping = true;
            running = worker;
        }
        await stop.CancelAsync().ConfigureAwait(false);
        if (running is not null)
            await running.ConfigureAwait(false);
        Volatile.Write(ref status, "Stopped");
    }

    public ScreenFrame? GetVideo(long _) => Volatile.Read(ref frame);
    public ScreenAudioSource CreateAudio() => pcm.CreateReader();

    public async ValueTask DisposeAsync() => await StopAsync().ConfigureAwait(false);

    /// <summary>Reads and verifies the pinned scrcpy-server without installing it on the host.</summary>
    public static AndroidUsbServer ReadServer(string path)
    {
        using var file = File.OpenRead(path);
        if (file.Length is <= 0 or > 4194304)
            throw new InvalidDataException("Select the official scrcpy-server 5.0.1 file.");
        byte[] bytes = new byte[(int)file.Length];
        file.ReadExactly(bytes);
        if (!Convert.ToHexString(SHA256.HashData(bytes)).Equals(ServerHash, StringComparison.Ordinal))
            throw new InvalidDataException("Select the official scrcpy-server 5.0.1 file.");
        return new AndroidUsbServer(bytes);
    }

    public sealed class AndroidUsbServer
    {
        internal readonly byte[] Bytes;
        internal AndroidUsbServer(byte[] bytes) => Bytes = bytes;
    }

    private async Task RunAsync(AndroidDevice device, byte[] bytes, bool audio)
    {
        var token = stop.Token;
        string scid = RandomNumberGenerator.GetInt32(1, int.MaxValue).ToString("x8");
        string path = "/data/local/tmp/haishinstudio-" + scid + ".jar";
        bool pushed = false;
        try
        {
            var devices = await AndroidAdb.DevicesAsync(token, adbPort);
            if (!devices.Any(current => current.Transport == device.Transport && current.Serial == device.Serial && current.Authorized))
                throw new IOException("The selected Android USB device is no longer connected.");
            pushed = true;
            await AndroidAdb.PushAsync(device.Transport, path, bytes, token, adbPort);
            string command = $"CLASSPATH={path} app_process / com.genymobile.scrcpy.Server {ServerVersion} scid={scid}" +
                " tunnel_forward=true control=false audio_codec=raw audio_source=output video_codec=h264" +
                " video_bit_rate=8000000 max_size=1920 max_fps=30 send_device_meta=false clipboard_autosync=false" +
                " cleanup=true log_level=error audio=" + (audio ? "true" : "false");
            using var shell = await AndroidAdb.OpenAsync(device.Transport, "shell:" + command, token, adbPort);
            using var connection = AndroidAdb.Deadline(token, 12);
            var shellTask = shell.CopyToAsync(Stream.Null, token);
            try
            {
                using var video = await ConnectVideoAsync(device.Transport, "localabstract:scrcpy_" + scid, connection.Token);
                using var audioStream = audio
                    ? await AndroidAdb.OpenAsync(device.Transport, "localabstract:scrcpy_" + scid, connection.Token, adbPort) : null;
                using var audioStop = CancellationTokenSource.CreateLinkedTokenSource(token);
                var sound = audioStream is null ? Task.CompletedTask : ReadAudioAsync(audioStream, audioStop.Token);
                try { await Task.Run(() => ReadVideo(video, token), token); }
                finally
                {
                    await audioStop.CancelAsync();
                    await sound;
                }
            }
            finally
            {
                shell.Close();
                try { await shellTask; }
                catch (Exception error) when (error is IOException or OperationCanceledException or ObjectDisposedException) { }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            Volatile.Write(ref status, "Stopped");
        }
        catch (Exception error) when (error is IOException or InvalidDataException or SocketException or OperationCanceledException
            or System.Runtime.InteropServices.COMException or InvalidOperationException or NotSupportedException or OverflowException
            or DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            Volatile.Write(ref status, error is InvalidDataException ? error.Message :
                "Android USB capture ended. Check the cable and USB debugging.");
        }
        finally
        {
            Volatile.Write(ref frame, null);
            Volatile.Write(ref audioStatus, string.Empty);
            pcm.Clear();
            if (pushed)
            {
                using var cleanup = AndroidAdb.Deadline(CancellationToken.None, 3);
                try
                {
                    using var remove = await AndroidAdb.OpenAsync(device.Transport, "shell:rm -f " + path, cleanup.Token, adbPort);
                    await remove.CopyToAsync(Stream.Null, cleanup.Token);
                }
                catch (Exception error) when (error is IOException or SocketException or OperationCanceledException) { }
            }
        }
    }

    private async Task<NetworkStream> ConnectVideoAsync(ulong transport, string service, CancellationToken token)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            NetworkStream? candidate = null;
            try
            {
                candidate = await AndroidAdb.OpenAsync(transport, service, token, adbPort);
                using var wait = AndroidAdb.Deadline(token, 1);
                if ((await AndroidAdb.ReadAsync(candidate, 1, wait.Token))[0] != 0)
                    throw new InvalidDataException("Invalid scrcpy dummy byte.");
                return candidate;
            }
            catch (Exception error) when (error is IOException or SocketException or OperationCanceledException)
            {
                candidate?.Dispose();
                await Task.Delay(75, token);
            }
            catch { candidate?.Dispose(); throw; }
        }
    }

    private void ReadVideo(Stream stream, CancellationToken token)
    {
        using var initial = AndroidAdb.Deadline(token, 8);
        byte[] codec = Read(4, initial.Token);
        if (!"h264"u8.SequenceEqual(codec))
            throw new InvalidDataException("Unsupported scrcpy video codec.");
        bool hasFrame = false;
        using var decoder = Decoder.CreateDecoder(VideoStreamCodec.H264AnnexB, (decoded, _, _) =>
        {
            if (decoded.Width <= 4096 && decoded.Height <= 4096 && (long)decoded.Width * decoded.Height <= 8388608)
            {
                hasFrame = true;
                initial.CancelAfter(Timeout.Infinite);
                Volatile.Write(ref frame, decoded);
                Volatile.Write(ref status, $"{decoded.Width} × {decoded.Height}");
            }
        }, factoryIdentifier: decoderFactory);
        byte[]? config = null;
        ulong? epoch = null;
        while (!token.IsCancellationRequested)
        {
            var inputToken = hasFrame ? token : initial.Token;
            byte first = Read(1, inputToken)[0];
            using var deadline = AndroidAdb.Deadline(inputToken, 8);
            byte[] header = new byte[12];
            header[0] = first;
            Read(11, deadline.Token).CopyTo(header, 1);
            ulong flags = BinaryPrimitives.ReadUInt64BigEndian(header);
            if ((flags & SessionFlag) != 0)
            {
                uint width = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(4));
                uint height = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(8));
                if (width is 0 or > 4096 || height is 0 or > 4096 || (long)width * height > 8388608)
                    throw new InvalidDataException("Unsupported Android video dimensions.");
                if (hasFrame)
                {
                    hasFrame = false;
                    initial.CancelAfter(TimeSpan.FromSeconds(8));
                    Volatile.Write(ref frame, null);
                    Volatile.Write(ref status, "Connecting over USB…");
                }
                decoder.Reset();
                config = null;
                continue;
            }
            int size = PacketSize(header, MaxPacket);
            byte[] data = Read(size, deadline.Token);
            if ((flags & ConfigFlag) != 0)
            {
                config = data;
                continue;
            }
            ulong pts = flags & ((1UL << 61) - 1);
            epoch ??= pts;
            var time = TimeSpan.FromMicroseconds(pts >= epoch.Value ? pts - epoch.Value : 0);
            if (config is not null)
            {
                byte[] composite = new byte[config.Length + data.Length];
                config.CopyTo(composite, 0);
                data.CopyTo(composite, config.Length);
                config = null;
                data = composite;
            }
            decoder.Push(data, time);
        }

        byte[] Read(int count, CancellationToken cancellation) =>
            AndroidAdb.ReadAsync(stream, count, cancellation).GetAwaiter().GetResult();
    }

    private async Task ReadAudioAsync(Stream stream, CancellationToken token)
    {
        try
        {
            using var initial = AndroidAdb.Deadline(token, 8);
            byte[] codec = await AndroidAdb.ReadAsync(stream, 4, initial.Token);
            if (!new byte[] { 0, 0x72, 0x61, 0x77 }.SequenceEqual(codec))
                throw new InvalidDataException("Android system audio unavailable.");
            Volatile.Write(ref audioStatus, "Waiting for device audio…");
            while (!token.IsCancellationRequested)
            {
                byte[] prefix = await AndroidAdb.ReadAsync(stream, 1, token);
                using var deadline = AndroidAdb.Deadline(token, 8);
                byte[] header = new byte[12];
                header[0] = prefix[0];
                (await AndroidAdb.ReadAsync(stream, 11, deadline.Token)).CopyTo(header, 1);
                int size = PacketSize(header, 65536);
                if (size % 4 != 0 || (header[0] & 0xc0) != 0)
                    throw new InvalidDataException("Invalid Android PCM packet.");
                pcm.Append(await AndroidAdb.ReadAsync(stream, size, deadline.Token));
                Volatile.Write(ref audioStatus, PcmFormat);
            }
        }
        catch (Exception error) when (error is IOException or InvalidDataException or OperationCanceledException)
        {
            if (!token.IsCancellationRequested)
                Volatile.Write(ref audioStatus, "Device audio is unavailable.");
        }
        finally
        {
            pcm.Clear();
            stream.Dispose();
        }
    }

    private static int PacketSize(byte[] header, int limit)
    {
        uint size = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(8));
        return size is > 0 && size <= limit ? (int)size : throw new InvalidDataException("Invalid scrcpy packet size.");
    }

    private sealed class PcmBuffer
    {
        private static readonly TimeSpan FreshnessLimit = TimeSpan.FromSeconds(1);
        private readonly short[] ring = new short[48000];
        private long end;
        private long first;
        private long lastReceived;

        public bool Receiving
        {
            get
            {
                lock (ring)
                    return first != end && Stopwatch.GetElapsedTime(lastReceived) <= FreshnessLimit;
            }
        }

        public void Append(byte[] bytes)
        {
            lock (ring)
            {
                if (Stopwatch.GetElapsedTime(lastReceived) > FreshnessLimit)
                    first = end;
                for (int i = 0; i < bytes.Length; i += 2)
                    ring[end++ % ring.Length] = BinaryPrimitives.ReadInt16LittleEndian(bytes.AsSpan(i));
                first = Math.Max(first, end - ring.Length);
                lastReceived = Stopwatch.GetTimestamp();
            }
        }

        public void Clear()
        {
            lock (ring)
                first = end;
        }

        public ScreenAudioSource CreateReader()
        {
            long cursor;
            lock (ring)
                cursor = end;
            long nextSample = -1;
            return (firstSample, count) =>
            {
                lock (ring)
                {
                    if (nextSample >= 0 && firstSample != nextSample)
                        cursor = end;
                    nextSample = firstSample + count;
                    if (first == end || Stopwatch.GetElapsedTime(lastReceived) > FreshnessLimit)
                        return null;
                    int requested = checked(count * 2);
                    if (cursor < first || end - cursor > 19200)
                        cursor = end;
                    if (cursor >= end)
                        return null;
                    short[] samples = new short[requested];
                    int copied = (int)Math.Min(requested, end - cursor);
                    for (int i = 0; i < copied; i++)
                        samples[i] = ring[cursor++ % ring.Length];
                    return new ScreenAudioFrame(samples, 2);
                }
            };
        }
    }
}
