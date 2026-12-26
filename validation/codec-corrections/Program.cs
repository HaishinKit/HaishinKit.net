using System.Reflection;
using System.Runtime.InteropServices;
using HaishinKit.Codecs;
using HaishinKit.Streaming;

static void Require(bool value, string error) { if (!value) throw new IOException(error); }
var registry = new VideoCodecRegistry();
VideoStreamCodec[] expected = [VideoStreamCodec.H264AnnexB, VideoStreamCodec.HevcAnnexB,
    VideoStreamCodec.Av1, VideoStreamCodec.Vp8, VideoStreamCodec.Vp9];
var builtIns = registry.GetCodecs();
Require(builtIns.SequenceEqual(expected) && registry.Factories.Count == 0, "Unexpected built-in video codecs.");
Parallel.For(0, 16, i =>
{
    var factory = new MetadataFactory($"metadata-{i}");
    registry.RegisterEncoder(factory);
    registry.Register(factory);
    factory.Registered = true;
    Require(registry.GetCodecs().SequenceEqual(expected), "Duplicate or unstable video codec declarations.");
});
Require(registry.Factories.Count == 16 && builtIns.SequenceEqual(expected), "Video factory metadata changed.");
Console.WriteLine("PASS: video codec declarations, distinct stable order, concurrent registration and no probes");

var audioRegistry = new AudioCodecRegistry();
AudioStreamCodec[] expectedAudio = [AudioStreamCodec.AacRaw, AudioStreamCodec.Opus];
var builtInAudio = audioRegistry.GetCodecs();
Require(builtInAudio.SequenceEqual(expectedAudio) && audioRegistry.Factories.Count == 0, "Unexpected built-in audio codecs.");
Parallel.For(0, 16, i =>
{
    var factory = new AudioMetadataFactory($"audio-metadata-{i}");
    audioRegistry.RegisterEncoder(factory);
    audioRegistry.Register(factory);
    factory.Registered = true;
    Require(audioRegistry.GetCodecs().SequenceEqual(expectedAudio), "Duplicate or unstable audio codec declarations.");
});
Require(audioRegistry.Factories.Count == 16 && builtInAudio.SequenceEqual(expectedAudio), "Audio factory metadata changed.");
Console.WriteLine("PASS: audio codec declarations, distinct stable order, concurrent registration and no probes");

var assembly = typeof(VideoCodecRegistry).Assembly;
var cropType = assembly.GetType("HaishinKit.Playback.AvcDisplayCrop")!;
var crop = Activator.CreateInstance(cropType, true)!;
var observe = cropType.GetMethod("Observe", BindingFlags.Instance | BindingFlags.NonPublic)!.CreateDelegate<Observe>(crop);
var displayRectangle = cropType.GetMethod("DisplayRectangle", BindingFlags.Instance | BindingFlags.NonPublic)!
    .CreateDelegate<Func<int, int, (int Left, int Top, int Width, int Height)>>(crop);
var bits = new Bits();
bits.Write(66,8); bits.Write(0,8); bits.Write(30,8); bits.Ue(0); bits.Ue(0); bits.Ue(0); bits.Ue(0);
bits.Ue(1); bits.Write(0,1); bits.Ue(39); bits.Ue(22); bits.Write(1,1); bits.Write(1,1);
bits.Write(1,1); bits.Ue(0); bits.Ue(0); bits.Ue(0); bits.Ue(4); bits.Write(1,1);
observe([0,0,0,1,0x67,..bits.Bytes(),0,0,0,1,0x68,0x80]);
Require(displayRectangle(640, 368) == (0, 0, 640, 360), "AVC display extent was not cropped");
Require(displayRectangle(640, 360) == (0, 0, 640, 360), "Already cropped MF frame was cropped twice");
observe([0,0,1,0x65,1]); Require(displayRectangle(640, 368).Height == 360, "A slice cleared cached SPS geometry");
cropType.GetMethod("Reset", BindingFlags.Instance|BindingFlags.NonPublic)!.Invoke(crop, null);
Require(displayRectangle(640, 368) == (0, 0, 640, 368), "Reset retained old geometry");
observe([0,0,1,0x67,0]); Require(displayRectangle(640, 368) == (0, 0, 640, 368), "Malformed SPS changed frame geometry");
Console.WriteLine("PASS: AVC 640x368 coded extent -> 640x360 display, no double-crop, reset and malformed SPS");

var rateType = typeof(OpenH264Codec).Assembly.GetType("HaishinKit.Codecs.OpenH264.OpenH264VideoEncoderFactory+DoubleRateEncoder")!;
var fake = new Encoder();
using var rate = (IVideoEncoder)Activator.CreateInstance(rateType, BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.Instance, null, [fake], null)!;
for (int i=0;i<120;i++)
{
    long pts=i*166667L;
    var packet=rate.Encode([1,2],pts,166667).Single();
    Require(fake.Time==pts*2 && fake.Duration==333334, "OpenH264 did not receive the half-speed codec clock");
    Require(packet.Timestamp==pts && packet.DecodeTimestamp==pts, "Output 60fps clock changed");
}
Require(rate.SetTargetBitrate(1_800_000)==1_800_000 && fake.Bitrate==900_000,"60fps bitrate scaling changed");
rate.RequestKeyFrame(); Require(fake.Key,"Keyframe request was not forwarded");
Require(rate.Drain().Count==0,"Unexpected delayed OpenH264 frame");
Console.WriteLine("PASS: all 120 60fps access units keep source PTS/DTS, native clock/bitrate scaling, keyframe and drain");

// Stop at the native create boundary, even on hosts without an OpenH264 bridge.
var provider = typeof(OpenH264Codec).Assembly;
var opening = new InvalidOperationException("OpenH264 decoder creation");
NativeLibrary.SetDllImportResolver(provider, (name, _, _) => name == "hkopenh264" ? throw opening : 0);
var factoryType = provider.GetType("HaishinKit.Codecs.OpenH264.OpenH264VideoDecoderFactory", true)!;
var factory = (IVideoDecoderFactory)Activator.CreateInstance(factoryType)!;
byte[] sps = [0, 0, 1, 0x67, 66, 1, 31, 0x80], pps = [0, 0, 1, 0x68, 0x80], idr = [0, 0, 1, 0x65, 0x81];
foreach (bool padSps in new[] { true, false })
{
    using var decoder = factory.Create(VideoStreamCodec.H264AnnexB, (_, _, _) => throw new IOException());
    byte[] padded = [.. (padSps ? sps : pps), .. new byte[65536]];
    void ExpectOpen(byte[] input)
    {
        try { decoder.Push(input, TimeSpan.Zero); }
        catch (InvalidOperationException error) when (error == opening) { return; }
        throw new IOException("An in-band AVC parameter was discarded at the retention limit.");
    }
    ExpectOpen([.. (padSps ? padded : sps), .. (padSps ? pps : padded), .. idr]);
    decoder.Reset();
    decoder.Push(idr, TimeSpan.Zero); // The padded set must not survive reset.
    ExpectOpen([.. padded, .. idr]); // The other set is still cached.
}
Console.WriteLine("PASS: OpenH264 accepts in-band SPS/PPS beyond the cache limit without retaining them");

delegate void Observe(ReadOnlySpan<byte> bytes);
sealed class Bits
{
    readonly List<int> data=[];
    public void Write(int value,int count) { for(int bit=count-1;bit>=0;bit--) data.Add((value>>bit)&1); }
    public void Ue(int value) { int count=0;for(int n=value+1;n>1;n>>=1) count++;Write(0,count);Write(value+1,count+1); }
    public byte[] Bytes() { while(data.Count%8!=0)data.Add(0);var bytes=new byte[data.Count/8];for(int i=0;i<data.Count;i++)bytes[i/8]|=(byte)(data[i]<<(7-i%8));return bytes; }
}
sealed class Encoder : IVideoEncoder
{
    public long Time,Duration; public int Bitrate;public bool Key;
    public byte[]? ReadSequenceHeader()=>[7];
    public IReadOnlyList<EncodedSample> Encode(ReadOnlySpan<byte> bytes,long time,long duration) { Time=time;Duration=duration;return [new EncodedSample([42],time)]; }
    public int SetTargetBitrate(int value) { Bitrate=value;return value; }
    public void RequestKeyFrame()=>Key=true;
    public IReadOnlyList<EncodedSample> Drain()=>[];
    public void Dispose() { }
}

sealed class MetadataFactory(string identifier) : IVideoEncoderFactory, IVideoDecoderFactory
{
    public string Identifier => identifier;
    public bool Registered { get; set; }
    public IReadOnlyCollection<VideoStreamCodec> Codecs => Registered
        ? throw new InvalidOperationException("Factory declarations were reread after registration.")
        : [VideoStreamCodec.Vp9, VideoStreamCodec.Av1];
    public bool IsAvailable(VideoStreamCodec codec) => throw new InvalidOperationException();
    public bool IsAvailable(VideoStreamCodec codec, VideoEncoderSettings settings) => throw new InvalidOperationException();
    public IVideoEncoder Create(VideoStreamCodec codec, VideoEncoderSettings settings) => throw new InvalidOperationException();
    public IVideoDecoder Create(VideoStreamCodec codec, VideoDecoderOutput output) => throw new InvalidOperationException();
}

sealed class AudioMetadataFactory(string identifier) : IAudioEncoderFactory, IAudioDecoderFactory
{
    public string Identifier => identifier;
    public bool Registered { get; set; }
    public IReadOnlyCollection<AudioStreamCodec> Codecs => Registered
        ? throw new InvalidOperationException("Audio factory declarations were reread after registration.")
        : [AudioStreamCodec.Opus, AudioStreamCodec.AacRaw];
    public bool IsAvailable(AudioStreamCodec codec) => throw new InvalidOperationException();
    public bool IsAvailable(AudioStreamCodec codec, AudioEncoderSettings settings) => throw new InvalidOperationException();
    public IAudioEncoder Create(AudioStreamCodec codec, AudioEncoderSettings settings) => throw new InvalidOperationException();
    public IAudioDecoder Create(AudioStreamCodec codec) => throw new InvalidOperationException();
}
