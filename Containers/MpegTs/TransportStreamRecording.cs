using System.IO;
using HaishinKit.Streaming;

namespace HaishinKit.Containers.MpegTs;

/// <summary>Writes an encoded scene to a new local MPEG-TS file.</summary>
/// <remarks>Closing or disposing a healthy session writes any buffered transport packets.</remarks>
public sealed class TransportStreamRecording(string path) : IStreamSession
{
    private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private FileStream? file;
    private TransportStreamWriter? writer;
    private bool started;

    public Task Completion => completion.Task;

    public Task PublishAsync(StreamPublishFormat format, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (started || Completion.IsCompleted)
            throw new InvalidOperationException("Create a new session for each recording.");
        ArgumentOutOfRangeException.ThrowIfNegative(format.Video.MaxBFrames);
        if (format.Video.MaxBFrames != 0)
            throw new NotSupportedException("Local MPEG-TS recording does not support B-frame reordering.");
        var output = new TransportStreamWriter(Write, _ => file!.Flush(), format);
        file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
        writer = output;
        started = true;
        return Task.CompletedTask;
    }

    public Task<bool> SendVideoAsync(StreamSample sample, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        // Finish each sample once writing starts so cancellation cannot leave a partial PES.
        try { return Task.FromResult(GetWriter().WriteVideo(sample, CancellationToken.None)); }
        catch (IOException error)
        {
            completion.TrySetException(error);
            throw;
        }
    }

    public Task SendAudioAsync(StreamSample sample, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        try { GetWriter().WriteAudio(sample, CancellationToken.None); }
        catch (IOException error)
        {
            completion.TrySetException(error);
            throw;
        }
        return Task.CompletedTask;
    }

    public Task CloseAsync(CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        try { CheckWriteFailure(); }
        finally { Dispose(); }
        return Task.CompletedTask;
    }

    private void Write(ReadOnlySpan<byte> data) => file!.Write(data);
    private TransportStreamWriter GetWriter()
    {
        CheckWriteFailure();
        return writer ?? throw new InvalidOperationException("The recording is closed.");
    }

    private void CheckWriteFailure()
    {
        if (Completion.IsFaulted)
            Completion.GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        TransportStreamWriter? output = writer;
        writer = null;
        try
        {
            try
            {
                if (!Completion.IsFaulted)
                    output?.Flush(CancellationToken.None);
            }
            finally
            {
                FileStream? destination = file;
                file = null;
                destination?.Dispose();
            }
        }
        catch (IOException error)
        {
            completion.TrySetException(error);
            throw;
        }
        completion.TrySetResult();
    }
}
