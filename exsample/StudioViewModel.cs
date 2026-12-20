using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Windows.Input;
using HaishinKit.Mixer.Devices;
using HaishinKit.Mixer.Screens;
#if WINDOWS
using NAudio.Wave;
#endif

namespace RtmpMonitor;

internal sealed partial class StudioViewModel : ObservableObject
{
    public SceneViewModel Scene { get; } = new();
    public PlaybackViewModel Viewer { get; }
    public SettingsViewModel Settings { get; }
    public ObservableCollection<OutputViewModel> Outputs { get; } = [];
    readonly string folder;
    ProgramMixer? program;
    bool closing, stopping;
    Task shutdown = Task.CompletedTask;
    public ScreenFrame? Frame => program?.Latest;
    public string Notice { get; private set => Set(ref field, value); } = "";
    public string Status { get; private set => Set(ref field, value); } = "";
    public string ProgramState { get; private set => Set(ref field, value); } = "OFF";
    public string FormatLabel { get; private set => Set(ref field, value); } = "";
    public string Db { get; private set => Set(ref field, value); } = "";
    public double Level { get; private set => Set(ref field, value); }
    public bool Mono { get; set { if (Set(ref field, value) && program != null) program.Monochrome = value; } }
    public bool Running => program != null && !stopping;
    public string PreviewLabel => Running ? "プレビュー停止" : "プレビュー開始";
    public bool Publishing => Outputs.Any(x => x.Active);
    public bool CanToggle => !BindingLocalPort && !stopping && !Publishing && !IsRecording;
    public int Page
    {
        get;
        set
        {
            if (value < 0 || !Set(ref field, value)) return;
            Raise(nameof(OnAir));
            Raise(nameof(Watching));
            Raise(nameof(Preferences));
            Raise(nameof(Diagnostics));
            Raise(nameof(Codecs));
            Raise(nameof(Licenses));
            if (Codecs) _ = Settings.CheckAsync();
        }
    }
    public bool OnAir => Page == 0;
    public bool Watching => Page == 1;
    public bool Preferences => Page == 2;
    public bool Diagnostics => Page == 3;
    public bool Codecs => Page == 4;
    public bool Licenses => Page == 5;
    public ICommand AddCommand { get; }
    public ICommand StopCommand { get; }
    public ICommand PreviewCommand { get; }
    public ICommand MonitorCommand { get; }
    public ICommand RecordCommand { get; }
    public ICommand FolderCommand { get; }

    public StudioViewModel(string folder, Func<int, Task<bool>> confirmStop)
    {
        this.folder = folder;
        Viewer = new PlaybackViewModel(IsPublishing, Report);
        Viewer.PropertyChanged += ViewerChanged;
        LocalTestCommand = new RelayCommand(ToggleLocalTest);
        Settings = new SettingsViewModel((publish, play) =>
        {
            if (Outputs[0].Active || Viewer.IsActive) return false;
            Outputs[0].Url = publish;
            Viewer.Url = play;
            Report("配信先と視聴先を変更しました");
            return true;
        });
        AddCommand = new RelayCommand(() => AddOutput(""));
        StopCommand = new RelayCommand(async () => await RequestStopAsync(confirmStop));
        PreviewCommand = new RelayCommand(async () =>
        {
            if (!CanToggle) return;
            if (program == null) EnsurePreview();
            else await StopPreviewAsync();
        });
        MonitorCommand = new RelayCommand(() =>
        {
            if (monitorTask.IsCompleted) monitorTask = ToggleMonitorAsync();
        });
        RecordCommand = new RelayCommand(ToggleRecord);
        FolderCommand = new RelayCommand(OpenFolder);
        AddOutput("rtmp://127.0.0.1/live/debug");
    }

    void AddOutput(string url)
    {
        var output = new OutputViewModel(EnsurePreview, IsPublishing, Report, RemoveOutput) { Url = url };
        output.PropertyChanged += OutputChanged;
        Outputs.Add(output);
        foreach (var row in Outputs) row.CanRemove = Outputs.Count > 1;
    }

    void RemoveOutput(OutputViewModel row)
    {
        if (row.Active || Outputs.Count == 1) return;
        row.PropertyChanged -= OutputChanged;
        Outputs.Remove(row);
        if (Outputs.Count == 1) Outputs[0].CanRemove = false;
    }

    void OutputChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(OutputViewModel.Active))
        {
            RefreshActions();
            if (sender is OutputViewModel { Active: false } output) LocalOutputStopped(output);
        }
    }

    void RefreshActions()
    {
        Raise(nameof(Publishing));
        Raise(nameof(CanTestLocal));
        Raise(nameof(CanToggle));
        Raise(nameof(Running));
        Raise(nameof(PreviewLabel));
        Raise(nameof(CanRecord));
        Raise(nameof(CanExport));
        Raise(nameof(IsRecording));
        Raise(nameof(RecordLabel));
    }

    bool IsPublishing(string url) => Outputs.Any(row => row.Matches(url));
    internal async Task RequestStopAsync(Func<int, Task<bool>> confirmStop)
    {
        var targets = Outputs.Where(x => x.Active).Select(row => (row, row.Attempt)).ToArray();
        if (targets.Length == 0 || !await confirmStop(targets.Length)) return;
        await Task.WhenAll(targets.Where(t => t.row.Attempt == t.Attempt).Select(t => t.row.StopAsync()));
    }

    Task StopOutputsAsync() => Task.WhenAll(Outputs.ToArray().Select(row => row.StopAsync()));

    public void Report(string message)
    {
        Notice = message;
        Settings.Log(message);
    }

    public ProgramMixer? EnsurePreview()
    {
        if (closing || stopping) return null;
        if (program != null) return program;
        var format = Settings.Format;
        program = new(Scene, format) { Monochrome = Mono };
        program.Start();
        FormatLabel = $"{format.Width} × {format.Height}    {format.FrameRate} fps";
        Report("プレビュー開始    " + FormatLabel);
        RefreshActions();
        return program;
    }

    public void Refresh()
    {
        int live = Outputs.Count(x => x.IsLive);
        ProgramState = !Running ? "OFF" : live == 0 ? "PREVIEW" : $"LIVE   {live}";
        Status = $"配信  {live}     /     視聴  {(Viewer.HasMedia ? "ON" : Viewer.IsActive ? "待機中" : "OFF")}" +
            (recordTime.IsRunning ? $"     /     REC  {recordTime.Elapsed:hh\\:mm\\:ss}" : "");
        if (program == null || stopping) return;
#if !WINDOWS
        if (monitorTask.IsCompleted && speaker?.Completion is { IsCompleted: true } finished)
        {
            Report("音声モニターが停止しました。出力デバイスを確認してください。 " +
                finished.Exception?.GetBaseException().GetType().Name);
            monitorTask = ReleaseMonitorAsync();
        }
#endif
        if (program.Completion.IsCompleted)
        {
            Report("プレビューが停止しました  " + program.Completion.Exception?.GetBaseException().GetType().Name);
            _ = StopPreviewAsync();
            return;
        }
        var db = 20 * Math.Log10(Math.Max(1, program.Peak) / 32768d);
        Level = Math.Clamp(60 + db, 0, 60);
        Db = program.Peak >= 32767 ? "CLIP" : db < -60 ? "−∞ dB" : $"{db:F0} dB";
        CanIncludeAudio = !IsRecording && Scene.HasAudio;
    }

    Task StopPreviewAsync() => stopping ? shutdown : shutdown = StopCoreAsync();

    async Task StopCoreAsync()
    {
        stopping = true;
        RefreshActions();
        if (recording != null) recording.Stop = true;
        if (BindingLocalPort) await Viewer.StopAsync();
        await StopOutputsAsync();
        await monitorTask;
        await ReleaseMonitorAsync();
        // Let the mixer finish the recording before cancelling its render loop.
        await recordingTask;
        if (program != null)
        {
            try { await program.StopAsync(); }
            catch (Exception e) { Report("プレビュー終了  " + e.GetType().Name); }
            program = null;
        }
        try { await Scene.StopAsync(); }
        catch (Exception e) { Report("入力の停止失敗  " + e.GetType().Name); }
        FormatLabel = Db = "";
        Level = 0;
        stopping = false;
        RefreshActions();
    }

    public async Task CloseAsync()
    {
        closing = true;
        await Task.WhenAll(StopPreviewAsync(), Viewer.StopAsync(), exportTask);
    }

    Task monitorTask = Task.CompletedTask;
    ProgramMixer.AudioFeed? feed;
#if WINDOWS
    WaveOutEvent? speaker;
#else
    MediaDeviceSession? speaker;
#endif
    public string MonitorLabel { get; private set => Set(ref field, value); } = "音声モニター";

    async Task ToggleMonitorAsync()
    {
        if (feed != null) { await ReleaseMonitorAsync(); return; }
        if (EnsurePreview() is not { } current) return;
        try
        {
            var source = feed = current.Subscribe();
#if WINDOWS
            speaker = new WaveOutEvent { DesiredLatency = 100 };
            speaker.Init(source);
            speaker.Play();
#else
            var device = (await Task.Run(MediaDevices.ListDevices)).First(x => x.Kind == MediaDeviceKind.Speaker);
            speaker = MediaDeviceSession.Speaker(_ => source.ReadFrame(1024).Samples.ToArray());
            await speaker.SwitchAsync(device);
#endif
            MonitorLabel = "モニター停止";
        }
        catch (Exception e)
        {
            await ReleaseMonitorAsync();
            Report("音声モニターを開始できません  " + e.GetType().Name);
        }
    }

    async Task ReleaseMonitorAsync()
    {
        try
        {
#if WINDOWS
            speaker?.Dispose();
            await Task.CompletedTask;
#else
            if (speaker != null) await speaker.DisposeAsync();
#endif
        }
        catch (Exception e) { Report("音声モニター停止  " + e.GetType().Name); }
        speaker = null;
        feed?.Dispose();
        feed = null;
        MonitorLabel = "音声モニター";
    }
}
