using System.Windows.Input;
using HaishinKit.Streaming.Rtmp;
using HaishinKit.Streaming;

namespace RtmpMonitor;

internal sealed class OutputViewModel : ObservableObject
{
    private readonly Func<ProgramMixer?> ensurePreview;
    private readonly Func<string, bool> isPublishing;
    private readonly Action<string> report;
    private CancellationTokenSource? stop;
    private Task running = Task.CompletedTask;

    public OutputViewModel(Func<ProgramMixer?> ensurePreview, Func<string, bool> isPublishing,
        Action<string> report, Action<OutputViewModel> remove)
    {
        this.ensurePreview = ensurePreview;
        this.isPublishing = isPublishing;
        this.report = report;
        ToggleCommand = new RelayCommand(Toggle);
        RemoveCommand = new RelayCommand(() => { if (CanRemove && !Active) remove(this); });
    }

    public ICommand ToggleCommand { get; }
    public ICommand RemoveCommand { get; }
    string? localUrl;
    public string Url { get => localUrl ?? field; set { if (!Active) Set(ref field, value ?? ""); } } = "";
    public string Status { get; private set => Set(ref field, value); } = "停止中";
    public bool Active
    {
        get;
        private set
        {
            if (!Set(ref field, value)) return;
            Raise(nameof(ToggleLabel));
        }
    }
    public string ToggleLabel => Active ? "配信停止" : "配信開始";
    public bool IsLive { get; private set => Set(ref field, value); }
    public bool Stopping { get; private set => Set(ref field, value); }
    public bool CanRemove { get; set => Set(ref field, value); } = true;
    public int Attempt { get; private set; }
    internal bool SimulateAudioGap { get; set; }
    internal double BitrateKbps { get; private set; }

    public string[] Codecs { get; } = CodecChoices.VideoNames;
    public string[] AudioCodecs { get; } = CodecChoices.AudioNames;
    public string[] Sizes { get; } = ["ミキサーと同じ", "640 × 360", "1280 × 720", "1920 × 1080"];
    public string[] VideoRates { get; } = ["設定値", "800 kbps", "1800 kbps", "3000 kbps", "5000 kbps"];
    public string[] AudioRates { get; } = ["設定値", "96 kbps", "128 kbps", "160 kbps", "192 kbps"];
    public string[] FrameRates { get; } = ["ミキサーと同じ", "15 fps", "24 fps", "30 fps"];
    public int CodecIndex { get; set => Set(ref field, value); }
    public int AudioCodecIndex { get; set => Set(ref field, value); } = CodecChoices.DefaultAudioIndex;
    public int ResolutionIndex { get; set => Set(ref field, value); }
    public int BitrateIndex { get; set => Set(ref field, value); }
    public int AudioRateIndex { get; set => Set(ref field, value); }
    public int FpsIndex { get; set => Set(ref field, value); }
    public bool ChooseAudio => true;

    public bool Matches(string url)
    {
        if (!Active) return false;
        if (RtmpPublisher.TryGetDestination(url, out var a) && RtmpPublisher.TryGetDestination(Url.Trim(), out var b))
            return StreamKey(a) == StreamKey(b);
        return Url.Trim() == url.Trim();

        // Match the application and decoded stream name used by RtmpPublisher.OpenAsync.
        static (string Server, string App, string Name) StreamKey(string destination)
        {
            var uri = new Uri(destination);
            var path = uri.AbsolutePath.Trim('/');
            int separator = path.LastIndexOf('/');
            return (uri.GetLeftPart(UriPartial.Authority), path[..separator], Uri.UnescapeDataString(path[(separator + 1)..]));
        }
    }

    private void Toggle()
    {
        if (Active) { _ = StopAsync(); return; }
        Start(Url.Trim());
    }

    internal void StartLocal(int port) => Start($"rtmp://127.0.0.1:{port}/live/test", local: true);

    private void Start(string url, bool local = false)
    {
        if (Active) return;
        if (!CodecChoices.TryGet(CodecIndex, AudioCodecIndex, out var video, out var audio))
        { Status = "映像・音声コーデックを選択してください"; return; }
        var address = url.StartsWith("srt://:", StringComparison.OrdinalIgnoreCase) &&
            HaishinKit.Streaming.Srt.SrtStreamSession.TryGetDestination(url, out var listener) ? listener : url;
        if (!Uri.TryCreate(address, UriKind.Absolute, out var endpoint) ||
            endpoint.Scheme is not ("rtmp" or "rtmps" or "srt" or "http" or "https"))
        {
            Status = "RTMP(S)・SRT・WHIP の URL を指定してください";
            return;
        }
        if (endpoint.Scheme is "rtmp" or "rtmps" && !RtmpPublisher.TryGetDestination(url, out _))
        {
            Status = "URL を確認してください。外部 RTMP 配信には TLS が必要です";
            return;
        }
        if (isPublishing(url)) { Status = "この URL は配信中です"; return; }
        bool whip = endpoint.Scheme is "http" or "https";
        if (whip && (video != VideoStreamCodec.H264AnnexB || audio != AudioStreamCodec.Opus))
        {
            Status = "WHIP は H.264 と Opus を選択してください";
            return;
        }
        if (endpoint.Scheme == "srt" && video is VideoStreamCodec.Av1 or VideoStreamCodec.Vp8 or VideoStreamCodec.Vp9) { Status = "SRT は H.264 または HEVC を選択してください"; return; }
        if (ensurePreview() is not { } program) return;
        var defaults = program.Format;
        var (width, height) = ResolutionIndex switch
        {
            1 => (640, 360), 2 => (1280, 720), 3 => (1920, 1080),
            _ => (defaults.Width, defaults.Height)
        };
        var format = new ProgramFormat(width, height,
            FpsIndex switch { 1 => 15, 2 => 24, 3 => 30, _ => defaults.FrameRate },
            BitrateIndex switch { 1 => 800000, 2 => 1800000, 3 => 3000000, 4 => 5000000, _ => defaults.VideoBitrate },
            AudioRateIndex switch { 1 => 96000, 2 => 128000, 3 => 160000, 4 => 192000, _ => defaults.AudioBitrate });
        running = RunAsync(program, new Publisher(url, format, video, audio, SimulateAudioGap), endpoint.Scheme, local);
    }

    public Task StopAsync()
    {
        if (stop != null && !Stopping)
        {
            Stopping = true;
            Status = "停止中…";
            stop.Cancel();
        }
        return running;
    }

    private async Task RunAsync(ProgramMixer program, Publisher publisher, string scheme, bool local)
    {
        using var cancel = new CancellationTokenSource();
        Attempt++;
        BitrateKbps = 0;
        stop = cancel;
        Active = true;
        if (local)
        {
            localUrl = publisher.Url;
            Raise(nameof(Url));
        }
        Status = "接続中…";
        var token = cancel.Token;
        try
        {
            var localPort = new Progress<int>(port =>
            {
                if (stop == cancel && !token.IsCancellationRequested && !IsLive)
                    Status = $"接続中…  SRT ローカルポート {port}";
            });
            var progress = new Progress<ConnectionStatistics?>(stats =>
            {
                if (stop != cancel || token.IsCancellationRequested) return;
                if (!IsLive)
                {
                    IsLive = true;
                    report($"配信開始  ·  {scheme.ToUpperInvariant()}  ·  {publisher.Format.VideoBitrate / 1000} kbps");
                }
                double bytes = (stats?.Total.AudioBytes ?? 0) + (stats?.Total.VideoBytes ?? 0);
                double rate = stats is { IntervalDuration.TotalSeconds: > 0 } s
                    ? (s.Interval.AudioBytes + s.Interval.VideoBytes) * .008 / s.IntervalDuration.TotalSeconds : 0;
                if (stats?.Srt is { } srt)
                {
                    bytes = srt.Total.BytesSent;
                    rate = srt.SendMegabitsPerSecond * 1000;
                }
                BitrateKbps = rate;
                string units = local && stats != null ? $"  ·  映像 {stats.Total.VideoUnits:N0}  ·  音声 {stats.Total.AudioUnits:N0}" : "";
                Status = $"配信中  {bytes / 1e6:F2} MB   {rate:F0} kbps{units}";
            });
            await program.Ready.Task.WaitAsync(token);
            await publisher.RunAsync(program, progress, localPort, token);
        }
        catch (Exception) when (token.IsCancellationRequested) { }
        catch (Exception error)
        {
            Status = error.GetBaseException() switch
            {
                DllNotFoundException or EntryPointNotFoundException => "必要なネイティブライブラリがありません",
                OperationCanceledException => "接続タイムアウト",
                _ => $"配信失敗  {error.GetBaseException().GetType().Name}"
            };
            report(Status);
        }
        finally
        {
            if (token.IsCancellationRequested) { Status = "停止中"; report("配信を停止しました"); }
            IsLive = false;
            if (local)
            {
                localUrl = null;
                Raise(nameof(Url));
            }
            stop = null;
            Active = false;
            Stopping = false;
        }
    }
}
