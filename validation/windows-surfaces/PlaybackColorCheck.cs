using System.Reflection;
using HaishinKit.Codecs;
using HaishinKit.Codecs.MediaFoundation;
using HaishinKit.Mixer.Graphics;
using HaishinKit.Mixer.Video;

// Run the actual Windows decoder's delivery logic without COM or a graphics device.
internal static class PlaybackColorCheck
{
    public static void Run()
    {
        var type = typeof(MediaFoundationDxgiDecoder).Assembly.GetType("HaishinKit.Codecs.MediaFoundation.MfNv12Color", true)!;
        var select = type.GetMethod("FromMediaType", BindingFlags.Static | BindingFlags.NonPublic)!;
        var deliver = type.GetMethod("Deliver", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var pts = TimeSpan.FromTicks(813528);
        var duration = TimeSpan.FromTicks(166667);

        void ExpectRejection(uint matrix, uint range, bool strict)
        {
            try { select.Invoke(null, [matrix, range, strict]); }
            catch (TargetInvocationException e) when (e.InnerException is NotSupportedException) { return; }
            throw new InvalidDataException("Expected the NV12 media type to be rejected.");
        }

        void Check(uint matrix, uint range, byte[]? expected, bool failRead = false)
        {
            using var image = new Texture(failRead);
            var color = select.Invoke(null, [matrix, range, false]);
            int sent = 0;
            GpuVideoDecoderOutput gpu = (frame, time, span) =>
            {
                if (expected != null || frame != image || time != pts || span != duration)
                    throw new InvalidDataException("Unexpected direct DXGI delivery.");
                sent++;
            };
            VideoDecoderOutput host = (frame, time, span) =>
            {
                if (expected == null || !frame.Pixels.Span.SequenceEqual(expected) || frame.Width != 2 || frame.Height != 2 ||
                    frame.Format != VideoLayerFormat.Nv12Bt601 || time != pts || span != duration)
                    throw new InvalidDataException("Wrong NV12 conversion, layout or timing.");
                sent++;
            };
            deliver.Invoke(color, [image, pts, duration, gpu, host]);
            if (sent != 1 || image.Reads != (expected == null ? 0 : 1))
                throw new InvalidDataException("Duplicate submission or readback.");
            if (expected != null) ExpectRejection(matrix, range, true);
            else select.Invoke(null, [matrix, range, true]);
        }

        Check(0, 0, null);
        Check(2, 2, null);
        Check(1, 2, [16, 70, 134, 235, 85, 182]);
        Check(2, 1, [16, 71, 126, 235, 95, 174]);
        Check(1, 1, [22, 77, 132, 235, 90, 176]);
        Check(1, 1, [16, 16, 16, 16, 128, 128], failRead: true);
        ExpectRejection(4, 2, false);
        ExpectRejection(2, 3, false);
        Console.WriteLine("PASS: DXGI BT.709 and full-range playback, black on read failure, PTS and strict GPU rejection.");
    }

    public static void RunGpu(DxgiVideoDevice device)
    {
        const int width = 638, height = 368; // Last word has two samples.
        var data = new byte[width * height * 3 / 2];
        new Random(141).NextBytes(data);
        using var input = device.UploadNv12(width, height, data);
        var type = typeof(MediaFoundationDxgiDecoder).Assembly.GetType("HaishinKit.Codecs.MediaFoundation.MfNv12Color", true)!;
        var deliver = type.GetMethod("Deliver", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var normalize = type.GetMethod("Normalize", BindingFlags.Instance | BindingFlags.NonPublic)!;
        foreach (var (full, bt709) in new[] { (true, false), (false, true), (true, true) })
        {
            var color = Activator.CreateInstance(type, [full, bt709]);
            var expected = data.ToArray();
            normalize.Invoke(color, [expected, width, height]);
            int sent = 0;
            GpuVideoDecoderOutput gpu = (frame, time, span) =>
            {
                var actual = new byte[data.Length];
                if (frame is not DxgiNv12Frame image || !image.IsOnDevice(device) || !image.TryCopyTo(actual) ||
                    !actual.AsSpan().SequenceEqual(expected)) throw new InvalidDataException("GPU color mismatch.");
                sent++;
            };
            VideoDecoderOutput host = (_, _, _) => throw new InvalidDataException("Conversion used the CPU.");
            deliver.Invoke(color, [input, TimeSpan.Zero, TimeSpan.FromTicks(123), gpu, host]);
            if (sent != 1) throw new InvalidDataException("Expected a single GPU picture.");
        }
        Console.WriteLine("PASS: D3D11 luma and chroma match host conversion for all SDR color combinations.");
    }

    sealed class Texture(bool failRead) : GpuVideoFrame(2, 2, VideoLayerFormat.Nv12Bt601, VideoSurfaceStorage.DxgiTexture)
    {
        internal int Reads;
        public override GpuVideoFrame Retain() => throw new InvalidOperationException();
        public override bool TryCopyTo(Span<byte> destination)
        {
            Reads++;
            if (failRead) throw new InvalidDataException("Simulated mapping failure.");
            ReadOnlySpan<byte> source = [0, 64, 128, 255, 90, 180];
            source.CopyTo(destination);
            return true;
        }
        public override void Dispose() { }
    }
}
