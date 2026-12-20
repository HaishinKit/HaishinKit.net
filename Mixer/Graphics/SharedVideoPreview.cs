using System.IO.MemoryMappedFiles;
using HaishinKit.Mixer.Video;

namespace HaishinKit.Mixer.Graphics;

/// <summary>Single-writer preview for trusted local processes. Readers can skip frames without blocking
/// the producer. Use a new private path per session. Dispose on the owning thread after access ends.</summary>
public sealed unsafe class SharedVideoPreview : IDisposable
{
    const int Magic = 0x31504b48; // HKP1
    const int Header = 64;
    readonly MemoryMappedFile map;
    readonly MemoryMappedViewAccessor view;
    readonly FileStream? owner;
    readonly int bytes;
    bool disposed;

    // Pair every dangerous add-ref, even when the client forgets to close a mapping.
    readonly ref struct Mapping
    {
        readonly Microsoft.Win32.SafeHandles.SafeMemoryMappedViewHandle handle;
        public readonly byte* Start;
        public Mapping(MemoryMappedViewAccessor view)
        {
            handle = view.SafeMemoryMappedViewHandle;
            byte* p = null;
            handle.AcquirePointer(ref p);
            Start = p;
        }
        public void Dispose() => handle.ReleasePointer();
    }
    public int Width { get; }
    public int Height { get; }
    public VideoLayerFormat Format { get; }

    public static SharedVideoPreview Create(string path, int width, int height,
        VideoLayerFormat format = VideoLayerFormat.Nv12Bt601) => new(path, width, height, format, true);

    public static SharedVideoPreview Open(string path, int width, int height,
        VideoLayerFormat format = VideoLayerFormat.Nv12Bt601) => new(path, width, height, format, false);

    SharedVideoPreview(string path, int width, int height, VideoLayerFormat format, bool writer)
    {
        if (width < 2 || height < 2 || width > 8192 || height > 8192 || ((width | height) & 1) != 0)
            throw new ArgumentOutOfRangeException(nameof(width));
        if (format is not (VideoLayerFormat.Nv12Bt601 or VideoLayerFormat.P010HlgBt2020))
            throw new ArgumentOutOfRangeException(nameof(format));
        Width = width;
        Height = height;
        Format = format;
        bytes = width * height * (format == VideoLayerFormat.Nv12Bt601 ? 3 : 6) / 2;
        int size = Header + 2 * bytes;
        path = Path.GetFullPath(path);
        var options = new FileStreamOptions
        {
            Mode = writer ? FileMode.CreateNew : FileMode.Open,
            Access = writer ? FileAccess.ReadWrite : FileAccess.Read,
            Share = writer ? FileShare.Read | FileShare.Delete : FileShare.ReadWrite | FileShare.Delete
        };
        if (writer && !OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        // Windows associates deletion with the open handle, even after a rename.
        if (writer && OperatingSystem.IsWindows()) options.Options = FileOptions.DeleteOnClose;
        var file = new FileStream(path, options);
        try
        {
            if (writer)
            {
                owner = file;
                file.SetLength(size);
            }
            else if (file.Length != size) throw new InvalidDataException("Preview length mismatch.");
            var access = writer ? MemoryMappedFileAccess.ReadWrite : MemoryMappedFileAccess.Read;
            map = MemoryMappedFile.CreateFromFile(file, null, size, access, HandleInheritability.None, leaveOpen: true);
            view = map.CreateViewAccessor(0, size, access);
            using var region = new Mapping(view);
            int* header = (int*)region.Start;
            if (writer)
            {
                header[1] = width;
                header[2] = height;
                header[3] = (int)format;
                Volatile.Write(ref header[0], Magic);
            }
            else if (Volatile.Read(ref header[0]) != Magic || header[1] != width ||
                header[2] != height || header[3] != (int)format)
                throw new InvalidDataException("Preview geometry, format or version mismatch.");
        }
        catch
        {
            Dispose();
            throw;
        }
        finally { if (!writer) file.Dispose(); }
    }

    // The writer fills the inactive slot, then publishes its sequence. Readers check
    // again after the copy to detect a slow read spanning two or more publications.
    public void Publish(ReadOnlySpan<byte> pixels, TimeSpan presentationTime)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        using var region = new Mapping(view);
        var start = region.Start;
        if (owner == null) throw new InvalidOperationException("Read-only preview.");
        if (pixels.Length != bytes) throw new ArgumentException("Invalid packed frame size.", nameof(pixels));
        long* header = (long*)start;
        long next = checked(header[2] + 1);
        int index = (int)(next & 1);
        pixels.CopyTo(new Span<byte>(start + Header + index * bytes, bytes));
        header[3 + index] = presentationTime.Ticks;
        Interlocked.Exchange(ref header[2], next);
    }

    /// <summary>Ignore the destination unless true is returned. Start sequence at zero.</summary>
    public bool TryRead(Span<byte> pixels, ref long sequence, out TimeSpan presentationTime)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        using var region = new Mapping(view);
        var start = region.Start;
        if (pixels.Length < bytes) throw new ArgumentException("Preview destination too small.", nameof(pixels));
        presentationTime = default;
        long* header = (long*)start;
        long current = Volatile.Read(ref header[2]);
        if (current <= sequence || current <= 0) return false;
        int index = (int)(current & 1);
        long time = header[3 + index];
        new ReadOnlySpan<byte>(start + Header + index * bytes, bytes).CopyTo(pixels);
        Thread.MemoryBarrier();
        if (current != Volatile.Read(ref header[2])) return false;
        sequence = current;
        presentationTime = TimeSpan.FromTicks(time);
        return true;
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        try
        {
            if (owner != null && !OperatingSystem.IsWindows())
            {
                // Unix DeleteOnClose unlinks by name. Verify the private path still
                // points at this open file, even if a copy replaced it during use.
                Span<byte> token = stackalloc byte[16], check = stackalloc byte[16];
                System.Security.Cryptography.RandomNumberGenerator.Fill(token);
                RandomAccess.Write(owner.SafeFileHandle, token, Header - token.Length);
                using var current = File.OpenHandle(owner.Name, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                if (RandomAccess.Read(current, check, Header - token.Length) == check.Length && token.SequenceEqual(check))
                    File.Delete(owner.Name);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Trace.TraceWarning("Cannot remove preview mapping: {0}", e.Message);
        }
        finally
        {
            view?.Dispose();
            map?.Dispose();
            owner?.Dispose();
        }
    }
}
