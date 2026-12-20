using HaishinKit.Mixer;
using HaishinKit.Streaming;

namespace RtmpMonitor;

// Exercise validation and progress without opening capture devices, encoders or sockets.
internal sealed record ProgramFormat(int Width, int Height, int FrameRate, int VideoBitrate, int AudioBitrate);
internal sealed class ProgramMixer
{
    public ProgramFormat Format { get; } = new(640, 360, 30, 800_000, 128_000);
    public Publisher? Request { get; set; }
    public TaskCompletionSource Ready { get; } = new();
    public TaskCompletionSource Peer { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
}
internal sealed record Publisher(string Url, ProgramFormat Format, VideoStreamCodec Video, AudioStreamCodec Audio, bool SimulateAudioGap = false)
{
    public async Task RunAsync(ProgramMixer source, IProgress<ConnectionStatistics?> progress,
        IProgress<int> localPort, CancellationToken token)
    {
        source.Request = this;
        localPort.Report(42123);
        await source.Peer.Task.WaitAsync(token);
        progress.Report(null);
        await Task.Delay(Timeout.Infinite, token);
    }
}
