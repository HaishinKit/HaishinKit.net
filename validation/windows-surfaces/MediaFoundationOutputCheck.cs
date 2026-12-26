using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using HaishinKit.Codecs;

// Exercise output negotiation and host packing without activating a Windows decoder.
internal static unsafe class MediaFoundationOutputCheck
{
    struct Transform
    {
        public void** Methods;
        public Format* Output;
        public uint Flags;
        public int Selections;
    }

    struct Format
    {
        public void** Methods;
        public Guid Wanted;
        public ulong Size;
        public uint Index, Stride, Matrix;
        public int Releases;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    static int Offer(Transform* self, uint stream, uint index, Format** type)
    {
        if (index > 1) return unchecked((int)0xc00d36b9);
        *type = self->Output;
        self->Output->Index = index;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    static int Select(Transform* self, uint stream, Format* type, uint flags)
    {
        if (type != self->Output || type->Index != 1) return -1;
        self->Selections++;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    static int OutputInfo(Transform* self, uint stream, uint* info) { *info = self->Flags; return 0; }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    static uint Release(Format* self) { self->Releases++; return 0; }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    static int Subtype(Format* self, Guid* key, Guid* value)
    {
        if (*key != new Guid("f7e34c9a-42e8-4714-b74b-cb29d72c35e5")) return -1;
        *value = self->Index == 0 ? Guid.Empty : self->Wanted;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    static int Size(Format* self, Guid* key, ulong* value)
    {
        *value = self->Size;
        return *key == new Guid("1652c33d-d6b2-4012-b834-72030849a37d") && *value != 0 ? 0 : -1;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    static int Attribute(Format* self, Guid* key, uint* value)
    {
        if (*key == new Guid("3e23d450-2c75-4d25-a00e-b91670d12327")) *value = self->Matrix;
        else if (*key == new Guid("644b4e48-1e02-4516-b0eb-c01ca9d49ac6") && self->Stride != 0) *value = self->Stride;
        else return unchecked((int)0xc00d36e6);
        return 0;
    }

    public static void Run()
    {
        void** mft = stackalloc void*[17];
        mft[7] = (delegate* unmanaged[Stdcall]<Transform*, uint, uint*, int>)&OutputInfo;
        mft[14] = (delegate* unmanaged[Stdcall]<Transform*, uint, uint, Format**, int>)&Offer;
        mft[16] = (delegate* unmanaged[Stdcall]<Transform*, uint, Format*, uint, int>)&Select;
        void** media = stackalloc void*[11];
        media[2] = (delegate* unmanaged[Stdcall]<Format*, uint>)&Release;
        media[7] = (delegate* unmanaged[Stdcall]<Format*, Guid*, uint*, int>)&Attribute;
        media[8] = (delegate* unmanaged[Stdcall]<Format*, Guid*, ulong*, int>)&Size;
        media[10] = (delegate* unmanaged[Stdcall]<Format*, Guid*, Guid*, int>)&Subtype;

        const string ns = "HaishinKit.Codecs.MediaFoundation.";
        const BindingFlags hidden = BindingFlags.NonPublic | BindingFlags.Instance;
        var assembly = typeof(VideoCodec).Assembly;
        var layout = assembly.GetType(ns + "MfVideoDecoderOutput", true)!;
        byte[] Pack(byte[] data, int width, int height, int stride, bool p010, bool dxgi,
            (int Left, int Top, int Width, int Height)? crop = null)
        {
            object target = Activator.CreateInstance(layout, [width, height, stride, p010, crop ?? (0, 0, width, height), null])!;
            return layout.GetMethod("Pack", hidden)!.CreateDelegate<Func<ReadOnlySpan<byte>, bool, byte[]>>(target)(data, dxgi);
        }
        foreach (bool p010 in new[] { false, true })
        {
            var type = assembly.GetType(ns + (p010 ? "HlgP010Decoder" : "H264PlaybackDecoder"), true)!;
            using var decoder = (IDisposable)(p010 ? RuntimeHelpers.GetUninitializedObject(type) :
                Activator.CreateInstance(type, [null, false, true, null, null, null, false, true])!);
            if (p010) type.GetField("requireMediaFoundation", hidden)!.SetValue(decoder, true);
            var set = type.GetMethod("SetVideoOutput", hidden)!.CreateDelegate<Action<nint>>(decoder);
            int Field(string name) => (int)type.GetField(name, hidden)!.GetValue(decoder)!;
            int bytes = p010 ? 8 : 4;
            var format = new Format { Methods = media, Size = (4UL << 32) | 2, Wanted = p010
                ? new("30313050-0000-0010-8000-00aa00389b71") : new("3231564e-0000-0010-8000-00aa00389b71") };
            var transform = new Transform { Methods = mft, Output = &format, Flags = 0x100 };
            nint pointer = (nint)(&transform);
            set(pointer);
            if (Field("width") != 4 || Field("height") != 2 || Field("stride") != bytes)
                throw new InvalidDataException("Incorrect default decoder stride or size.");
            var checkedColor = type.GetField("colorChecked", hidden);
            if (p010) checkedColor!.SetValue(decoder, true);
            format.Stride = (uint)(bytes + 2);
            transform.Flags = 0x200;
            set(pointer);
            if (Field("stride") != bytes + 2 || p010 && (bool)checkedColor!.GetValue(decoder)!)
                throw new InvalidDataException("Stale stride or color after stream change.");
            int stride = Field("stride");
            format.Size = format.Stride = 0;
            transform.Flags = 0;
            Reject<NotSupportedException>(() => set(pointer));
            if (transform.Selections != 3 || format.Releases != 6 || Field("stride") != stride)
                throw new InvalidDataException("Incorrect selection, stride or reference count after sample rejection.");
            transform.Flags = 0x100;
            set(pointer);
            if (Field("width") != 0 || Field("height") != 0 || Field("stride") != 0)
                throw new InvalidDataException("Stale layout after missing size and stride attributes.");
            if (!p010)
            {
                format.Matrix = 4;
                Reject<NotSupportedException>(() => set(pointer));
                if (format.Releases != 10) throw new InvalidDataException("Leaked rejected color type.");
            }

            byte[] padded = Enumerable.Range(0, stride * 3).Select(i => (byte)i).ToArray();
            byte[] packed = Pack(padded, 4, 2, stride, p010, false);
            if (!packed.SequenceEqual(padded.Where((_, i) => i % stride < bytes)) ||
                !Pack(packed, 4, 2, bytes, p010, false).SequenceEqual(packed) ||
                !Pack(packed, 4, 2, stride, p010, true).SequenceEqual(packed))
                throw new InvalidDataException("Incorrect luma/chroma packing or contiguous DXGI output.");
            Reject<InvalidDataException>(() => Pack(packed, 4, 2, stride, p010, false));
            Reject<InvalidDataException>(() => Pack(padded[..^1], 4, 2, stride, p010, true));
        }
        // An AVC decoder may expose the full coded height even for a packed DXGI lock.
        var avc = new byte[640 * 368 * 3 / 2];
        for (int i = 0; i < 640 * 368; i++) avc[i] = (byte)(i / 640 % 251);
        avc.AsSpan(640 * 368).Fill(173);
        var displayed = Pack(avc, 640, 368, 672, false, true, (0, 0, 640, 360));
        if (displayed.Length != 640 * 360 * 3 / 2 || !displayed.AsSpan(0, 640 * 360).SequenceEqual(avc.AsSpan(0, 640 * 360)) ||
            displayed.AsSpan(640 * 360).ContainsAnyExcept((byte)173))
            throw new InvalidDataException("Coded AVC padding leaked into the displayed luma or chroma.");

        // Coded 6x6 NV12 with two padding bytes per row, displayed at (2, 2).
        var coded = Enumerable.Range(0, 8 * 9).Select(i => (byte)i).ToArray();
        if (!Pack(coded, 6, 6, 8, false, false, (2, 2, 2, 2)).AsSpan().SequenceEqual<byte>([18, 19, 26, 27, 58, 59]))
            throw new InvalidDataException("Incorrect display aperture or chroma origin.");
        Reject<InvalidDataException>(() => Pack(coded, 6, 6, 8, false, false, (2, 2, 2, 6)));
        Reject<InvalidDataException>(() => Pack(coded, 6, 6, 8, false, false, (1, 2, 2, 2)));
        Reject<ArgumentException>(() => Pack([], 1, 2, 1, false, true));
        Reject<InvalidDataException>(() => Pack([], 1, 2, 2, true, true));
        Reject<OverflowException>(() => Pack([], int.MaxValue, 2, 2, true, true));
        Console.WriteLine("PASS: Media Foundation NV12/P010 output changes, sample policy, color and host packing.");
    }

    static void Reject<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new InvalidDataException($"Expected {typeof(T).Name}.");
    }
}
