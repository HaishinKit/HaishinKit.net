using System.Runtime.InteropServices;
using HaishinKit.Interop.Windows;
using HaishinKit.Mixer.Audio;
using static HaishinKit.Interop.Windows.ComInterop;

namespace HaishinKit.Mixer.Devices.Wasapi;

// MMDevice endpoint IDs survive enumeration order changes. Open the default only
// when requested explicitly and never redirect a missing device to another output.
internal static unsafe class WasapiAudioOutput
{
    internal const string Prefix = "wasapi:";
    const string Backend = "WASAPI";
    const uint Render = 0, Multimedia = 1, Active = 1;
    const uint EventCallback = 0x40000, AutoConvertPcm = 0x80000000, SrcDefaultQuality = 0x08000000;

    [DllImport("ole32.dll")] static extern int PropVariantClear(PropVariant* value);

    // Preserve the audio-specific IOException contract for endpoint failures.
    static void Check(int result)
    {
        if (result < 0) throw Failure(result);
    }

    static IOException Failure(int result) => new($"Windows audio output failed (HRESULT 0x{result:X8}).", result);

    // The COM slots below follow mmdeviceapi.h, propsys.h and audioclient.h.
    static ComObject CreateEnumerator()
    {
        Guid clsid = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
        Guid iid = new("A95664D2-9614-4F35-A746-DE8DB63617E6");
        Check(CoCreateInstance(in clsid, 0, 1, in iid, out var enumerator));
        return new(enumerator);
    }

    internal static void Discover(EndpointDiscovery scan) =>
        scan.Probe(Backend, () => Enumerate(scan), MediaDeviceKind.Speaker);

    static void Enumerate(EndpointDiscovery scan)
    {
        Check(CoInitializeEx(0, 0));
        try
        {
            using var enumerator = CreateEnumerator();
            nint collection;
            Check(((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, int>)Slot(enumerator.Pointer, 3))(
                enumerator.Pointer, Render, Active, &collection));
            using var endpoints = new ComObject(collection);
            uint count;
            Check(((delegate* unmanaged[Stdcall]<nint, uint*, int>)Slot(collection, 3))(collection, &count));
            for (uint index = 0; index < count; ++index)
                scan.Probe(Backend, () => ReadEndpoint(scan, endpoints.Pointer, index), MediaDeviceKind.Speaker);
        }
        finally { CoUninitialize(); }
    }

    // A device may disappear between taking the snapshot and reading its ID.
    static void ReadEndpoint(EndpointDiscovery scan, nint collection, uint index)
    {
        nint device, idPointer;
        Check(((delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)Slot(collection, 4))(collection, index, &device));
        using var endpoint = new ComObject(device);
        Check(((delegate* unmanaged[Stdcall]<nint, nint*, int>)Slot(device, 5))(device, &idPointer));
        string? id;
        try { id = Marshal.PtrToStringUni(idPointer); }
        finally { Marshal.FreeCoTaskMem(idPointer); }
        scan.AddWindowsEndpoint(Backend, MediaDeviceKind.Speaker, Prefix, id, () => FriendlyName(endpoint.Pointer));
    }

    [StructLayout(LayoutKind.Sequential)]
    struct PropertyKey { public Guid Format; public uint Id; }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    struct PropVariant
    {
        [FieldOffset(0)] public ushort Type;
        [FieldOffset(8)] public nint Text;
    }

    static string? FriendlyName(nint device)
    {
        nint store;
        Check(((delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)Slot(device, 4))(device, 0, &store));
        using var properties = new ComObject(store);
        var key = new PropertyKey { Format = new("A45C254E-DF1C-4EFD-8020-67D146A850E0"), Id = 14 }; // PKEY_Device_FriendlyName
        PropVariant value = default;
        try
        {
            Check(((delegate* unmanaged[Stdcall]<nint, PropertyKey*, PropVariant*, int>)Slot(store, 5))(store, &key, &value));
            return value.Type == 31 ? Marshal.PtrToStringUni(value.Text) : null;
        }
        finally { PropVariantClear(&value); }
    }

    static ComObject OpenDevice(string? id)
    {
        using var enumerator = CreateEnumerator();
        nint device;
        if (id is null)
            Check(((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, int>)Slot(enumerator.Pointer, 4))(
                enumerator.Pointer, Render, Multimedia, &device));
        else
            fixed (char* name = id)
                Check(((delegate* unmanaged[Stdcall]<nint, char*, nint*, int>)Slot(enumerator.Pointer, 5))(
                    enumerator.Pointer, name, &device));
        return new(device);
    }

    static ComObject Activate(nint device)
    {
        // GetDevice accepts capture IDs too. Validate the endpoint before activation.
        Guid endpointId = new("1BE09788-6894-4089-8586-9A2A6C265AC5");
        Check(Marshal.QueryInterface(device, in endpointId, out var endpoint));
        using var info = new ComObject(endpoint);
        uint flow;
        Check(((delegate* unmanaged[Stdcall]<nint, uint*, int>)Slot(endpoint, 3))(endpoint, &flow));
        if (flow != Render) throw new ArgumentException("Choose a Windows speaker output.");

        Guid clientId = new("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2");
        nint client;
        Check(((delegate* unmanaged[Stdcall]<nint, Guid*, uint, nint, nint*, int>)Slot(device, 3))(
            device, &clientId, 23, 0, &client)); // CLSCTX_ALL
        return new(client);
    }

    [StructLayout(LayoutKind.Sequential, Pack = 2)]
    struct WaveFormat
    {
        public ushort Tag, Channels;
        public uint SamplesPerSecond, BytesPerSecond;
        public ushort BlockAlign, BitsPerSample, ExtraSize;
    }

    internal static void Play(string? id, Func<CancellationToken, short[]> next, CancellationToken token)
    {
        Check(CoInitializeEx(0, 0));
        try
        {
            using var device = OpenDevice(id);
            using var ready = new AutoResetEvent(false);
            using var client = Activate(device.Pointer);
            RenderPcm(client.Pointer, ready, next, token);
        }
        finally { CoUninitialize(); }
    }

    static uint CurrentPadding(nint client)
    {
        uint queued;
        Check(((delegate* unmanaged[Stdcall]<nint, uint*, int>)Slot(client, 6))(client, &queued));
        return queued;
    }

    static void RenderPcm(nint client, AutoResetEvent ready, Func<CancellationToken, short[]> next, CancellationToken token)
    {
        var format = new WaveFormat
        {
            Tag = 1, Channels = 2, SamplesPerSecond = 48_000, BitsPerSample = 16,
            BlockAlign = 4, BytesPerSecond = 48_000 * 4
        };
        // Shared event-driven streams use the engine period and buffer size (both durations zero).
        Check(((delegate* unmanaged[Stdcall]<nint, uint, uint, long, long, WaveFormat*, Guid*, int>)Slot(client, 3))(
            client, 0, EventCallback | AutoConvertPcm | SrcDefaultQuality, 0, 0, &format, null));
        Check(((delegate* unmanaged[Stdcall]<nint, nint, int>)Slot(client, 13))(client, ready.SafeWaitHandle.DangerousGetHandle()));
        uint bufferSize;
        Check(((delegate* unmanaged[Stdcall]<nint, uint*, int>)Slot(client, 4))(client, &bufferSize));
        uint capacity = bufferSize;
        Guid rendererId = new("F294ACFC-3146-4483-A7BF-ADDCA7C260E2");
        nint renderService;
        Check(((delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)Slot(client, 14))(client, &rendererId, &renderService));
        using var service = new ComObject(renderService);
        WaitHandle[] waits = [token.WaitHandle, ready];
        bool started = false;
        try
        {
            // A source can wait indefinitely, even before Start. Only a failed
            // IAudioClient call indicates a problem while waiting for PCM.
            using var source = new SpeakerSource(next, token, 250, () => CurrentPadding(client));
            source.Run(samples =>
            {
                nint renderer = service.Pointer;
                var progress = new SpeakerWriteProgress(samples, nameof(next));
                while (progress.HasRemaining && !token.IsCancellationRequested)
                {
                    uint queued = CurrentPadding(client);
                    if (queued >= capacity)
                    {
                        if (WaitHandle.WaitAny(waits, progress.WaitMilliseconds("Windows", token)) == 0) return;
                        continue;
                    }

                    // Never call the source or wait while a packet is checked out.
                    var chunk = progress.Writable(capacity - queued, out uint frames);
                    short* buffer;
                    Check(((delegate* unmanaged[Stdcall]<nint, uint, short**, int>)Slot(renderer, 3))(renderer, frames, &buffer));
                    chunk.CopyTo(new Span<short>(buffer, chunk.Length));
                    Check(((delegate* unmanaged[Stdcall]<nint, uint, uint, int>)Slot(renderer, 4))(renderer, frames, 0));
                    progress.Advance(frames);
                    if (!started)
                    {
                        Check(((delegate* unmanaged[Stdcall]<nint, int>)Slot(client, 10))(client));
                        started = true;
                    }
                }
            });
        }
        finally
        {
            if (started) ((delegate* unmanaged[Stdcall]<nint, int>)Slot(client, 11))(client);
        }
    }
}
