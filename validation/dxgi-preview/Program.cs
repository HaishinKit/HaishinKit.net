using HaishinKit.Codecs;
using HaishinKit.Streaming;
using HaishinKit.Mixer;
using HaishinKit.Mixer.Graphics;
using HaishinKit.Mixer.Video;
using System.Diagnostics;

foreach (bool prefer in new[] { false, true })
{
    using var device = new DxgiVideoDevice { PreferShaderResourceTextures = prefer };
    using var preview = new DxgiBgraPreview();
    using var queue = new VideoPreviewOutput();
    foreach (var (w, h) in new[] { (640, 360), (1920, 1080) })
    {
        var mixer = new MediaMixer(w, h);
        mixer.RegisterOutput(queue);
        var bytes = new byte[mixer.VideoFrameBytes];
        bytes.AsSpan(0, w * h).Fill(81);
        for (int i = w * h; i < bytes.Length; i += 2) { bytes[i] = 90; bytes[i + 1] = 240; }
        using var frame = device.UploadNv12(w, h, bytes);
        if (prefer)
        {
            var borrow = typeof(GpuPlaybackDecoderFactory)
                .GetMethod("BorrowFrame", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
            object?[] parameters = [frame, ReadOnlyMemory<byte>.Empty, null];
            using var lease = (IDisposable)borrow.Invoke(null, parameters)!;
            var picture = (HaishinKit.Mixer.Screens.ScreenFrame)parameters[2]!;
            var scratch = new byte[bytes.Length];
            mixer.AttachVideo(0, _ => picture);
            mixer.StartRunning();
            if (!mixer.TryMixAttachedGpuVideo(0, scratch, default, out var result) || result is not DxgiNv12Frame gpuPreview)
                throw new Exception("Attached GPU input lost its native frame.");
            using (gpuPreview)
                if (preview.Render(gpuPreview) == 0 || scratch.AsSpan().ContainsAnyExcept((byte)0))
                    throw new Exception("Unexpected host fallback");
            if (!queue.TryTake(out var delivered, out var host, out _) || delivered == null || host != null)
                throw new Exception("Mixer did not deliver native preview");
            delivered.Dispose();
            mixer.StopRunning();
            using var cpu = new VideoCompositor(VideoCompositorMode.Cpu);
            var software = new MediaMixer(w, h, cpu);
            software.AttachVideo(0, _ => picture);
            software.StartRunning();
            if (!software.TryMixAttachedGpuVideo(0, scratch, default, out var fallback) || fallback != null ||
                !scratch.AsSpan().SequenceEqual(bytes)) throw new Exception("CPU compositor bypassed");
            software.StopRunning();
            var nv12 = new MediaMixer(w, h, new Nv12Compositor());
            nv12.AttachVideo(0, _ => picture);
            nv12.StartRunning();
            if (!nv12.TryMixAttachedGpuVideo(0, scratch, default, out var direct) || direct == null)
                throw new Exception("Opaque NV12 passthrough lost its native frame");
            direct.Dispose();
            nv12.AttachVideo(1, _ => picture);
            Array.Clear(scratch);
            if (!nv12.TryMixAttachedGpuVideo(1, scratch, default, out var composed) || composed != null ||
                !scratch.AsSpan().SequenceEqual(bytes)) throw new Exception("Explicit NV12 compositor bypassed");
            nv12.StopRunning();
            Console.WriteLine($"PASS {w}x{h} attached native input, direct preview and forced CPU compositor.");
        }
        for (int i = 0; i < 4; ++i)
            if (mixer.DeliverGpuVideo(frame, TimeSpan.FromSeconds(i), Span<byte>.Empty) != 1) throw new Exception();
        if (!queue.TryTake(out var native, out var packed, out var pts) || native is not DxgiVideoFrame dx ||
            packed != null || pts != TimeSpan.FromSeconds(3)) throw new Exception("Queue");
        using (native)
        {
            var beforePreview = GpuVideoStatistics.Capture();
            var handle = preview.Render(dx);
            if (GpuVideoStatistics.Capture().GpuCopies - beforePreview.GpuCopies != (preview.UsedGpuCopy ? 1 : 0))
                throw new Exception("Unexpected DXGI preview staging count.");
            if (handle == 0 || preview.Width != w || preview.Height != h || preview.AdapterLuid != device.AdapterLuid)
                throw new Exception("Descriptor");
            if (prefer && args.Contains("--require-direct") && preview.UsedGpuCopy)
                throw new InvalidDataException("NV12 required a GPU staging copy.");
            var timer = Stopwatch.StartNew();
            for (int i = 0; i < 60; ++i)
                if (preview.Render(dx) != handle) throw new Exception("Texture not reused");
            Console.WriteLine($"{w}x{h} NV12 prefer={prefer} GPU copy={preview.UsedGpuCopy} mean={timer.Elapsed.TotalMilliseconds/60:F3} ms");
        }
        var beforeComposition = GpuVideoStatistics.Capture();
        using (var mixed = DxgiNv12Frame.Compose(w, h,
            [new(frame, 0, 0, w, h), new(frame, 0, 0, w / 2, h / 2, 128)]))
        {
            if (GpuVideoStatistics.Capture().GpuCopies - beforeComposition.GpuCopies != 1)
                throw new Exception("Expected a single DXGI input copy for consecutive identical frames.");
            preview.Render(mixed);
            Console.WriteLine($"Composed NV12 preview GPU copy={preview.UsedGpuCopy}");
        }
        if (prefer && w == 1920 && args.Contains("--encode"))
        {
            const VideoStreamCodec codec = VideoStreamCodec.H264AnnexB;
            var registry = CodecCapabilities.CreateHardwareRegistry("media-foundation", codec, device);
            using var encoder = registry.CreateEncoder(codec, new VideoEncoderSettings(w, h, 60, 6000000));
            if (encoder is not IGpuVideoEncoder gpu || !gpu.CanEncode(frame)) throw new Exception("Encoder");
            var packets = new List<EncodedSample>();
            for (int i = 0; i < 60; i++)
            {
                preview.Render(frame);
                packets.AddRange(gpu.EncodeGpu(frame, i * 166667L, 166667L));
            }
            packets.AddRange(encoder.Drain());
            if (packets.Count != 60) throw new Exception("Missing H264 packets");
            var header = encoder.ReadSequenceHeader();
            using var playback = new VideoPreviewOutput();
            int count = 0;
            using var decoder = CodecCapabilities.CreateDxgiPlaybackRegistry(device, codec).CreateDecoder(
                codec, (picture, _, _) =>
                {
                    ((IStreamPlaybackOutput)playback).OnVideo(picture);
                    count++;
                });
            foreach (var packet in packets)
            {
                byte[] data = ReferenceEquals(packet, packets[0]) && header is { Length: > 0 }
                    ? [.. header, .. packet.Data] : packet.Data;
                decoder.Push(data, TimeSpan.FromTicks(packet.Timestamp));
            }
            decoder.Drain();
            if (count != 60 || !playback.TryTake(out var latest, out _, out _) ||
                latest is not DxgiVideoFrame image || !image.IsOnDevice(device))
                throw new Exception($"Missing native playback frame ({count} decoded)");
            using (image)
            {
                preview.Render(image);
                if (args.Contains("--require-direct") && preview.UsedGpuCopy)
                    throw new InvalidDataException("Decoded H264 required a GPU staging copy.");
                Console.WriteLine($"PASS H264 encode/decode {count}, preview GPU copy={preview.UsedGpuCopy}");
            }
        }
        var hdr = new byte[bytes.Length * 2];
        using var ten = device.UploadP010(w, h, hdr);
        if (preview.Render(ten) == 0) throw new Exception("P010");
        Console.WriteLine($"P010 GPU copy={preview.UsedGpuCopy}");
        mixer.UnregisterOutput(queue);
        if (prefer && args.Contains("--require-direct") && preview.UsedGpuCopy)
            throw new InvalidDataException("P010 required a GPU staging copy.");
    }
}
