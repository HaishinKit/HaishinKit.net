using System.Runtime.InteropServices;
using HaishinKit.Codecs;
using HaishinKit.Streaming;

internal static class OptionalHeaderValidation
{
    internal static void Run(string libraryPath)
    {
        nint library = NativeLibrary.Load(Path.GetFullPath(libraryPath));
        NativeLibrary.SetDllImportResolver(typeof(VideoCodec).Assembly,
            (name, _, _) => name == "hkvt" ? library : 0);
        using var encoder = VideoCodec.CreateEncoder(VideoStreamCodec.H264AnnexB,
            new(160, 96, 30, 400000), factoryIdentifier: "video-toolbox");
        for (int attempt = 0; attempt < 2; attempt++)
            if (encoder.ReadSequenceHeader() is not null)
                throw new InvalidDataException("A failed or dropped optional probe must return null.");
        encoder.RequestKeyFrame();
        var pixels = new byte[160 * 96 * 3 / 2];
        foreach (long pts in new[] { -333333L, 0L, 333333L })
        {
            var packet = encoder.Encode(pixels, pts, 333333).Single();
            if (packet.Timestamp != pts || packet.DecodeTimestamp != pts || packet.IsKeyFrame != true ||
                !packet.Data.SequenceEqual(new byte[] { 0, 0, 0, 1, 0x65, 0x80 }))
                throw new InvalidDataException("Optional header failure changed live encoding or timestamps.");
        }
        Console.WriteLine("PASS optional header fallback: repeated probe failures, live encoding and timestamps");
        // Keep the resolver's library loaded until process exit (SafeHandle release also uses it).
    }
}
