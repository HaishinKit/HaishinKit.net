using System.Text;
using AmfObject = System.Collections.Generic.Dictionary<string, object?>;

namespace HaishinKit.Streaming.Rtmp;

// Enhanced RTMP v2, Metadata Frame. A video tag carries AMF name/value pairs in
// decode order, independently of the onMetaData callback on the data channel.
internal static class RtmpVideoMetadata
{
    private const byte Metadata = 0x84;
    private const byte Undefined = 0x06;

    internal static string FourCc(VideoStreamCodec codec) => codec switch
    {
        VideoStreamCodec.H264AnnexB => "avc1",
        VideoStreamCodec.HevcAnnexB => "hvc1",
        VideoStreamCodec.Vp8 => "vp08",
        VideoStreamCodec.Vp9 => "vp09",
        VideoStreamCodec.Av1 => "av01",
        _ => throw new ArgumentOutOfRangeException(nameof(codec))
    };

    internal static byte[] Encode(VideoStreamCodec codec, RtmpColorInfo? info)
    {
        byte[] fourCc = Encoding.ASCII.GetBytes(FourCc(codec));
        if (info is null)
            return [Metadata, .. fourCc, .. RtmpAmf0.Encode("colorInfo"), Undefined];
        if (!IsValid(info))
            throw new ArgumentException("Provide nonempty color information within the Enhanced RTMP ranges.", nameof(info));

        var fields = new AmfObject();
        if (info.ColorConfig is { } config)
        {
            var color = new AmfObject();
            if (config.BitDepth is { } depth) color["bitDepth"] = depth;
            if (config.ColorPrimaries is { } primaries) color["colorPrimaries"] = primaries;
            if (config.TransferCharacteristics is { } transfer) color["transferCharacteristics"] = transfer;
            if (config.MatrixCoefficients is { } matrix) color["matrixCoefficients"] = matrix;
            fields["colorConfig"] = color;
        }
        if (info.HdrCll is { } cll)
            fields["hdrCll"] = new AmfObject { ["maxFall"] = cll.MaxFall, ["maxCLL"] = cll.MaxCll };
        if (info.HdrMdcv is { } display)
        {
            fields["hdrMdcv"] = new AmfObject
            {
                ["redX"] = display.RedX, ["redY"] = display.RedY,
                ["greenX"] = display.GreenX, ["greenY"] = display.GreenY,
                ["blueX"] = display.BlueX, ["blueY"] = display.BlueY,
                ["whitePointX"] = display.WhitePointX, ["whitePointY"] = display.WhitePointY,
                ["maxLuminance"] = display.MaxLuminance, ["minLuminance"] = display.MinLuminance
            };
        }
        return [Metadata, .. fourCc, .. RtmpAmf0.Encode("colorInfo", fields)];
    }

    internal static bool TryDecode(ReadOnlySpan<byte> data, out RtmpColorInfo? info)
    {
        info = null;
        // Ignore frame type bits for Metadata. Bound AMF allocations for untrusted optional hints.
        if (data.Length is <= 5 or > 65536 || (data[0] & 0x8f) != Metadata)
            return false;
        data = data[5..];
        bool found = false;
        RtmpColorInfo? latest = null;
        try
        {
            while (!data.IsEmpty)
            {
                if (RtmpAmf0.ReadValue(ref data) is not string name || data.IsEmpty)
                    return false;
                // The general AMF decoder maps both Null and Undefined to null.
                bool undefined = data[0] == Undefined;
                object? value = RtmpAmf0.ReadValue(ref data);
                if (name != "colorInfo")
                    continue;
                if (undefined || value is AmfObject { Count: 0 })
                    latest = null;
                else if (value is AmfObject fields)
                {
                    latest = ReadColorInfo(fields);
                    if (!IsValid(latest))
                        return false;
                }
                else
                    return false;
                found = true;
            }
        }
        catch (InvalidDataException) { return false; }
        info = latest;
        return found;
    }

    private static RtmpColorInfo ReadColorInfo(AmfObject fields)
    {
        static AmfObject? Group(AmfObject parent, string name) => parent.TryGetValue(name, out var value)
            ? value as AmfObject ?? throw new InvalidDataException("Invalid color metadata group.") : null;

        static double Number(AmfObject group, string name) => group.GetValueOrDefault(name) is double value
            ? value : throw new InvalidDataException("Missing numeric color metadata.");

        static byte? Index(AmfObject group, string name)
        {
            if (!group.TryGetValue(name, out var value)) return null;
            if (value is double number && number is >= 0 and <= 255 && number == (byte)number)
                return (byte)number;
            throw new InvalidDataException("Invalid color configuration index.");
        }

        return new()
        {
            ColorConfig = Group(fields, "colorConfig") is { } config
                ? new(Index(config, "bitDepth"), Index(config, "colorPrimaries"),
                    Index(config, "transferCharacteristics"), Index(config, "matrixCoefficients")) : null,
            HdrCll = Group(fields, "hdrCll") is { } cll
                ? new(Number(cll, "maxFall"), Number(cll, "maxCLL")) : null,
            HdrMdcv = Group(fields, "hdrMdcv") is { } display
                ? new(Number(display, "redX"), Number(display, "redY"),
                    Number(display, "greenX"), Number(display, "greenY"),
                    Number(display, "blueX"), Number(display, "blueY"),
                    Number(display, "whitePointX"), Number(display, "whitePointY"),
                    Number(display, "maxLuminance"), Number(display, "minLuminance")) : null
        };
    }

    private static bool IsValid(RtmpColorInfo info)
    {
        static bool Coordinate(double value, double max) =>
            value >= 0.0001 && value <= max && Math.Round(value, 4) == value;
        static bool Point(double x, double y) => Coordinate(x, 0.74) && Coordinate(y, 0.84);
        static bool LightLevel(double value) => value is >= 0.0001 and <= 10000;

        if (info.ColorConfig is null && info.HdrCll is null && info.HdrMdcv is null)
            return false;
        if (info.ColorConfig is { BitDepth: 0 } or RtmpColorConfig(null, null, null, null))
            return false;
        if (info.HdrCll is { } cll && (!LightLevel(cll.MaxFall) || !LightLevel(cll.MaxCll)))
            return false;
        return info.HdrMdcv is not { } display ||
            display.MaxLuminance is >= 5 and <= 10000 && display.MinLuminance is >= 0.0001 and <= 5 &&
            Point(display.RedX, display.RedY) && Point(display.GreenX, display.GreenY) &&
            Point(display.BlueX, display.BlueY) && Point(display.WhitePointX, display.WhitePointY);
    }
}
