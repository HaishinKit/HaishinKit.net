using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Windows.Input;
using HaishinKit.Codecs;

namespace RtmpMonitor;

internal sealed record CodecAvailabilityRow(string Provider, string Name, string Mode, string Encoder, string Decoder);

internal sealed class SettingsViewModel : ObservableObject
{
    static readonly (int Width, int Height)[] Sizes = [(640, 360), (1280, 720), (1920, 1080), (720, 1280)];
    readonly Queue<string> events = new();
    public string[] Resolutions { get; } = Sizes.Select(s => $"{s.Width} × {s.Height}").ToArray();
    public int[] Rates { get; } = [15, 24, 30];
    public int[] VideoRates { get; } = [800, 1800, 3000, 5000, 8000];
    public int[] AudioRates { get; } = [96, 128, 160, 192];
    public string[] Themes { get; } = ["ダーク", "ライト", "システム"];
    public string[] Protocols { get; } = ["RTMP", "SRT", "WHIP / WHEP"];
    public int Resolution { get; set => Set(ref field, value); } = 1;
    public int FrameRate { get; set => Set(ref field, value); } = 30;
    public int VideoRate { get; set => Set(ref field, value); } = 1800;
    public int AudioRate { get; set => Set(ref field, value); } = 128;
    public int Theme { get; set => Set(ref field, value); }
    public int Protocol
    {
        get;
        set
        {
            if (!Set(ref field, value)) return;
            Port = value switch { 1 => "8890", 2 => "8889", _ => "1935" };
            PresetStatus = "";
        }
    }
    public string Port { get; set => Set(ref field, value); } = "1935";
    public string Path { get; set => Set(ref field, value); } = "live/debug";
    public string PresetStatus { get; private set => Set(ref field, value); } = "";
    public string LogText { get; private set => Set(ref field, value); } = "";
    public string RuntimeInfo => $"{RuntimeInformation.OSDescription}   /   {RuntimeInformation.ProcessArchitecture}   /   {RuntimeInformation.FrameworkDescription}";
    public bool Checking { get; private set => Set(ref field, value); }
    public string ProbeStatus { get; private set => Set(ref field, value); } = "";
    public CodecAvailabilityRow[] VideoCodecRows { get; private set => Set(ref field, value); } = [];
    public CodecAvailabilityRow[] AudioCodecRows { get; private set => Set(ref field, value); } = [];
    public string Search { get; set { if (Set(ref field, value)) Raise(nameof(Notices)); } } = "";
    public string Notices => string.Join("\n\n", licenses.Where(x => x.Contains(Search.Trim(), StringComparison.OrdinalIgnoreCase)));
    readonly List<string> licenses = [
        "Avalonia / Fluent 12.2.1    ·    MIT\nhttps://github.com/AvaloniaUI/Avalonia",
        "NAudio 2.2.1    ·    MIT    ·    Mark Heath\nhttps://github.com/naudio/NAudio",
        "Silk.NET.Vulkan 2.22.0    ·    MIT\nhttps://github.com/dotnet/Silk.NET"
    ];
    public ProgramFormat Format
    {
        get
        {
            var size = Sizes[Resolution];
            return new(size.Width, size.Height, FrameRate, VideoRate * 1000, AudioRate * 1000);
        }
    }
    public ICommand ResetCommand { get; }
    public ICommand ApplyCommand { get; }
    public ICommand ClearCommand { get; }

    public SettingsViewModel(Func<string, string, bool> apply)
    {
        ResetCommand = new RelayCommand(() =>
        {
            Resolution = 1;
            FrameRate = 30;
            VideoRate = 1800;
            AudioRate = 128;
            Theme = 0;
        });
        ApplyCommand = new RelayCommand(() => Apply(apply));
        ClearCommand = new RelayCommand(() => { events.Clear(); LogText = ""; });
        string folder = System.IO.Path.Combine(AppContext.BaseDirectory, "licenses");
        try
        {
            if (Directory.Exists(folder))
                foreach (var file in Directory.EnumerateFiles(folder, "*.txt").Order())
                    licenses.Add(System.IO.Path.GetFileName(file) + "\n" + File.ReadAllText(file));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log("ライセンスファイルを読み込めませんでした。");
        }
    }

    void Apply(Func<string, string, bool> apply)
    {
        if (!ushort.TryParse(Port, NumberStyles.None, CultureInfo.InvariantCulture, out var port) || port == 0)
        {
            PresetStatus = "ポートは 1〜65535 の整数で指定してください。";
            return;
        }
        string path = Path.Trim().Trim('/');
        if (path.Split('/').Any(segment => segment is "" or "." or ".." ||
            !Regex.IsMatch(segment, @"\A[A-Za-z0-9_.-]+\z")) || Protocol == 0 && !path.Contains('/'))
        {
            PresetStatus = "パスを確認してください。RTMP は live/debug のように 2 階層以上で指定します。";
            return;
        }
        string host = $"127.0.0.1:{port}";
        var (publish, play) = Protocol switch
        {
            1 => ($"srt://{host}?streamid=publish:{path}", $"srt://{host}?streamid=read:{path}"),
            2 => ($"http://{host}/{path}/whip", $"http://{host}/{path}/whep"),
            _ => ($"rtmp://{host}/{path}", $"rtmp://{host}/{path}")
        };
        PresetStatus = apply(publish, play) ? $"配信   {publish}\n視聴   {play}" : "先頭の配信と視聴を停止してから適用してください。";
    }

    public void Log(string message)
    {
        var summary = Regex.Replace(message, @"(?i)\b(?:rtmps?|srt|https?)://\S+", "[URL]");
        events.Enqueue($"{DateTime.Now:HH:mm:ss}    {summary}");
        if (events.Count > 100) events.Dequeue();
        LogText = string.Join(Environment.NewLine, events.Reverse());
    }

    ProgramFormat? requestedFormat;

    public async Task CheckAsync()
    {
        requestedFormat = Format;
        if (Checking) return;
        Checking = true;
        ProbeStatus = "初期化を確認中…";
        try
        {
            // Reopening with different settings must not start concurrent hardware probes.
            ProgramFormat format;
            (CodecAvailabilityRow[] Video, CodecAvailabilityRow[] Audio) probe;
            do
            {
                format = requestedFormat;
                probe = await Task.Run(() => Probe(format));
            } while (format != requestedFormat);
            VideoCodecRows = probe.Video;
            AudioCodecRows = probe.Audio;
            ProbeStatus = "";
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            VideoCodecRows = [];
            AudioCodecRows = [];
            ProbeStatus = $"コーデックを確認できませんでした。 0x{error.HResult:X8}";
        }
        finally { Checking = false; }
    }

    static (CodecAvailabilityRow[] Video, CodecAvailabilityRow[] Audio) Probe(ProgramFormat format)
    {
        static string Describe(CodecProbeResult? result) => result?.Status switch
        {
            null => "—",
            CodecProbeStatus.Available => "利用可能",
            CodecProbeStatus.LibraryMissing => "ライブラリなし",
            CodecProbeStatus.Unsupported => "非対応",
            _ => $"初期化失敗 0x{result.Error?.HResult:X8}"
        };

        static CodecAvailabilityRow Row<T>(CodecProviderProbe<T> probe, string name) where T : struct, Enum =>
            new(probe.Provider, name, probe.Mode switch
            {
                CodecProviderMode.Hardware => "ハードウェア",
                CodecProviderMode.Software => "ソフトウェア",
                _ => "自動"
            }, Describe(probe.Encoder), Describe(probe.Decoder));

        var settings = new VideoEncoderSettings(format.Width, format.Height, format.FrameRate, format.VideoBitrate);
        var video = CodecCapabilities.ProbeVideoProviders(settings)
            .Select(p => Row(p, CodecChoices.Name(p.Codec))).ToArray();
        var audio = CodecCapabilities.ProbeAudioProviders(new(Bitrate: format.AudioBitrate))
            .Select(p => Row(p, CodecChoices.Name(p.Codec))).ToArray();
        return (video, audio);
    }
}
