using HaishinKit.Codecs;

namespace HaishinKit.Streaming.WebRtc;

internal sealed class H264Parameters
{
    public byte[] Sps { get; private set; } = [];
    public byte[] Pps { get; private set; } = [];
    public bool Complete => Sps.Length >= 9 && Pps.Length >= 6;
    public int Profile => Sps.Length < 8 ? WebRtcSdp.DefaultH264Profile : (Sps[5] << 16) | (Sps[6] << 8) | Sps[7];

    public bool Read(ReadOnlyMemory<byte> data)
    {
        bool idr = false;
        foreach (var nal in AnnexB.Enumerate(data))
        {
            switch (nal.Span[0] & 31)
            {
                case 5: idr = true; break;
                case 7 when Sps.Length < 4 || !nal.Span.SequenceEqual(Sps.AsSpan(4)):
                    Sps = [0, 0, 0, 1, .. nal.Span]; break;
                case 8 when Pps.Length < 4 || !nal.Span.SequenceEqual(Pps.AsSpan(4)):
                    Pps = [0, 0, 0, 1, .. nal.Span]; break;
            }
        }
        return idr;
    }
}
