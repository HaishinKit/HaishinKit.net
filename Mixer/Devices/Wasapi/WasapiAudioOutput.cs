using System.Runtime.InteropServices;
using HaishinKit.Interop.Windows;
using static HaishinKit.Interop.Windows.ComInterop;

namespace HaishinKit.Mixer.Devices.Wasapi;

// MMDevice endpoint IDs survive enumeration order changes. Open the default only
// when requested explicitly and never redirect a missing device to another output.
internal static unsafe class WasapiAudioOutput
{
    internal const string Prefix = "wasapi:";
    const uint Render = 0, Multimedia = 1, Active = 1;
    const uint EventCallback = 0x40000, AutoConvertPcm = 0x80000000, SrcDefaultQuality = 0x08000000;

    [DllImport("ole32.dll")] static extern int PropVariantClear(PropVariant* value);

    // Preserve the audio-specific IOException contract for endpoint failures.
    static void Check(int result)
    {
        if (result < 0) throw new IOException($"Windows audio output failed (HRESULT 0x{result:X8}).");
    }

    // The COM slots below follow mmdeviceapi.h, propsys.h and audioclient.h.
    static ComObject CreateEnumerator()
    {
        Guid clsid = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
        Guid iid = new("A95664D2-9614-4F35-A746-DE8DB63617E6");
        Check(CoCreateInstance(in clsid, 0, 1, in iid, out var enumerator));
        return new(enumerator);
    }

    internal static IReadOnlyList<MediaDevice> ListDevices()
    {
        var devices = new List<MediaDevice>();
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
            {
                // A device may disappear between taking the snapshot and reading its ID.
                nint device, idPointer;
                if (((delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)Slot(collection, 4))(collection, index, &device) < 0)
                    continue;
                using var endpoint = new ComObject(device);
                if (((delegate* unmanaged[Stdcall]<nint, nint*, int>)Slot(device, 5))(device, &idPointer) < 0)
                    continue;
                string? id;
                try { id = Marshal.PtrToStringUni(idPointer); }
                finally { Marshal.FreeCoTaskMem(idPointer); }
                if (string.IsNullOrWhiteSpace(id)) continue;
                string? name = FriendlyName(device);
                devices.Add(new(Prefix + id, string.IsNullOrWhiteSpace(name) ? id : name, MediaDeviceKind.Speaker));
            }
        }
        catch (IOException) { } // A stopped audio service must not hide cameras and screens.
        finally { CoUninitialize(); }
        return devices;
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
        if (((delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)Slot(device, 4))(device, 0, &store) < 0)
            return null;
        using var properties = new ComObject(store);
        var key = new PropertyKey { Format = new("A45C254E-DF1C-4EFD-8020-67D146A850E0"), Id = 14 }; // PKEY_Device_FriendlyName
        PropVariant value = default;
        try
        {
            int result = ((delegate* unmanaged[Stdcall]<nint, PropertyKey*, PropVariant*, int>)Slot(store, 5))(store, &key, &value);
            return result >= 0 && value.Type == 31 ? Marshal.PtrToStringUni(value.Text) : null;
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
        uint capacity;
        Check(((delegate* unmanaged[Stdcall]<nint, uint*, int>)Slot(client, 4))(client, &capacity));
        Guid rendererId = new("F294ACFC-3146-4483-A7BF-ADDCA7C260E2");
        nint renderer;
        Check(((delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)Slot(client, 14))(client, &rendererId, &renderer));
        using var service = new ComObject(renderer);
        WaitHandle[] waits = [token.WaitHandle, ready];
        bool started = false;
        try
        {
            while (!token.IsCancellationRequested)
            {
                var samples = next(token);
                if (samples.Length is 0 or > 2048 || samples.Length % 2 != 0)
                    throw new ArgumentException("Expected 1 to 1024 stereo frames.");
                int offset = 0;
                while (offset < samples.Length && !token.IsCancellationRequested)
                {
                    uint queued;
                    Check(((delegate* unmanaged[Stdcall]<nint, uint*, int>)Slot(client, 6))(client, &queued));
                    if (queued >= capacity)
                    {
                        int signal = WaitHandle.WaitAny(waits, 3000);
                        if (signal == 0) return;
                        if (signal == WaitHandle.WaitTimeout) throw new IOException("The Windows speaker stopped responding.");
                        continue;
                    }

                    // Never call the source or wait while a packet is checked out.
                    uint frames = Math.Min(capacity - queued, (uint)(samples.Length - offset) / 2);
                    int length = (int)frames * 2;
                    short* buffer;
                    Check(((delegate* unmanaged[Stdcall]<nint, uint, short**, int>)Slot(renderer, 3))(renderer, frames, &buffer));
                    samples.AsSpan(offset, length).CopyTo(new Span<short>(buffer, length));
                    Check(((delegate* unmanaged[Stdcall]<nint, uint, uint, int>)Slot(renderer, 4))(renderer, frames, 0));
                    offset += length;
                    if (!started)
                    {
                        Check(((delegate* unmanaged[Stdcall]<nint, int>)Slot(client, 10))(client));
                        started = true;
                    }
                }
            }
        }
        finally
        {
            if (started) ((delegate* unmanaged[Stdcall]<nint, int>)Slot(client, 11))(client);
        }
    }
}
