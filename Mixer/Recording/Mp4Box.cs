using System.Buffers.Binary;
using System.Text;
using HaishinKit.Streaming;

namespace HaishinKit.Mixer.Recording;

// A seekable writer shared by fragmented and flat MP4. Large sample tables are
// written directly to the staging stream, with box sizes filled in afterwards.
internal sealed class Mp4Box(Stream stream)
{
    public const uint Clock = (uint)TimeSpan.TicksPerSecond;
    public const uint VideoTrack = 1, AudioTrack = 2;

    public static byte[] Box(string type, Action<Mp4Box> fill)
    {
        using var data = new MemoryStream();
        new Mp4Box(data).AddBox(type, fill);
        return data.ToArray();
    }

    public void AddBox(string type, Action<Mp4Box> fill)
    {
        long start = stream.Position;
        U32(0); FourCc(type);
        fill(this);
        long end = stream.Position;
        stream.Position = start;
        U32(checked((uint)(end - start)));
        stream.Position = end;
    }

    public void U16(ushort value)
    {
        Span<byte> data = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(data, value);
        stream.Write(data);
    }

    public void U32(uint value)
    {
        Span<byte> data = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(data, value);
        stream.Write(data);
    }

    public void U64(ulong value) { U32((uint)(value >> 32)); U32((uint)value); }
    public void FourCc(string value) => Add(Encoding.ASCII.GetBytes(value));
    public void Zero(int count) => Add(new byte[count]);
    public void Add(ReadOnlySpan<byte> data) => stream.Write(data);

    private void Matrix()
    {
        U32(0x00010000); Zero(12); U32(0x00010000); Zero(12); U32(0x40000000);
    }

    public static byte[] VideoEntry(VideoStreamFormat video, byte[] avcConfiguration) => Box("avc1", b =>
    {
        b.Zero(6); b.U16(1); b.Zero(16); b.U16((ushort)video.Width); b.U16((ushort)video.Height);
        b.U32(0x00480000); b.U32(0x00480000); b.U32(0); b.U16(1); b.Zero(32); b.U16(24); b.U16(0xffff);
        b.AddBox("avcC", c => c.Add(avcConfiguration));
    });

    public static byte[] AudioEntry(AudioStreamFormat audio) => Box("mp4a", b =>
    {
        b.Zero(6); b.U16(1); b.Zero(8); b.U16((ushort)audio.Channels); b.U16(16); b.U32(0);
        b.U32((uint)audio.SampleRate << 16);
        b.AddBox("esds", c =>
        {
            c.U32(0);
            var config = audio.DecoderConfiguration.Span;
            c.Add([3, (byte)(23 + config.Length), 0, 2, 0, 4, (byte)(15 + config.Length), 0x40, 0x15]);
            c.Zero(11);
            c.Add([5, (byte)config.Length]); c.Add(config); c.Add([6, 1, 2]);
        });
    });

    // Write a version 1 header where the movie or track exceeds the 32-bit clock range.
    private void TimeHeader(uint scale, ulong duration, uint trackId = 0)
    {
        bool wide = duration > uint.MaxValue;
        U32((wide ? 0x01000000u : 0) | (trackId == 0 ? 0u : 7u));
        Zero(wide ? 16 : 8);
        if (trackId != 0) { U32(trackId); U32(0); }
        else U32(scale);
        if (wide) U64(duration); else U32((uint)duration);
    }

    public void MovieHeader(bool includeAudio, ulong duration = 0) => AddBox("mvhd", b =>
    {
        b.TimeHeader(Clock, duration);
        b.U32(0x00010000); b.U16(0x0100); b.Zero(10); b.Matrix(); b.Zero(24); b.U32(includeAudio ? 3u : 2u);
    });

    public static ulong MovieTicks(ulong duration, uint scale) =>
        checked((ulong)(((UInt128)duration * Clock + scale / 2) / scale));

    public void Track(uint id, int width, int height, byte[] sampleEntry, Action<Mp4Box> writeTables,
        uint scale = Clock, ulong duration = 0, ulong delay = 0) => AddBox("trak", t =>
    {
        bool audio = id == AudioTrack;
        ulong length = MovieTicks(duration, scale);
        t.AddBox("tkhd", b =>
        {
            b.TimeHeader(Clock, checked(delay + length), id);
            b.Zero(12); b.U16(audio ? (ushort)0x0100 : (ushort)0); b.U16(0);
            b.Matrix(); b.U32((uint)width << 16); b.U32((uint)height << 16);
        });
        if (delay > 0)
        {
            // Preserve the other track's lead without inventing samples.
            t.AddBox("edts", ed => ed.AddBox("elst", b =>
            {
                b.U32(0x01000000); b.U32(2);
                b.U64(delay); b.U64(ulong.MaxValue); b.U32(0x00010000);
                b.U64(length); b.U64(0); b.U32(0x00010000);
            }));
        }
        t.AddBox("mdia", m =>
        {
            m.AddBox("mdhd", b => { b.TimeHeader(scale, duration); b.U16(0x55c4); b.U16(0); });
            m.AddBox("hdlr", b => { b.U32(0); b.U32(0); b.FourCc(audio ? "soun" : "vide"); b.Zero(13); });
            m.AddBox("minf", minf =>
            {
                if (audio) minf.AddBox("smhd", b => b.Zero(8));
                else minf.AddBox("vmhd", b => { b.U32(1); b.Zero(8); });
                minf.AddBox("dinf", d => d.AddBox("dref", b => { b.U32(0); b.U32(1); b.AddBox("url ", u => u.U32(1)); }));
                minf.AddBox("stbl", table =>
                {
                    table.AddBox("stsd", b => { b.U32(0); b.U32(1); b.Add(sampleEntry); });
                    writeTables(table);
                });
            });
        });
    });
}
