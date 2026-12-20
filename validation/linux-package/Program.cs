using System.IO.Compression;
using System.Runtime.InteropServices;
using HaishinKit.Mixer.Devices;
using HaishinKit.Codecs;
using HaishinKit.Streaming;

SoftwareCodecs.RegisterAll();
StreamingProtocols.RegisterAll();
using var package = ZipFile.OpenRead(args[0]);
if (package.GetEntry("README.md") == null || package.GetEntry("linux-media.md") == null)
    throw new InvalidDataException("Missing Linux package documentation.");
if (args.Skip(1).Contains("libhkde265.so") != (package.GetEntry("licenses/libde265.LICENSE") != null))
    throw new InvalidDataException("HEVC decoder and license must be packaged together.");
string[] expected =
[
    "lib/net10.0/HaishinKit.csharp.dll",
    "lib/net10.0/HaishinKit.Streaming.dll",
    "lib/net10.0/HaishinKit.Streaming.Rtmp.dll",
    "lib/net10.0/HaishinKit.Streaming.Srt.dll",
    "lib/net10.0/HaishinKit.Streaming.WebRtc.dll",
    "lib/net10.0/HaishinKit.Codecs.dll",
    "lib/net10.0/HaishinKit.Codecs.OpenH264.dll",
    "lib/net10.0/HaishinKit.Codecs.Aom.dll",
    "lib/net10.0/HaishinKit.Codecs.De265.dll",
    "lib/net10.0/HaishinKit.Codecs.Vpx.dll",
    "lib/net10.0/HaishinKit.Codecs.Opus.dll",
    "lib/net10.0/HaishinKit.Codecs.FdkAac.dll",
    "runtimes/linux-x64/native/libhkopenh264.so",
    "runtimes/linux-x64/native/libhkv4l2.so",
    .. args.Skip(1).Select(name => $"runtimes/linux-x64/native/{name}")
];
var assets = package.Entries.Select(e => e.FullName)
    .Where(path => path.StartsWith("lib/") || path.StartsWith("runtimes/")).Order(StringComparer.Ordinal);
if (!assets.SequenceEqual(expected.Order(StringComparer.Ordinal)))
    throw new InvalidDataException($"Unexpected NuGet layout: {string.Join(", ", assets)}");

foreach (string asset in expected.Where(path => path.StartsWith("runtimes/", StringComparison.Ordinal)))
{
    var handle = NativeLibrary.Load(Path.Combine(AppContext.BaseDirectory, Path.GetFileName(asset)));
    try
    {
        NativeLibrary.GetExport(handle, Path.GetFileName(asset) switch
        {
            "libhkv4l2.so" => "hk_v4l2_open",
            "libhkscreen.so" => "hk_screen_capture",
            "libhkvideo_av1.so" or "libhkde265.so" => "hk_video_decoder",
            "libhkaudio.so" => "hk_audio_list",
            "libhkvideo_hw.so" => "hk_hw_create",
            _ => "hk_openh264_encoder_create"
        });
    }
    finally { NativeLibrary.Free(handle); }
}

// Device discovery must also work on headless build hosts with no attached devices.
var devices = MediaDevices.ListDevices();
if (devices.Any(d => string.IsNullOrWhiteSpace(d.Id) || !Enum.IsDefined(d.Kind)))
    throw new InvalidDataException("An enumerated capture device has invalid metadata.");
Console.WriteLine($"Enumerated {devices.Count} Linux media devices.");

using var encoder = VideoCodec.CreateEncoder(VideoStreamCodec.H264AnnexB, new(160, 96, 50, 300_000) { H264Profile = 100 });
if (encoder.ReadSequenceHeader() is not { Length: > 0 })
    throw new InvalidDataException("The packaged OpenH264 encoder did not return a sequence header.");
Console.WriteLine("Linux x64 package restored, all selected native bridges loaded, and H.264 encoder initialized.");
