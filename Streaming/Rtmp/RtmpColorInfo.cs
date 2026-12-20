namespace HaishinKit.Streaming.Rtmp;

/// <summary>Color information carried by an Enhanced RTMP video metadata frame.</summary>
/// <remarks>Provide at least one group. Each update replaces all previous groups before the next
/// picture. The metadata describes the source. It does not change the encoder or display mode.</remarks>
public sealed record RtmpColorInfo
{
    /// <summary>Source bit depth and H.273 color description, when available.</summary>
    public RtmpColorConfig? ColorConfig { get; init; }

    /// <summary>Optional content light levels for the video sequence.</summary>
    public RtmpHdrCll? HdrCll { get; init; }

    /// <summary>Optional mastering display color volume.</summary>
    public RtmpHdrMdcv? HdrMdcv { get; init; }
}

/// <summary>Source color configuration. Omit unknown fields and specify at least one value.</summary>
/// <param name="BitDepth">Positive number of bits per color component, typically 8, 10 or 12.</param>
/// <param name="ColorPrimaries">H.273 color primaries index, for example 9 for BT.2020.</param>
/// <param name="TransferCharacteristics">H.273 transfer index, for example 16 for PQ or 18 for HLG.</param>
/// <param name="MatrixCoefficients">H.273 matrix index, for example 9 for BT.2020 non-constant luminance.</param>
public sealed record RtmpColorConfig(byte? BitDepth = null, byte? ColorPrimaries = null,
    byte? TransferCharacteristics = null, byte? MatrixCoefficients = null);

/// <summary>Content light levels measured across the whole sequence.</summary>
/// <param name="MaxFall">Highest frame-average light level in cd/m², from 0.0001 to 10000.</param>
/// <param name="MaxCll">Highest individual pixel light level in cd/m², from 0.0001 to 10000.</param>
public sealed record RtmpHdrCll(double MaxFall, double MaxCll);

/// <summary>Mastering display chromaticities and luminance for Enhanced RTMP.</summary>
/// <remarks>Use CIE 1931 xy coordinates with up to four decimal places.
/// The x range is 0.0001 to 0.7400 and the y range is 0.0001 to 0.8400.</remarks>
/// <param name="RedX">Red primary x coordinate.</param>
/// <param name="RedY">Red primary y coordinate.</param>
/// <param name="GreenX">Green primary x coordinate.</param>
/// <param name="GreenY">Green primary y coordinate.</param>
/// <param name="BlueX">Blue primary x coordinate.</param>
/// <param name="BlueY">Blue primary y coordinate.</param>
/// <param name="WhitePointX">White point x coordinate.</param>
/// <param name="WhitePointY">White point y coordinate.</param>
/// <param name="MaxLuminance">Peak luminance in cd/m², from 5 to 10000.</param>
/// <param name="MinLuminance">Black level in cd/m², from 0.0001 to 5.</param>
public sealed record RtmpHdrMdcv(double RedX, double RedY, double GreenX, double GreenY,
    double BlueX, double BlueY, double WhitePointX, double WhitePointY, double MaxLuminance, double MinLuminance);
