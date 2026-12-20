using HaishinKit.Streaming;

namespace HaishinKit.Codecs;

// Probe on a disposable encoder so the active encoder keeps its first keyframe.
internal static class H264Configuration
{
    internal static byte[] Read(VideoEncoderSettings settings, VideoCodecRegistry registry,
        string? factoryIdentifier = null, bool requirePicture = false)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(registry);
        if (settings.MaxBFrames != 0 || (settings.Width | settings.Height) % 2 != 0)
            throw new NotSupportedException("Probing H.264 configuration requires even NV12 dimensions and no B-frames.");
        using var probe = registry.CreateEncoder(VideoStreamCodec.H264AnnexB, settings, factoryIdentifier);
        byte[]? sequence = null, picture = null;
        bool idr = false;
        void Collect(ReadOnlyMemory<byte> data)
        {
            foreach (var nal in AnnexB.Enumerate(data))
            {
                switch (nal.Span[0] & 31)
                {
                    case 5 when nal.Length >= 2: idr = true; break;
                    case 7 when nal.Length >= 5: sequence = nal.ToArray(); break;
                    case 8 when nal.Length >= 2: picture = nal.ToArray(); break;
                }
            }
        }
        // The automatic route already needs a real IDR. Asking VideoToolbox
        // for a header before that picture would open another hardware session.
        if (!requirePicture && probe.ReadSequenceHeader() is { } header) Collect(header);
        if (sequence == null || picture == null)
        {
            int pixels = checked(settings.Width * settings.Height);
            var black = new byte[checked(pixels + pixels / 2)];
            black.AsSpan(0, pixels).Fill(16);
            black.AsSpan(pixels).Fill(128);
            foreach (var sample in probe.Encode(black, 0, TimeSpan.TicksPerSecond / settings.FrameRate)) Collect(sample.Data);
            // Some transforms expose parameter sets only through their output type,
            // which can change on the first picture or while draining delayed output.
            if ((sequence == null || picture == null) && probe.ReadSequenceHeader() is { } updated)
                Collect(updated);
            foreach (var sample in probe.Drain()) Collect(sample.Data);
            if (sequence == null || picture == null)
            {
                try
                {
                    if (probe.ReadSequenceHeader() is { } final) Collect(final);
                }
                catch (InvalidOperationException)
                {
                    // Some encoders disallow header reads after drain. Reject incomplete data below.
                }
            }
        }
        if (sequence == null || picture == null)
            throw new NotSupportedException("Could not obtain H.264 SPS and PPS from the selected encoder.");
        if (requirePicture && !idr)
            throw new IOException("The H.264 encoder did not return an initial IDR picture.");
        return [0, 0, 0, 1, .. sequence, 0, 0, 0, 1, .. picture];
    }
}
