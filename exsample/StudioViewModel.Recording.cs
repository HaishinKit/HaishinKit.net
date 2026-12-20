using System.Diagnostics;
using HaishinKit.Mixer.Recording;

namespace RtmpMonitor;

internal sealed partial class StudioViewModel
{
    public static string Extension => RecordingRequest.Container == MediaRecordingContainer.MpegTransportStream ? "ts" : "mp4";
    readonly Stopwatch recordTime = new();
    RecordingRequest? recording;
    Task recordingTask = Task.CompletedTask;
    Task exportTask = Task.CompletedTask;
    bool exporting;
    public string? LastRecording { get; private set; }
    public string RecordStatus { get; private set => Set(ref field, value); } = "";
    public bool IsRecording => recording != null;
    public bool CanRecord => !closing && !stopping && recording?.Stop != true;
    public bool CanIncludeAudio { get; private set => Set(ref field, value); } = true;
    public bool RecordAudio { get; set => Set(ref field, value); } = true;
    public bool CanExport => LastRecording != null && !IsRecording && !exporting && !closing;
    public string RecordLabel => IsRecording ? "録画停止" : "録画開始";

    void ToggleRecord()
    {
        if (!CanRecord) return;
        if (recording != null)
        {
            recording.Stop = true;
            RecordStatus = "保存中…";
            RefreshActions();
        }
        else if (EnsurePreview() is { } current)
            recordingTask = RecordAsync(current);
    }

    async Task RecordAsync(ProgramMixer current)
    {
        try
        {
            Directory.CreateDirectory(folder);
            string path = Path.Combine(folder, $"Haishin-{DateTime.Now:yyyyMMdd-HHmmss-fff}.{Extension}");
            var request = recording = new RecordingRequest(path, Scene.HasAudio && RecordAudio);
            CanIncludeAudio = false;
            RecordStatus = "準備中…";
            RefreshActions();
            current.Recording = request;
            await Task.WhenAny(request.Started.Task, current.Completion);
            if (request.Started.Task.IsCompletedSuccessfully && !request.Stop)
            {
                recordTime.Restart();
                RecordStatus = request.Audio ? "録画中" : "映像のみ";
                Report($"{Extension.ToUpperInvariant()} 録画を開始しました");
            }
            await Task.WhenAny(request.Finished.Task, current.Completion);
            if (!request.Finished.Task.IsCompleted)
                throw new IOException();
            await request.Finished.Task;
            LastRecording = path;
            RecordStatus = "保存済み";
            Report("保存しました  " + Path.GetFileName(path));
        }
        catch (OperationCanceledException) when (recording?.Stop == true)
        {
            RecordStatus = "未保存";
            Report("録画開始前に停止したため、ファイルは作成されませんでした。");
        }
        catch (Exception error)
        {
            RecordStatus = "録画失敗";
            Report("録画失敗  " + error.GetType().Name);
        }
        finally
        {
            recordTime.Reset();
            recording = null;
            RefreshActions();
        }
    }

    void OpenFolder()
    {
        try
        {
            Directory.CreateDirectory(folder);
            Process.Start(new ProcessStartInfo(folder) { UseShellExecute = true });
        }
        catch (Exception error) { Report("保存先を開けません  " + error.GetType().Name); }
    }

    public Task ExportAsync(string destination) =>
        CanExport ? exportTask = SaveAsync(LastRecording!, destination) : Task.CompletedTask;

    async Task SaveAsync(string source, string destination)
    {
        exporting = true;
        Raise(nameof(CanExport));
        Report("録画をコピーしています…");
        try
        {
            await Task.Run(() => CopyRecording(source, destination));
            Report("録画のコピーを保存しました");
        }
        catch (Exception error) { Report("コピー失敗  " + error.GetType().Name); }
        finally { exporting = false; Raise(nameof(CanExport)); }
    }

    static void CopyRecording(string source, string destination)
    {
        string pending = Path.Combine(Path.GetDirectoryName(destination)!, Path.GetRandomFileName());
        using var input = File.OpenRead(source);
        var output = new FileStream(pending, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            using (output) input.CopyTo(output);
            File.Move(pending, destination, overwrite: true);
        }
        finally { File.Delete(pending); }
    }
}
