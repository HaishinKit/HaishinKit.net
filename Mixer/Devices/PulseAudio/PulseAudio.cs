using System.Runtime.InteropServices;

namespace HaishinKit.Mixer.Devices;

// WSLg exports a PulseAudio server even when the distribution has no PipeWire daemon.
// Use a private, non-blocking main loop so a suspended stream cannot prevent cancellation.
internal sealed class PulseAudio : IDisposable
{
    private const string Lib = "libpulse.so.0";
    private const int ContextReady = 4, StreamReady = 2;
    private readonly nint loop, context;
    private nint stream;

    private PulseAudio(CancellationToken token)
    {
        try
        {
            token.ThrowIfCancellationRequested();
            loop = pa_mainloop_new();
            if (loop == 0) throw new IOException("PulseAudio main loop unavailable.");
            context = pa_context_new(pa_mainloop_get_api(loop), "HaishinKit");
            // PA_CONTEXT_NOAUTOSPAWN: enumeration must not start a server.
            if (context == 0 || pa_context_connect(context, null, 1, 0) < 0)
                throw new IOException("PulseAudio connection failed.");
            WaitFor(() => pa_context_get_state(context) == ContextReady, token);
        }
        catch { Dispose(); throw; }
    }

    private void Pump(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        int events = pa_mainloop_iterate(loop, 0, out _);
        if (events < 0 || pa_context_get_state(context) > ContextReady ||
            (stream != 0 && pa_stream_get_state(stream) > StreamReady))
            throw new IOException("PulseAudio disconnected.");
        if (events == 0 && token.WaitHandle.WaitOne(3)) token.ThrowIfCancellationRequested();
    }

    private void WaitFor(Func<bool> ready, CancellationToken token)
    {
        long deadline = Environment.TickCount64 + 3000;
        while (!ready())
        {
            if (Environment.TickCount64 >= deadline) throw new TimeoutException("PulseAudio did not respond.");
            Pump(token);
        }
    }

    public static IReadOnlyList<MediaDevice> ListDevices()
    {
        try
        {
            using var client = new PulseAudio(default);
            var devices = new List<MediaDevice>();
            client.Enumerate(MediaDeviceKind.Microphone, devices);
            client.Enumerate(MediaDeviceKind.Speaker, devices);
            return devices;
        }
        catch (Exception e) when (e is IOException or TimeoutException or DllNotFoundException or EntryPointNotFoundException)
        {
            return [];
        }
    }

    private void Enumerate(MediaDeviceKind kind, List<MediaDevice> devices)
    {
        // The name, index and description form the common prefix of pa_source_info and pa_sink_info.
        InfoCallback callback = (_, info, end, _) =>
        {
            if (end != 0 || info == 0) return;
            var head = Marshal.PtrToStructure<DeviceInfo>(info);
            string? name = Marshal.PtrToStringUTF8(head.Name);
            if (string.IsNullOrEmpty(name) || (kind == MediaDeviceKind.Microphone &&
                name.EndsWith(".monitor", StringComparison.Ordinal))) return;
            devices.Add(new(name, Marshal.PtrToStringUTF8(head.Description) ?? name, kind));
        };
        var op = kind == MediaDeviceKind.Microphone
            ? pa_context_get_source_info_list(context, callback, 0)
            : pa_context_get_sink_info_list(context, callback, 0);
        if (op == 0) throw new IOException("Cannot list PulseAudio devices.");
        try { WaitFor(() => pa_operation_get_state(op) != 0, default); }
        finally
        {
            pa_operation_cancel(op);
            pa_operation_unref(op);
            GC.KeepAlive(callback);
        }
    }

    private void Connect(string? name, bool recording, CancellationToken token)
    {
        var spec = new SampleSpec(3, 48000, 2); // PA_SAMPLE_S16LE
        stream = pa_stream_new(context, recording ? "Capture" : "Monitor", ref spec, 0);
        if (stream == 0) throw new IOException("Cannot create PulseAudio stream.");
        var attr = new BufferAttr(uint.MaxValue, 15360, uint.MaxValue, uint.MaxValue, 3840);
        // PA_STREAM_DONT_MOVE prevents automatic routing to an unselected endpoint on unplug.
        const int dontMove = 0x0200;
        int result = recording ? pa_stream_connect_record(stream, name!, ref attr, dontMove)
            : pa_stream_connect_playback(stream, name, ref attr, dontMove, 0, 0);
        if (result < 0) throw new IOException("Cannot connect to the requested PulseAudio device.");
        WaitFor(() => pa_stream_get_state(stream) == StreamReady, token);
    }

    public static void Read(string name, Action<short[]> receive, CancellationToken token)
    {
        using var client = new PulseAudio(token);
        client.Connect(name, true, token);
        while (!token.IsCancellationRequested)
        {
            client.Pump(token);
            if (pa_stream_peek(client.stream, out var data, out var bytes) < 0)
                throw new IOException("PulseAudio input failed.");
            if (bytes == 0) continue;
            if (bytes % 4 != 0) throw new IOException("Unaligned PulseAudio frame.");
            short[] pcm = new short[checked((int)(bytes / 2))];
            if (data != 0) Marshal.Copy(data, pcm, 0, pcm.Length);
            if (pa_stream_drop(client.stream) < 0) throw new IOException("PulseAudio input failed.");
            receive(pcm);
        }
    }

    public static unsafe void Play(string? name, Func<CancellationToken,short[]> next, CancellationToken token)
    {
        using var client = new PulseAudio(token);
        client.Connect(name, false, token);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        while (!token.IsCancellationRequested)
        {
            // The producer can wait indefinitely for incoming audio. Keep servicing the
            // PulseAudio loop on its owner thread and interrupt that wait on disconnect.
            var request = Task.Run(() => next(stop.Token), stop.Token);
            try
            {
                while (!request.IsCompleted) client.Pump(token);
            }
            catch
            {
                stop.Cancel();
                ((Task)request).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing).GetAwaiter().GetResult();
                throw;
            }
            short[] pcm = request.GetAwaiter().GetResult();
            if (pcm.Length == 0 || pcm.Length % 2 != 0) throw new ArgumentException("Expected stereo PCM16.", nameof(next));
            for (int offset = 0; offset < pcm.Length;)
            {
                client.Pump(token);
                nuint space = pa_stream_writable_size(client.stream);
                if (space == nuint.MaxValue) throw new IOException("PulseAudio output unavailable.");
                int count = (int)Math.Min((nuint)(pcm.Length - offset), space / 2) & ~1;
                if (count == 0) continue;
                fixed (short* samples = &pcm[offset])
                    if (pa_stream_write(client.stream, samples, (nuint)count * 2, 0, 0, 0) < 0)
                        throw new IOException("PulseAudio write failed.");
                offset += count;
            }
        }
    }

    public void Dispose()
    {
        if (stream != 0) { pa_stream_disconnect(stream); pa_stream_unref(stream); }
        if (context != 0) { pa_context_disconnect(context); pa_context_unref(context); }
        if (loop != 0) pa_mainloop_free(loop);
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct SampleSpec(int Format, uint Rate, byte Channels);
    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct BufferAttr(uint MaxLength, uint TargetLength, uint PreBuffer, uint MinRequest, uint Fragment);
    [StructLayout(LayoutKind.Sequential)]
    private struct DeviceInfo { public nint Name; public uint Index; public nint Description; }
    private delegate void InfoCallback(nint context, nint info, int end, nint user);

    [DllImport(Lib)] private static extern nint pa_mainloop_new();
    [DllImport(Lib)] private static extern nint pa_mainloop_get_api(nint loop);
    [DllImport(Lib)] private static extern int pa_mainloop_iterate(nint loop, int block, out int result);
    [DllImport(Lib)] private static extern void pa_mainloop_free(nint loop);
    [DllImport(Lib)] private static extern nint pa_context_new(nint api, string name);
    [DllImport(Lib)] private static extern int pa_context_connect(nint context, string? server, int flags, nint api);
    [DllImport(Lib)] private static extern int pa_context_get_state(nint context);
    [DllImport(Lib)] private static extern nint pa_context_get_source_info_list(nint context, InfoCallback callback, nint user);
    [DllImport(Lib)] private static extern nint pa_context_get_sink_info_list(nint context, InfoCallback callback, nint user);
    [DllImport(Lib)] private static extern void pa_context_disconnect(nint context);
    [DllImport(Lib)] private static extern void pa_context_unref(nint context);
    [DllImport(Lib)] private static extern int pa_operation_get_state(nint op);
    [DllImport(Lib)] private static extern void pa_operation_cancel(nint op);
    [DllImport(Lib)] private static extern void pa_operation_unref(nint op);
    [DllImport(Lib)] private static extern nint pa_stream_new(nint context, string name, ref SampleSpec spec, nint map);
    [DllImport(Lib)] private static extern int pa_stream_get_state(nint stream);
    [DllImport(Lib)] private static extern int pa_stream_connect_record(nint stream, string name, ref BufferAttr attr, int flags);
    [DllImport(Lib)] private static extern int pa_stream_connect_playback(nint stream, string? name, ref BufferAttr attr, int flags, nint volume, nint sync);
    [DllImport(Lib)] private static extern int pa_stream_peek(nint stream, out nint data, out nuint bytes);
    [DllImport(Lib)] private static extern int pa_stream_drop(nint stream);
    [DllImport(Lib)] private static extern nuint pa_stream_writable_size(nint stream);
    [DllImport(Lib)] private static extern unsafe int pa_stream_write(nint stream, short* data, nuint size, nint free, long offset, int seek);
    [DllImport(Lib)] private static extern int pa_stream_disconnect(nint stream);
    [DllImport(Lib)] private static extern void pa_stream_unref(nint stream);
}
