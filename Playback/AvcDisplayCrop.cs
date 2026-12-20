using HaishinKit.Mixer.Screens;

namespace HaishinKit.Playback;

// MF can expose coded macroblock dimensions instead of the AVC display aperture.
internal sealed class AvcDisplayCrop
{
    Crop? crop;
    internal ScreenFrame Apply(ScreenFrame source) => crop?.Apply(source) ?? source;
    internal (int Left, int Top, int Width, int Height) DisplayRectangle(int width, int height) =>
        crop is { } c && c.Width == width && c.Height == height
            ? (c.Left, c.Top, c.W, c.H) : (0, 0, width, height);
    internal void Reset() => crop = null;
    internal void Observe(ReadOnlySpan<byte> data)
    {
        var rest = data;
        while (rest.IndexOf([(byte)0, (byte)0, (byte)1]) is int start && start >= 0 && rest.Length > start + 3)
        {
            rest = rest[(start + 3)..];
            if ((rest[0] & 31) != 7) continue;
            var sps = rest[1..];
            int end = sps.IndexOf([(byte)0, (byte)0, (byte)1]);
            crop = Parse(end >= 0 ? sps[..end] : sps);
            break;
        }
    }
    readonly record struct Crop(int Width, int Height, int Left, int Top, int W, int H)
    {
        public ScreenFrame Apply(ScreenFrame source)
        {
            if (source.Width != Width || source.Height != Height || source.Pixels.Length != Width*Height*3/2 ||
                !source.Alpha.IsEmpty) return source;
            var result = new byte[W*H*3/2];
            for (int y = 0; y < H + H/2; y++)
            {
                int row = y < H ? Top+y : Height+Top/2+y-H;
                source.Pixels.Span.Slice(row*Width+Left,W).CopyTo(result.AsSpan(y*W));
            }
            return source with { Pixels = result, Width = W, Height = H };
        }
    }

    // Parse H.264 7.3.2.1.1 through frame_cropping_flag. Leave unsupported
    // chroma formats and scaling matrices to the underlying decoder.
    static Crop? Parse(ReadOnlySpan<byte> nal)
    {
        Span<byte> rbsp = stackalloc byte[512];
        int length = 0;
        for (int i = 0; i < nal.Length && length < rbsp.Length; i++)
        {
            if (i >= 2 && nal[i] == 3 && nal[i-1] == 0 && nal[i-2] == 0) continue;
            rbsp[length++] = nal[i];
        }
        var r = new Bits(rbsp[..length]);
        try
        {
            int profile = r.Read(8);
            r.Read(16);
            r.Code();
            if (profile is 100 or 110 or 122 or 244 or 44 or 83 or 86 or 118 or 128 or 138 or 139 or 134 or 135)
            {
                if (r.Code() != 1 || r.Code() != 0 || r.Code() != 0) return null;
                r.Read(1);
                if (r.Read(1) != 0) return null;
            }
            r.Code();
            int order = r.Code();
            if (order == 0) r.Code();
            else if (order == 1)
            {
                r.Read(1); r.Code(); r.Code();
                int n = r.Code();
                if (n > 255) return null;
                for (int i = 0; i < n; i++) r.Code();
            }
            else if (order != 2) return null;
            r.Code(); r.Read(1);
            int width = (1+r.Code())*16, height = (1+r.Code())*16;
            int factor = 2-r.Read(1);
            if (factor == 2) r.Read(1);
            height *= factor;
            r.Read(1);
            if (r.Read(1) == 0 || width > 8192 || height > 8192) return null;
            int left = r.Code()*2, right = r.Code()*2, top = r.Code()*2*factor, bottom = r.Code()*2*factor;
            int w = width-left-right, h = height-top-bottom;
            return w > 0 && h > 0 && (w != width || h != height) ? new(width,height,left,top,w,h) : null;
        }
        catch (InvalidDataException) { return null; }
    }

    ref struct Bits
    {
        readonly ReadOnlySpan<byte> data;
        public Bits(ReadOnlySpan<byte> data) => this.data = data;
        int position;
        public int Read(int n)
        {
            if (position+n > data.Length*8) throw new InvalidDataException();
            int v = 0;
            for (int i = 0; i < n; i++, position++)
                v = v*2 + ((data[position/8] >> (7-position%8)) & 1);
            return v;
        }
        public int Code()
        {
            int n = 0;
            while (Read(1) == 0) if (++n > 20) throw new InvalidDataException();
            return (1<<n)-1 + Read(n);
        }
    }
}
