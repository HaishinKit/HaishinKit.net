using HaishinKit.Interop.Windows;
using static HaishinKit.Interop.Windows.ComInterop;
using HaishinKit.Codecs;
using System.Runtime.InteropServices;

namespace HaishinKit.Interop.MediaFoundation;

// The slots below follow the Windows SDK interfaces in mfobjects.h and mftransform.h.
internal static unsafe partial class Mf
{
    public static readonly Guid VideoEncoder = new("6ca50344-051a-4ded-9779-a43305165e35");
    public static readonly Guid AudioEncoder = new("93af0c51-2275-45d2-a35b-f2ba21caed00");
    private static readonly Guid TransformInterface = new("bf94c121-5b05-4e6f-8000-ba598961414d");
    private static readonly Guid DecodeTimestamp = new("73a954d4-09e2-4861-befc-94bd97c08e6e");
    private static readonly Guid CodecApi = new("901db4c7-31ce-41a2-85dc-8fa0bf41b8da");

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct UInt32Variant
    {
        [FieldOffset(0)] public ushort Type;
        [FieldOffset(8)] public uint Value;
    }

    [DllImport("mfplat.dll")] private static extern int MFStartup(uint version, uint flags);
    [DllImport("mfplat.dll")] private static extern int MFShutdown();
    [DllImport("mfplat.dll")] private static extern int MFCreateMediaType(out nint mediaType);
    [DllImport("mfplat.dll")] private static extern int MFCreateSample(out nint sample);
    [DllImport("mfplat.dll")] private static extern int MFCreateAlignedMemoryBuffer(uint length, uint alignmentMask, out nint buffer);

    internal sealed class Runtime : IDisposable
    {
        public Runtime()
        {
            Check(CoInitializeEx(0, 0));
            try { Check(MFStartup(0x00020070, 0)); }
            catch { CoUninitialize(); throw; }
        }

        public void Dispose()
        {
            MFShutdown();
            CoUninitialize();
        }
    }

    public static ComObject CreateTransform(Guid clsid)
    {
        Check(CoCreateInstance(in clsid, 0, 1, in TransformInterface, out nint instance));
        return new ComObject(instance);
    }

    public static ComObject CreateType()
    {
        Check(MFCreateMediaType(out nint type));
        return new ComObject(type);
    }

    // A transform may retain native input samples. Keep each native reference independent
    // while avoiding heap wrappers for references that never leave the current call.
    internal readonly ref struct ScopedReference(nint pointer)
    {
        public nint Pointer => pointer;
        public void Dispose() => Release(pointer);
    }

    private static nint CreateSamplePointer()
    {
        Check(MFCreateSample(out nint sample));
        return sample;
    }

    private static ScopedReference CreateBuffer(uint length, uint alignment)
    {
        Check(MFCreateAlignedMemoryBuffer(length, alignment == 0 ? 0 : alignment - 1, out nint buffer));
        return new(buffer);
    }

    // IMFAttributes
    public static void SetGuid(nint type, Guid key, Guid value) =>
        Check(((delegate* unmanaged[Stdcall]<nint, Guid*, Guid*, int>)Slot(type, 24))(type, &key, &value));

    public static void SetUInt32(nint type, Guid key, uint value) =>
        Check(((delegate* unmanaged[Stdcall]<nint, Guid*, uint, int>)Slot(type, 21))(type, &key, value));

    public static void SetRatio(nint type, Guid key, uint numerator, uint denominator) =>
        SetUInt64(type, key, ((ulong)numerator << 32) | denominator);

    private static void SetUInt64(nint type, Guid key, ulong value) =>
        Check(((delegate* unmanaged[Stdcall]<nint, Guid*, ulong, int>)Slot(type, 22))(type, &key, value));

    internal static void SetCodecUInt32(nint transform, Guid key, uint value)
    {
        Guid iid = CodecApi;
        int query = Marshal.QueryInterface(transform, in iid, out nint pointer);
        if (query == unchecked((int)0x80004002)) // E_NOINTERFACE
            throw new NotSupportedException("The Media Foundation encoder does not expose ICodecAPI.");
        Check(query);
        using var codec = new ComObject(pointer);
        var variant = new UInt32Variant { Type = 19, Value = value }; // VT_UI4
        int result = ((delegate* unmanaged[Stdcall]<nint, Guid*, UInt32Variant*, int>)Slot(pointer, 9))(pointer, &key, &variant);
        // S_FALSE (read-only), E_NOTIMPL, E_INVALIDARG (unsupported property or value).
        if (result is 1 or unchecked((int)0x80004001) or unchecked((int)0x80070057))
            throw new NotSupportedException($"The Media Foundation encoder did not accept codec setting {key}.");
        Check(result);
    }

    public static byte[]? ReadBlob(nint type, Guid key)
    {
        uint length;
        int result = ((delegate* unmanaged[Stdcall]<nint, Guid*, uint*, int>)Slot(type, 14))(type, &key, &length);
        if (result < 0 || length == 0)
            return null;
        byte[] value = new byte[length];
        fixed (byte* buffer = value)
            Check(((delegate* unmanaged[Stdcall]<nint, Guid*, byte*, uint, uint*, int>)Slot(type, 15))(type, &key, buffer, length, null));
        return value;
    }

    internal static void SetBlob(nint type, Guid key, ReadOnlySpan<byte> value)
    {
        fixed (byte* bytes = value)
            Check(((delegate* unmanaged[Stdcall]<nint, Guid*, byte*, uint, int>)Slot(type, 26))(type, &key, bytes, (uint)value.Length));
    }

    // IMFTransform
    public static void SetType(nint transform, nint type, bool input) =>
        Check(((delegate* unmanaged[Stdcall]<nint, uint, nint, uint, int>)Slot(transform, input ? 15 : 16))(transform, 0, type, 0));

    public static ComObject GetOutputType(nint transform)
    {
        nint type;
        Check(((delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)Slot(transform, 18))(transform, 0, &type));
        return new ComObject(type);
    }

    public static void Message(nint transform, uint message) =>
        Check(((delegate* unmanaged[Stdcall]<nint, uint, nuint, int>)Slot(transform, 23))(transform, message, 0));

    public static void Push(nint transform, ReadOnlySpan<byte> input, long timestamp, long duration, long? decodeTimestamp = null)
    {
        using var sample = CreatePacket(input, timestamp, duration, decodeTimestamp);
        Check(((delegate* unmanaged[Stdcall]<nint, uint, nint, uint, int>)Slot(transform, 24))(transform, 0, sample.Pointer, 0));
    }

    internal static ScopedReference CreatePacket(ReadOnlySpan<byte> input, long timestamp, long duration, long? decodeTimestamp) =>
        new(CreatePacketPointer(input, timestamp, duration, decodeTimestamp));

    private static nint CreatePacketPointer(ReadOnlySpan<byte> input, long timestamp, long duration, long? decodeTimestamp)
    {
        using var buffer = CreateBuffer((uint)input.Length, 0);
        nint value = buffer.Pointer;
        byte* bytes;
        Check(((delegate* unmanaged[Stdcall]<nint, byte**, uint*, uint*, int>)Slot(value, 3))(value, &bytes, null, null));
        try { input.CopyTo(new Span<byte>(bytes, input.Length)); }
        finally { Check(((delegate* unmanaged[Stdcall]<nint, int>)Slot(value, 4))(value)); }
        Check(((delegate* unmanaged[Stdcall]<nint, uint, int>)Slot(value, 6))(value, (uint)input.Length));
        nint packet = CreateSamplePointer();
        try
        {
            AddBuffer(packet, value);
            Check(((delegate* unmanaged[Stdcall]<nint, long, int>)Slot(packet, 36))(packet, timestamp));
            Check(((delegate* unmanaged[Stdcall]<nint, long, int>)Slot(packet, 38))(packet, duration));
            if (decodeTimestamp is long dts)
                SetUInt64(packet, DecodeTimestamp, unchecked((ulong)dts));
            return packet;
        }
        catch
        {
            Release(packet);
            throw;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct OutputInfo
    {
        public uint Flags;
        public uint Size;
        public uint Alignment;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct OutputBuffer
    {
        public uint StreamId;
        public nint Sample;
        public uint Status;
        public nint Events;
    }


    public static EncodedSample? Pull(nint transform, uint minimumBufferBytes = 0, Func<int, byte[]>? rent = null)
    {
        EncodedPacketWriter writer = new(null, rent);
        long? offset = null;
        PullInto(transform, ref writer, null, ref offset, minimumBufferBytes);
        return writer.Single;
    }

    // Some D3D-aware decoders still request a caller-provided system-memory
    // sample after negotiating a particular stream or changing resolution.
    private static ScopedReference PrepareOutputSample(nint transform, uint minimumBufferBytes = 0)
    {
        OutputInfo info;
        Check(((delegate* unmanaged[Stdcall]<nint, uint, OutputInfo*, int>)Slot(transform, 7))(transform, 0, &info));
        const uint ProvidesSamples = 0x100;
        const uint CanProvideSamples = 0x200;
        if ((info.Flags & (ProvidesSamples | CanProvideSamples)) != 0) return default;
        using var buffer = CreateBuffer(Math.Max(info.Size, minimumBufferBytes), info.Alignment);
        nint sample = CreateSamplePointer();
        try
        {
            AddBuffer(sample, buffer.Pointer);
            return new(sample);
        }
        catch { Release(sample); throw; }
    }

    internal static bool PullInto(nint transform, ref EncodedPacketWriter writer,
        long? firstInputTime, ref long? timestampOffset, uint minimumBufferBytes = 0)
    {
        using var sample = PrepareOutputSample(transform, minimumBufferBytes);
        var output = new OutputBuffer { Sample = sample.Pointer };
        uint status;
        int hr = ((delegate* unmanaged[Stdcall]<nint, uint, uint, OutputBuffer*, uint*, int>)Slot(transform, 25))(
            transform, 0, 1, &output, &status);
        Release(output.Events);
        using var provided = new ScopedReference(output.Sample != sample.Pointer ? output.Sample : 0);
        if (hr == unchecked((int)0xC00D6D72)) // MF_E_TRANSFORM_NEED_MORE_INPUT
            return false;
        Check(hr);
        if (output.Sample == 0)
            throw new InvalidOperationException("The encoder returned an empty sample.");
        ReadPacketInto(output.Sample, ref writer, firstInputTime, ref timestampOffset);
        return true;
    }

    private static void AddBuffer(nint sample, nint buffer) =>
        Check(((delegate* unmanaged[Stdcall]<nint, nint, int>)Slot(sample, 42))(sample, buffer));

    internal static EncodedSample ReadPacket(nint sample)
    {
        EncodedPacketWriter writer = default;
        long? offset = null;
        ReadPacketInto(sample, ref writer, null, ref offset);
        return writer.Single!;
    }

    private static void ReadPacketInto(nint sample, ref EncodedPacketWriter writer,
        long? firstInputTime, ref long? timestampOffset)
    {
        long time;
        Check(((delegate* unmanaged[Stdcall]<nint, long*, int>)Slot(sample, 35))(sample, &time));
        nint pointer;
        Check(((delegate* unmanaged[Stdcall]<nint, nint*, int>)Slot(sample, 41))(sample, &pointer));
        using var buffer = new ScopedReference(pointer);
        byte* bytes;
        uint length;
        Check(((delegate* unmanaged[Stdcall]<nint, byte**, uint*, uint*, int>)Slot(pointer, 3))(pointer, &bytes, null, &length));
        try
        {
            Guid key = DecodeTimestamp;
            ulong decode;
            int result = ((delegate* unmanaged[Stdcall]<nint, Guid*, ulong*, int>)Slot(sample, 8))(sample, &key, &decode);
            long? dts = result >= 0 ? unchecked((long)decode) : null;
            if (firstInputTime is long first)
            {
                // Some MFTs shift both clocks for reordering. Keep the mixer epoch.
                long offset = timestampOffset ??= time - first;
                time -= offset;
                dts -= offset;
            }
            writer.Add(new ReadOnlySpan<byte>(bytes, checked((int)length)), time, dts);
        }
        finally { Check(((delegate* unmanaged[Stdcall]<nint, int>)Slot(pointer, 4))(pointer)); }
    }
}
