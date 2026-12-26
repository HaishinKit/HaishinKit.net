using HaishinKit.Mixer.Screens;

namespace HaishinKit.Mixer.Devices;

/// <summary>Shares one capture per selected device. Selection and reads must be serialized on the consuming worker.</summary>
public sealed class VideoInputPool : IDisposable
{
    readonly Dictionary<MediaDevice, DeviceVideoSource?> inputs = new(VideoInputIdentity.Instance);
    readonly Func<VideoInputTrack> create;
    HashSet<MediaDevice> selected = new(VideoInputIdentity.Instance);
    bool disposed;
    public VideoInputPool(Func<VideoInputTrack>? create = null) => this.create = create ?? (() => new());

    /// <summary>Snapshots selection and releases removed or primary devices before primary capture opens.</summary>
    /// <remarks>The first selection for a given kind and ordinal ID supplies the device for new captures.
    /// Window choices must also refer to the same registered target and owning process.</remarks>
    public void Select(IEnumerable<MediaDevice> devices, MediaDevice? primary = null)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentNullException.ThrowIfNull(devices);
        var next = devices.ToHashSet(VideoInputIdentity.Instance);
        if (next.Any(d => d is null || d.Kind is not (MediaDeviceKind.Camera or MediaDeviceKind.Screen)))
            throw new ArgumentException("Choose camera or screen devices.", nameof(devices));
        if (primary != null) next.Remove(primary);
        selected = next;
        Release(inputs.Keys.Where(device => !next.Contains(device)).ToArray());
    }

    /// <summary>Returns false for a failed capture until reconnect or selection removal. The first failure is returned in error.</summary>
    public bool TryRead(MediaDevice device, out ScreenFrame? frame, out Exception? error)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (!selected.TryGetValue(device, out var selection))
            throw new ArgumentException("Select an additional input first.", nameof(device));
        frame = null; error = null;
        try
        {
            if (!inputs.TryGetValue(selection, out var input))
                inputs[selection] = input = new DeviceVideoSource(selection, create());
            if (input is null) return false;
            frame = input.GetVideo(0);
            return true;
        }
        catch (Exception failure)
        {
            error = failure;
            try { inputs.GetValueOrDefault(selection)?.Dispose(); }
            catch (Exception cleanup) { error = new AggregateException(failure, cleanup); }
            finally { inputs[selection] = null; }
            return false;
        }
    }

    /// <summary>Allow the next read to retry a failed input without interrupting an active share.</summary>
    public void RetryFailed(MediaDevice device)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (inputs.TryGetValue(device, out var input) && input == null) inputs.Remove(device);
    }

    /// <summary>Retries a failed device. A screen portal is always reopened to reconnect or show its picker again.</summary>
    public void Reconnect(MediaDevice device)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (!inputs.TryGetValue(device, out var input)) return;
        if (input != null && device is not { Kind: MediaDeviceKind.Screen, Id: "portal" or "portal:multiple" }) return;
        inputs.Remove(device); input?.Dispose();
    }
    public void Clear()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        selected.Clear();
        Release(inputs.Keys.ToArray());
    }
    void Release(MediaDevice[] devices)
    {
        List<Exception>? errors = null;
        foreach (var device in devices)
        {
            var input = inputs[device]; inputs.Remove(device);
            try { input?.Dispose(); }
            catch (Exception error) { (errors ??= []).Add(error); }
        }
        if (errors != null) throw new AggregateException(errors);
    }
    public void Dispose() { if (disposed) return; try { Clear(); } finally { disposed = true; } }
}
