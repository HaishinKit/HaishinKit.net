using System.Diagnostics;
using System.Net.Sockets;
using System.Windows.Input;
using HaishinKit.Codecs;
using HaishinKit.Mixer.Devices;
using HaishinKit.Mixer.Screens;
using HaishinKit.Streaming;

namespace RtmpMonitor;

internal sealed class PlaybackViewModel : ObservableObject
{
    private readonly Func<string, bool> isPublishing;
    private readonly Action<string> report;
    private CancellationTokenSource? stop;
    private Task playing = Task.CompletedTask;
    private PlaybackReceiver? receiver;
    internal Action<ScreenAudioFrame>? ObserveAudio { get; set; }
    internal VideoCodecRegistry? VideoCodecs { get; set; }

    public PlaybackViewModel(Func<string, bool> isPublishing, Action<string> report)
    {
        this.isPublishing = isPublishing;
        this.report = report;
        ToggleCommand = new RelayCommand(Toggle);
        RefreshSpeakersCommand = new RelayCommand(() => _ = RefreshSpeakersAsync());
    }

    public ICommand ToggleCommand { get; }
    public string Url
    {
        get;
        set
        {
            if (IsActive) return;
            Mode = 0;
            if (!Set(ref field, value ?? "")) return;
            Bearer = ""; // Editing the endpoint must never forward a token to a new host.
            Raise(nameof(Whep));
            Raise(nameof(CanUseNvdec));
        }
    } = "rtmp://127.0.0.1/live/debug";
    public string[] Modes { get; } = ["URL から視聴", "RTMP ローカル待ち受け", "SRT 待ち受け"];
    public bool Listen => Mode != 0;
    public string ListenerHint => Mode == 1 ? "この PC のみ。ポートは 1024～65535 です。" : "全ネットワークで送信元 1 台からの接続を待ちます。";
    public int Mode
    {
        get;
        set
        {
            if (IsActive || value < 0 || !Set(ref field, value)) return;
            ListenPort = value == 1 ? "1935" : "9000";
            Raise(nameof(Listen));
            Raise(nameof(ListenerHint));
            Raise(nameof(Whep));
            Raise(nameof(CanUseNvdec));
            Raise(nameof(ToggleLabel));
        }
    }
    public string ListenPort { get; set => Set(ref field, value); } = "9000";
    public bool Whep => !Listen && Uri.TryCreate(Url.Trim(), UriKind.Absolute, out var uri) &&
        uri.Scheme is "http" or "https";
    public string[] Codecs { get; } = ["H.264", "VP8", "VP9"];
    public int CodecIndex { get; set => Set(ref field, value); }
    public string Bearer { get; set => Set(ref field, value); } = "";
    public bool CanUseNvdec => SampleArguments.SupportsNvdec && (Mode == 1 || !Listen &&
        (Url.TrimStart().StartsWith("rtmp:", StringComparison.OrdinalIgnoreCase) ||
         Url.TrimStart().StartsWith("rtmps:", StringComparison.OrdinalIgnoreCase)));
    public bool Nvdec { get; set => Set(ref field, value); }
    public bool UsingNvdec { get; private set; }
    public int BoundPort { get; private set => Set(ref field, value); }
    public long VideoFrames => receiver?.VideoFrames ?? 0;
    public int Peak { get; private set; }
    public double Meter { get; private set => Set(ref field, value); }
    public string Db { get; private set => Set(ref field, value); } = "−∞ dBFS";
    public bool HasSpeakerPicker => !OperatingSystem.IsWindows();
    public bool Scanning { get; private set => Set(ref field, value); }
    public ICommand RefreshSpeakersCommand { get; }
    public MediaDevice[] Speakers { get; private set => Set(ref field, value); } = [];
    public MediaDevice? Speaker
    {
        get;
        set
        {
            if (!HasSpeakerPicker) return;
            if (Set(ref field, value) && receiver != null) receiver.Speaker = value;
        }
    } = OperatingSystem.IsWindows() ? new("default", "既定の出力", MediaDeviceKind.Speaker) : null;

    public async Task RefreshSpeakersAsync()
    {
        if (!HasSpeakerPicker || Scanning) return;
        Scanning = true;
        try
        {
            if (OperatingSystem.IsMacOS())
                ApplySpeakerScan(await Task.Run(MediaDevices.DiscoverEndpoints));
            else
                ApplySpeakers(await Task.Run(MediaDevices.ListDevices));
        }
        catch (Exception) { report("音声出力を取得できません。"); }
        finally { Scanning = false; }
    }

    internal int SpeakerLossVersion { get; private set; }

    internal void ApplySpeakerScan(MediaDeviceDiscoveryResult scan)
    {
        // A failed CoreAudio query does not establish that the selected output disappeared.
        if (scan.GetStatus(MediaDeviceKind.Speaker) == MediaDeviceDiscoveryStatus.Unavailable)
        {
            report("音声出力を取得できません。");
            return;
        }
        ApplySpeakers(scan.Devices);
    }

    internal void ApplySpeakers(IReadOnlyList<MediaDevice> devices)
    {
        var previous = Speaker;
        var choices = devices.Where(d => d.Kind == MediaDeviceKind.Speaker).ToList();
        if (MediaDevices.GetDefaultSpeaker(devices) is { } system)
            choices.Insert(0, system with { Name = "既定の出力" });
        var selected = choices.FirstOrDefault(d => d.Id == previous?.Id);
        if (previous != null && selected == null)
        {
            SpeakerLossVersion++;
            Muted = true;
            report("音声出力が見つからないためミュートしました。出力先を確認してください。");
        }
        Speakers = choices.ToArray();
        Speaker = selected ?? Speakers.FirstOrDefault();
    }

    public bool Muted
    {
        get;
        set
        {
            if (!Set(ref field, value)) return;
            if (receiver != null) receiver.Muted = value;
        }
    }
    public bool IsActive { get; private set { Set(ref field, value); Raise(nameof(ToggleLabel)); } }
    public bool Stopping { get; private set => Set(ref field, value); }
    public bool HasMedia { get; private set { Set(ref field, value); Raise(nameof(ToggleLabel)); } }
    internal bool LinkedPublisher { get; set { if (Set(ref field, value)) Raise(nameof(ToggleLabel)); } }
    public string ToggleLabel => !IsActive ? Listen ? "待ち受け開始" : "視聴開始" :
        LinkedPublisher ? "送受信を停止" : HasMedia ? "視聴停止" : "キャンセル";
    public string Status { get; private set => Set(ref field, value); } = "停止中";
    public string Hint { get; private set => Set(ref field, value); } = "視聴する映像を選択";
    public string Metrics { get; private set => Set(ref field, value); } = "— kbps   ·   — MB";
    public string Transport { get; private set => Set(ref field, value); } = "";
    public string AudioState { get; private set => Set(ref field, value); } = "";
    public ScreenFrame? Frame
    {
        get;
        private set
        {
            if (ReferenceEquals(field, value)) return;
            bool sizeChanged = field?.Width != value?.Width || field?.Height != value?.Height;
            bool hardware = value != null && receiver?.IsHardwareFrame(value) == true;
            bool decoderChanged = hardware != UsingNvdec;
            UsingNvdec = hardware;
            field = value;
            Raise(nameof(Frame));
            if (sizeChanged) { Raise(nameof(Resolution)); Raise(nameof(HasVideo)); }
            if (sizeChanged || decoderChanged) Raise(nameof(VideoInfo));
        }
    }
    public bool HasVideo => Frame != null;
    public string Resolution => Frame == null ? "—" : $"{Frame.Width} × {Frame.Height}";
    public string VideoInfo => HasVideo && CanUseNvdec ? $"{Resolution}  ·  {(UsingNvdec ? "NVDEC" : OperatingSystem.IsWindows() ? "Auto" : "CPU")}" : Resolution;

    private void UpdateMeter(int peak)
    {
        if (Peak == peak) return;
        Peak = peak;
        double level = 20 * Math.Log10(peak / 32768d);
        Meter = Math.Clamp(60 + level, 0, 60);
        Db = peak == 0 ? "−∞ dBFS" : $"{level:F1} dBFS";
    }

    private void Toggle()
    {
        if (IsActive) { _ = StopAsync(); return; }
        string url = Url.Trim();
        if (Listen)
        {
            if (!ushort.TryParse(ListenPort, out var port) || port == 0)
            {
                Status = "受信ポートは 1～65535 で指定してください";
                return;
            }
            if (Mode == 1 && port < 1024) { Status = ListenerHint; return; }
            url = Mode == 1 ? "" : $"srt://:{port}?mode=listener";
        }
        // The SDK also understands hostless SRT listener URLs, which System.Uri rejects.
        else if (!url.StartsWith("srt://", StringComparison.OrdinalIgnoreCase) &&
                 (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
                  uri.Scheme is not ("rtmp" or "rtmps" or "http" or "https")))
        {
            Status = "視聴 URL を確認してください";
            return;
        }
        stop = new CancellationTokenSource();
        if (Speakers.Length == 0) _ = RefreshSpeakersAsync();
        IsActive = true;
        playing = RunAsync(url, stop.Token);
    }

    public Task StopAsync()
    {
        if (stop is { IsCancellationRequested: false })
        {
            Stopping = true;
            Status = "停止処理中";
            stop.Cancel();
        }
        return playing;
    }

    private async Task RunAsync(string url, CancellationToken token)
    {
        bool rtmp = url.StartsWith("rtmp:", StringComparison.OrdinalIgnoreCase) ||
                    url.StartsWith("rtmps:", StringComparison.OrdinalIgnoreCase);
        try
        {
            for (int retry = 0; ; retry++)
            {
                try
                {
                    await WatchAsync(url, token);
                    break;
                }
                catch (Exception ex) when (rtmp && retry < 4 && !token.IsCancellationRequested &&
                    (ex is IOException or SocketException) && !HasMedia && isPublishing(url))
                {
                    Status = Hint = "配信待ち  ·  再接続します";
                    await Task.Delay(900, token);
                }
            }
            Status = "視聴終了";
        }
        catch (Exception) when (token.IsCancellationRequested) { Status = "停止中"; }
        catch (OperationCanceledException) { Status = "接続タイムアウト"; }
        catch (Exception ex) when (Mode == 1 && BoundPort == 0 && ex is IOException or SocketException)
        {
            Status = $"ポート {ListenPort} で待ち受けできません。「視聴」で受信ポートを変更してください。";
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException)
        {
            Status = "視聴 URL と接続設定を確認してください";
        }
        catch (Exception ex) when (ex is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException)
        {
            Status = "受信に必要なネイティブライブラリを確認してください";
        }
        catch (Exception ex) { Status = $"視聴失敗  {ex.GetType().Name}  接続先と配信状態を確認してください"; }
        finally
        {
            receiver = null;
            Frame = null;
            BoundPort = 0;
            UpdateMeter(0);
            Hint = "視聴する映像を選択";
            Metrics = "— kbps   ·   — MB";
            Transport = AudioState = "";
            stop?.Dispose();
            stop = null;
            HasMedia = Stopping = IsActive = false;
            report("視聴  ·  " + Status);
        }
    }

    private async Task WatchAsync(string url, CancellationToken token)
    {
        Status = Hint = "接続中";
        var codec = CodecIndex switch
        {
            1 => VideoStreamCodec.Vp8,
            2 => VideoStreamCodec.Vp9,
            _ => VideoStreamCodec.H264AnnexB
        };
        string? bearer = Whep && !string.IsNullOrEmpty(Bearer) ? Bearer : null;
        var input = receiver = new PlaybackReceiver(VideoCodecs)
        {
            Muted = Muted, Speaker = Speaker, Nvdec = CanUseNvdec && Nvdec, DecodedAudioObserver = ObserveAudio
        };
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        int localPort = Mode == 1 ? int.Parse(ListenPort) : 0;
        var worker = Task.Run(() => input.RunAsync(url, bearer, codec, localPort, lifetime.Token));
        var clock = Stopwatch.StartNew();
        long previousBytes = 0;
        int generation = 0;
        TimeSpan lastProgress = TimeSpan.Zero;
        ConnectionStatistics? previous = null;
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(33));
        try
        {
            while (!worker.IsCompleted && await timer.WaitForNextTickAsync(token))
            {
                int current = input.PublisherGeneration;
                BoundPort = input.BoundPort;
                Frame = input.Latest;
                UpdateMeter(input.TakePeak());
                bool waiting = localPort > 0 && !input.Connected && Frame == null && !input.HasAudio;
                if (waiting || generation != current)
                {
                    generation = current;
                    clock.Restart();
                    if (HasMedia || previous != null)
                    {
                        HasMedia = false;
                        Metrics = "— kbps   ·   — MB";
                        previousBytes = 0;
                        previous = null;
                        lastProgress = TimeSpan.Zero;
                        Transport = AudioState = "";
                    }
                    if (waiting)
                    {
                        if (input.BoundPort != 0) Status = Hint = $"RTMP 受信待ち  ·  {input.BoundPort}";
                        continue;
                    }
                }
                if (!HasMedia && (Frame != null || input.HasAudio))
                {
                    HasMedia = true;
                    report("視聴を開始しました");
                }
                var elapsed = clock.Elapsed;
                var stats = input.Statistics;
                if (stats != null && !ReferenceEquals(stats, previous))
                {
                    previous = stats;
                    long bytes = ShowStatistics(stats, elapsed);
                    if (bytes != previousBytes) lastProgress = elapsed;
                    previousBytes = bytes;
                }
                if (HasMedia)
                {
                    Status = previousBytes > 0 && elapsed - lastProgress >= TimeSpan.FromSeconds(3)
                        ? "受信が途切れています" : Frame == null ? "音声受信中" : "視聴中";
                    AudioState = Muted ? "ミュート中" :
                        !input.SoundAvailable ? "音声出力なし" : "音声出力  ·  48 kHz ステレオ";
                }
                else if (input.Connected) Status = "受信待ち";
                else if (input.BoundPort != 0) Status = $"{(localPort > 0 ? "RTMP" : "SRT")} 受信待ち  ·  {input.BoundPort}";
                Hint = Status;
            }
        }
        finally
        {
            lifetime.Cancel();
            await worker;
        }
    }

    private long ShowStatistics(ConnectionStatistics stats, TimeSpan elapsed)
    {
        Transport = elapsed.ToString(@"hh\:mm\:ss");
        double seconds = stats.IntervalDuration.TotalSeconds;
        double kbps = seconds > 0 ? (stats.Interval.AudioBytes + stats.Interval.VideoBytes) * .008 / seconds : 0;
        long bytes = stats.Total.AudioBytes + stats.Total.VideoBytes;
        if (stats.Srt is { } srt)
        {
            kbps = srt.ReceiveMegabitsPerSecond * 1000;
            bytes = (long)srt.Total.BytesReceived;
            Transport += $"  ·  RTT {srt.RoundTripTime.TotalMilliseconds:F1} ms  ·  損失 {srt.Total.ReceiveLoss}";
        }
        else if (stats.ReceiveQueueDrops is long drops)
            Transport += $"  ·  受信キュー破棄 {drops}";
        Metrics = $"{kbps:N0} kbps  ·  {bytes / 1e6:F2} MB\n映像 {VideoFrames:N0} フレーム  ·  音声 {stats.Total.AudioUnits:N0}";
        return bytes;
    }
}
