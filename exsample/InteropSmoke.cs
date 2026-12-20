using System.Security.Cryptography;
using HaishinKit.Mixer.Screens;

namespace RtmpMonitor;

// Drives the existing view models; external peers supply independent encode/decode evidence.
internal static class InteropSmoke
{
    internal static bool Passed { get; private set; }
    internal static async Task RunAsync(StudioViewModel model, string[] args)
    {
        int option = Array.FindIndex(args, arg => arg is "--interop-publish" or "--interop-receive");
        if (option < 0 || args.Length <= option + 2 || !int.TryParse(args[option + 2], out int seconds) || seconds is < 5 or > 60)
            throw new ArgumentException("Use --interop-publish/--interop-receive URL SECONDS (5–60).");
        string url = args[option + 1];
        if (!Uri.TryCreate(url, UriKind.Absolute, out var endpoint) || !endpoint.IsLoopback)
            throw new ArgumentException("The interop smoke test requires a loopback endpoint.");
        async Task Until(Func<bool> ready)
        {
            for (int attempt = 0; attempt < 200; attempt++)
            {
                if (ready()) return;
                await Task.Delay(100);
            }
            throw new TimeoutException($"Sample interop startup did not complete: {model.Viewer.Status} / {string.Join(", ", model.Outputs.Select(row => row.Status))}");
        }
        if (args[option] == "--interop-publish")
        {
            var row = model.Outputs.First();
            row.Url = url;
            row.CodecIndex = 0;
            row.AudioCodecIndex = endpoint.Scheme is "http" or "https" || args.Contains("--opus") ? 0 : 1;
            row.ResolutionIndex = 2; row.FpsIndex = 3; row.BitrateIndex = 3; row.AudioRateIndex = 2;
            row.ToggleCommand.Execute(null);
            try
            {
                await Until(() => row.IsLive);
                Console.WriteLine("READY sample publisher H.264 1280x720/30");
                await Task.Delay(seconds * 1000);
                if (!row.IsLive) throw new IOException("Sample publisher ended during observation.");
            }
            finally { await row.StopAsync(); }
            if (row.Active) throw new IOException("Publisher did not stop.");
            Console.WriteLine($"PASS sample publish {endpoint.Scheme}, observed={seconds}s; verify external decode separately");
        }
        else
        {
            var viewer = model.Viewer;
            var gate = new object();
            long samples = 0;
            double energy = 0;
            viewer.ObserveAudio = frame =>
            {
                double square = 0;
                foreach (short sample in frame.Samples.Span) square += (double)sample * sample;
                lock (gate) { samples += frame.Samples.Length; energy += square; }
            };
            viewer.Url = url; viewer.CodecIndex = 0; viewer.Muted = true;
            var hashes = new HashSet<string>();
            ScreenFrame? previous = null;
            int frames = 0;
            viewer.ToggleCommand.Execute(null);
            try
            {
                await Until(() => viewer.Frame != null);
                Console.WriteLine("READY sample receiver");
                long until = Environment.TickCount64 + seconds * 1000L;
                while (Environment.TickCount64 < until)
                {
                    if (!viewer.IsActive) throw new IOException("Sample receiver ended during observation.");
                    if (viewer.Frame is { } frame && !ReferenceEquals(frame, previous))
                    {
                        previous = frame;
                        frames++;
                        if (frames % 10 == 1) hashes.Add(Convert.ToHexString(SHA256.HashData(frame.Pixels.Span)));
                    }
                    await Task.Delay(20);
                }
                double rms;
                long count;
                lock (gate) { count = samples; rms = Math.Sqrt(energy / Math.Max(1, count)); }
                if (frames < seconds * 10 || hashes.Count < 2 || count < seconds * 48000L || rms < 100)
                    throw new InvalidDataException($"Insufficient decoded media: frames={frames}, hashes={hashes.Count}, samples={count}, rms={rms:F1}");
                Console.WriteLine($"PASS sample receive {endpoint.Scheme}, observed={seconds}s frames={frames} hashes={hashes.Count} pcmSamples={count} rms={rms:F1}");
            }
            finally { await viewer.StopAsync(); viewer.ObserveAudio = null; }
        }
        Passed = true;
    }
}
