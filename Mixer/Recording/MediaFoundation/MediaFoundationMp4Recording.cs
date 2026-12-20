using HaishinKit.Interop.Windows;
using HaishinKit.Codecs.MediaFoundation;
using System.IO;
using System.Runtime.InteropServices;
using HaishinKit.Interop.MediaFoundation;
using HaishinKit.Codecs;
using HaishinKit.Streaming;

namespace HaishinKit.Mixer.Recording;

// Multiplex already encoded Annex B AVC and raw AAC using the Windows MPEG-4 sink.
internal sealed unsafe class MediaFoundationMp4Recording(string path, int audioBitrate, MediaRecordingTracks tracks) : IStreamSession, IAbortableRecording
{
    private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private MediaFoundationRuntime? runtime;
    private ComObject? byteStream;
    private ComObject? sink;
    private ComObject? writer;
    private long videoDuration;
    private long audioDuration;
    private string? pendingPath;
    private readonly uint audioIndex = tracks.HasFlag(MediaRecordingTracks.Video) ? 1u : 0u;
    private MediaRecordingTracks writtenTracks;

    private bool aborted;
    public bool Saved { get; private set; }
    void IAbortableRecording.Abort() => aborted = true;
    public Task Completion => completion.Task;

    public Task PublishAsync(StreamPublishFormat format, CancellationToken cancellation)
    {
        if (format is { IsMultitrack: true })
            throw new NotSupportedException("MP4 recording supports one video and one audio track.");
        cancellation.ThrowIfCancellationRequested();
        if (writer is not null || Completion.IsCompleted)
            throw new InvalidOperationException("Create a new session for each recording.");

        // A registered encoder can operate without Media Foundation. The sink owns its own MTA lifetime.
        runtime = new MediaFoundationRuntime();
        try { return Open(format); }
        catch
        {
            Dispose();
            throw;
        }
    }

    private Task Open(StreamPublishFormat format)
    {
        using var video = tracks.HasFlag(MediaRecordingTracks.Video) ? Mf.CreateType() : null;
        using var audio = tracks.HasFlag(MediaRecordingTracks.Audio) ? Mf.CreateType() : null;
        if (video is not null)
        {
            MediaFoundationVideoCodec.SetVideoType(video.Pointer, 0x34363248, format.Video.Width,
                format.Video.Height, format.Video.FrameRate); // H264
            if (!format.Video.DecoderConfiguration.IsEmpty)
                Mf.SetBlob(video.Pointer, MediaFoundationVideoCodec.SequenceHeader, format.Video.DecoderConfiguration.Span);
            videoDuration = TimeSpan.TicksPerSecond / format.Video.FrameRate;
        }
        if (audio is not null)
        {
            MediaFoundationAudioCodec.SetAacType(audio.Pointer, audioBitrate, format.Audio.SampleRate,
                format.Audio.Channels, format.Audio.DecoderConfiguration.Span);
            audioDuration = TimeSpan.TicksPerSecond * MediaFoundationAudioCodec.BlockSamples / format.Audio.SampleRate;
        }
        if (File.Exists(path) || Directory.Exists(path))
            throw new IOException("The MP4 destination already exists.");
        string pending = Path.Combine(Path.GetDirectoryName(path)!, $".haishinkit-{Guid.NewGuid():N}.partial");
        ComInterop.Check(MFCreateFile(2, 1, 0, pending, out nint output)); // write, fail if file exists
        byteStream = new ComObject(output);
        pendingPath = pending;
        try
        {
            ComInterop.Check(MFCreateMPEG4MediaSink(output, video?.Pointer ?? 0, audio?.Pointer ?? 0, out nint nativeSink));
            sink = new ComObject(nativeSink);
            ComInterop.Check(MFCreateAttributes(out nint nativeAttributes, 1));
            using var attributes = new ComObject(nativeAttributes);
            Mf.SetUInt32(nativeAttributes, new("08b845d8-2b74-4afe-9d53-be16d2d5ae4f"), 1); // MF_SINK_WRITER_DISABLE_THROTTLING
            ComInterop.Check(MFCreateSinkWriterFromMediaSink(nativeSink, nativeAttributes, out nint nativeWriter));
            writer = new ComObject(nativeWriter);
            if (video is not null)
                SetInputType(nativeWriter, 0, video.Pointer);
            if (audio is not null)
                SetInputType(nativeWriter, audioIndex, audio.Pointer);
            ComInterop.Check(((delegate* unmanaged[Stdcall]<nint, int>)ComInterop.Slot(nativeWriter, 5))(nativeWriter));
        }
        catch (Exception error)
        {
            completion.TrySetException(error);
            throw;
        }
        return Task.CompletedTask;
    }

    public Task<bool> SendVideoAsync(StreamSample sample, CancellationToken cancellation)
    {
        if (sample.TrackId != 0) throw new ArgumentException("MP4 accepts only track 0.", nameof(sample));
        cancellation.ThrowIfCancellationRequested();
        bool keyFrame = false;
        bool hasPicture = false;
        foreach (var unit in AnnexB.Enumerate(sample.Data))
        {
            int type = unit.Span[0] & 31;
            keyFrame |= type == 5;
            hasPicture |= type is 1 or 5;
        }
        if (!hasPicture)
            return Task.FromResult(false);
        Write(sample, 0, videoDuration, keyFrame);
        writtenTracks |= MediaRecordingTracks.Video;
        return Task.FromResult(true);
    }

    public Task SendAudioAsync(StreamSample sample, CancellationToken cancellation)
    {
        if (sample.TrackId != 0) throw new ArgumentException("MP4 accepts only track 0.", nameof(sample));
        cancellation.ThrowIfCancellationRequested();
        Write(sample, audioIndex, audioDuration, false);
        writtenTracks |= MediaRecordingTracks.Audio;
        return Task.CompletedTask;
    }

    private void Write(StreamSample sample, uint stream, long duration, bool keyFrame)
    {
        nint pointer = writer?.Pointer ?? throw new InvalidOperationException("The recording is closed.");
        try
        {
            // The sink rebases the tracks together, preserving their relative start times.
            using var packet = Mf.CreatePacket(sample.Data.Span, sample.PresentationTime.Ticks, duration,
                sample.DecodeTime?.Ticks);
            if (keyFrame)
                Mf.SetUInt32(packet.Pointer, new("9cdf01d8-a0f0-43ba-b077-eaa06cbd728a"), 1); // MFSampleExtension_CleanPoint
            ComInterop.Check(((delegate* unmanaged[Stdcall]<nint, uint, nint, int>)ComInterop.Slot(pointer, 6))(
                pointer, stream, packet.Pointer));
        }
        catch (Exception error)
        {
            completion.TrySetException(error);
            throw;
        }
    }

    public Task CloseAsync(CancellationToken cancellation)
    {
        // Finalize an accepted recording even when the caller has just stopped rendering.
        Dispose();
        return Completion;
    }

    public void Dispose()
    {
        try { CloseSink(); }
        finally { runtime?.Dispose(); runtime = null; }
    }

    private void CloseSink()
    {
        if (byteStream is null)
            return;

        try
        {
            if (!aborted && writer is { Pointer: var pointer } && writtenTracks == tracks && !Completion.IsFaulted)
                ComInterop.Check(((delegate* unmanaged[Stdcall]<nint, int>)ComInterop.Slot(pointer, 11))(pointer)); // Finalize
        }
        catch (Exception error)
        {
            completion.TrySetException(error);
        }
        finally
        {
            writer?.Dispose();
            writer = null;
            if (sink is { Pointer: var pointer })
                ((delegate* unmanaged[Stdcall]<nint, int>)ComInterop.Slot(pointer, 11))(pointer); // IMFMediaSink.Shutdown
            sink?.Dispose();
            sink = null;
            byteStream.Dispose();
            byteStream = null;
        }
        string pending = pendingPath!;
        pendingPath = null;
        try
        {
            if (!aborted && writtenTracks == tracks && !Completion.IsFaulted)
            {
                File.Move(pending, path);
                Saved = true;
            }
        }
        catch (IOException error)
        {
            completion.TrySetException(error);
        }
        catch (UnauthorizedAccessException error)
        {
            completion.TrySetException(error);
        }
        finally
        {
            try { File.Delete(pending); }
            catch (IOException error) { completion.TrySetException(error); }
            catch (UnauthorizedAccessException error) { completion.TrySetException(error); }
        }
        completion.TrySetResult();
    }

    private static void SetInputType(nint writer, uint stream, nint type) =>
        ComInterop.Check(((delegate* unmanaged[Stdcall]<nint, uint, nint, nint, int>)ComInterop.Slot(writer, 4))(
            writer, stream, type, 0));

    [DllImport("mfplat.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int MFCreateFile(uint access, uint openMode, uint flags, string path, out nint byteStream);

    [DllImport("mfplat.dll")]
    private static extern int MFCreateAttributes(out nint attributes, uint capacity);

    [DllImport("mf.dll")]
    private static extern int MFCreateMPEG4MediaSink(nint byteStream, nint videoType, nint audioType, out nint sink);

    [DllImport("mfreadwrite.dll")]
    private static extern int MFCreateSinkWriterFromMediaSink(nint sink, nint attributes, out nint writer);
}
