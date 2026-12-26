#if !WINDOWS
using HaishinKit.Codecs;
using HaishinKit.Mixer;
using HaishinKit.Mixer.Graphics;
using HaishinKit.Mixer.Video;

// A standard encoder can still accept GPU frames after the first hardware probe fails.
internal static class AutomaticTrackChecks
{
    public static void Run(bool rejectPrimary)
    {
        if (!rejectPrimary)
        {
            var devices = GpuVideoDevices.Enumerate();
            if (devices.Count == 0 || !GpuVideoDevices.TrySelect(devices[0].Id))
                throw new InvalidOperationException("Could not select a Metal device.");
        }

        var mixer = new MediaMixer(640, 384);
        var audio = new AudioCodecRegistry();
        audio.RegisterEncoder(new TestAudioFactory());
        var capture = new CaptureSession();
        var settings = new MediaMixerEncoding
        {
            VideoRenditions = [new(7, 600_000)],
            VideoInputs = [new(23, 320, 192, 400_000)]
        };
        const int count = 4;
        using (var output = MediaMixerOutput.StartPublishing(mixer, () => capture, settings, audioRegistry: audio))
        {
            var primary = output.GetVideoTrackDiagnostics(0)?.VideoEncoderSelection;
            if (primary != output.VideoEncoderSelection || (rejectPrimary
                ? primary is not { Backend: null, Failures: [{ Backend: "video-toolbox", Reason: GpuVideoFailure.LibraryMissing }] }
                : primary is not { Backend: "video-toolbox", Failures.Count: 0 }))
                throw new InvalidOperationException("Wrong primary selection.");
            foreach (byte id in new byte[] { 7, 23 })
            {
                var selection = output.GetVideoTrackDiagnostics(id)?.VideoEncoderSelection;
                if (selection == primary || selection is not { Backend: "video-toolbox", Failures.Count: 0 })
                    throw new InvalidOperationException($"Track {id} lost its independent encoder selection.");
            }

            using var frame = AppleVideoFrame.Upload(640, 384, VideoLayerFormat.Nv12Bt601, new byte[mixer.VideoFrameBytes]);
            byte[] input = new byte[320 * 192 * 3 / 2];
            var before = GpuVideoStatistics.Capture();
            for (int i = 0; i < count; i++)
            {
                var pts = TimeSpan.FromTicks(i * TimeSpan.TicksPerSecond / 30);
                if (output.SubmitGpuVideo(pts, frame) != GpuVideoSubmission.Accepted)
                    throw new InvalidOperationException("Primary IOSurface was not accepted.");
                output.OnVideoTrack(23, pts, input, 320, 192);
            }
            var after = GpuVideoStatistics.Capture();
            if (after.FrameReadbacks != before.FrameReadbacks || after.EncoderSubmissions - before.EncoderSubmissions != 2 * count ||
                output.GetVideoTrackDiagnostics(0) is not { LastGpuReadbackDiagnostic: null } ||
                output.GetVideoTrackDiagnostics(7) is not { LastGpuReadbackDiagnostic: null } ||
                output.GetVideoTrackDiagnostics(23) is not { LastGpuReadbackDiagnostic: null })
                throw new InvalidOperationException("Unexpected readback or missing native submission.");
        }
        foreach (byte id in new byte[] { 0, 7, 23 })
            if (capture.Video.Count(packet => packet.TrackId == id) != count)
                throw new InvalidOperationException($"Unexpected packet count on track {id}.");
        Console.WriteLine($"PASS independent VideoToolbox tracks, primary fallback={rejectPrimary}, 8 GPU submissions, no SDK frame readbacks.");
    }
}
#endif
