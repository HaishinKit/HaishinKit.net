namespace HaishinKit.Mixer.Recording;

// Both portable MP4 writers publish by moving a closed staging file. A failed
// send must discard it and preserve the failure across subsequent close calls.
internal sealed class Mp4RecordingFile(string path)
{
    private readonly string destination = Path.GetFullPath(path);
    private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private FileStream? file;
    private string? temporary;
    private volatile bool aborted;

    internal Task Completion => completion.Task;
    internal bool Saved { get; private set; }
    internal void Abort() => aborted = true;

    internal void CheckCanPublish()
    {
        if (file != null || Completion.IsCompleted || aborted)
            throw new InvalidOperationException("Create a new MP4 session for each recording.");
    }

    internal FileStream Open()
    {
        if (File.Exists(destination) || Directory.Exists(destination))
            throw new IOException("The recording destination already exists.");
        var stage = Path.Combine(Path.GetDirectoryName(destination)!, $".{Guid.NewGuid():N}.mp4.tmp");
        file = new FileStream(stage, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        temporary = stage;
        return file;
    }

    internal FileStream Active(CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (aborted || file == null) throw new InvalidOperationException("The MP4 recording is not active.");
        return file;
    }

    internal Task CloseAsync(CancellationToken cancellation, bool save, Action<FileStream>? finalize = null)
    {
        if (Completion.IsCompleted) return Completion;
        try
        {
            cancellation.ThrowIfCancellationRequested();
            if (!aborted && save && file != null)
            {
                finalize?.Invoke(file);
                file.Dispose();
                file = null;
                cancellation.ThrowIfCancellationRequested();
                if (!aborted)
                {
                    File.Move(temporary!, destination);
                    temporary = null;
                    Saved = true;
                }
            }
        }
        catch (Exception error) { Finish(error); throw; }
        Finish(null);
        return Completion;
    }

    internal void Finish(Exception? failure)
    {
        if (Completion.IsCompleted) return;
        try
        {
            try { file?.Dispose(); }
            finally
            {
                file = null;
                if (temporary != null) File.Delete(temporary);
            }
        }
        catch (Exception cleanup)
        {
            // Preserve the send/close error when cleanup also fails.
            if (failure == null)
            {
                completion.TrySetException(cleanup);
                throw;
            }
        }
        if (failure is OperationCanceledException cancelled)
            completion.TrySetCanceled(cancelled.CancellationToken);
        else if (failure != null)
            completion.TrySetException(failure);
        else
            completion.TrySetResult();
    }
}
