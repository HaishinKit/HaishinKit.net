using HaishinKit.Interop.Windows;
namespace HaishinKit.Interop.MediaFoundation;

internal static class MfMediaType
{
    private static readonly Guid Major = new("48eba18e-f8c9-4687-bf11-0a74c9f96a8f");
    private static readonly Guid Subtype = new("f7e34c9a-42e8-4714-b74b-cb29d72c35e5");

    internal static readonly Guid ChannelCount = new("37e48bf5-645e-4c5b-89de-ada9e29b696a");
    internal static readonly Guid SampleRate = new("5faeeae7-0290-4c31-9e8a-c534f68d9dba");
    private static readonly Guid Bits = new("f2deb57f-40fa-4764-aa33-ed4f2d1ff669");
    internal static readonly Guid BytesPerSecond = new("1aab75c8-cfef-451c-ab95-ac034b8e1731");
    internal static readonly Guid BlockAlign = new("322de230-9eeb-43bd-ab7a-ff412251541d");

    internal static void SetAudioType(nint type, uint subtype, uint rate, uint channels)
    {
        SetFormat(type, 0x73647561, subtype); // auds
        Mf.SetUInt32(type, ChannelCount, channels);
        Mf.SetUInt32(type, SampleRate, rate);
        Mf.SetUInt32(type, Bits, 16);
    }

    internal static ComObject CreatePcmType(uint rate, uint channels)
    {
        var type = Mf.CreateType();
        try
        {
            SetAudioType(type.Pointer, 1, rate, channels); // PCM
            Mf.SetUInt32(type.Pointer, BlockAlign, channels * sizeof(short));
            Mf.SetUInt32(type.Pointer, BytesPerSecond, rate * channels * sizeof(short));
            return type;
        }
        catch
        {
            type.Dispose();
            throw;
        }
    }

    public static void SetFormat(nint type, uint major, uint subtype)
    {
        Mf.SetGuid(type, Major, BaseGuid(major));
        Mf.SetGuid(type, Subtype, BaseGuid(subtype));
    }

    private static Guid BaseGuid(uint format) =>
        new((int)format, 0, 0x0010, 0x80, 0, 0, 0xaa, 0, 0x38, 0x9b, 0x71);
}
