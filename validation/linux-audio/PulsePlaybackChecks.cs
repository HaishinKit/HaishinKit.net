using System.Reflection;
using System.Runtime.InteropServices;
using HaishinKit.Mixer.Devices;

// Run in an isolated process. Exercise the portable SDK's PulseAudio path even on macOS.
static class PulsePlaybackChecks
{
    delegate void Disconnect();
    delegate void StallAfterWrites(int count);
    delegate int ReleasedCount();
    delegate void ConfigureDiscovery(int pipeWire, int failure);
    delegate int DiscoveryOk();

    internal static void Run(string path)
    {
        var sdk = typeof(MediaDeviceSession).Assembly;
        nint stub = NativeLibrary.Load(Path.GetFullPath(path));
        NativeLibrary.SetDllImportResolver(sdk, (name, _, _) => name switch
        {
            "libpulse.so.0" or "hkaudio" => stub,
            "hkv4l2" => throw new DllNotFoundException(name),
            _ => 0
        });
        CheckDiscovery(stub);
        var disconnect = Marshal.GetDelegateForFunctionPointer<Disconnect>(NativeLibrary.GetExport(stub, "lose_endpoint"));
        var writes = Marshal.GetDelegateForFunctionPointer<ReleasedCount>(NativeLibrary.GetExport(stub, "released_writes"));
        var play = sdk.GetType("HaishinKit.Mixer.Devices.PulseAudio", true)!
            .GetMethod("Play", BindingFlags.Public | BindingFlags.Static)!
            .CreateDelegate<Action<string, Func<CancellationToken, short[]>, CancellationToken>>();

        foreach (int blocks in new[] { 0, 2 })
        foreach (bool cancel in new[] { false, true })
        foreach (var cleanup in new IOException?[] { null, new IOException("PCM cleanup failed") })
        {
            using var stop = new CancellationTokenSource();
            int calls = 0;
            bool exited = false;
            short[] Next(CancellationToken token)
            {
                if (++calls <= blocks) return [0, 0];
                if (cancel) stop.Cancel();
                else disconnect();
                try
                {
                    if (!token.WaitHandle.WaitOne(TimeSpan.FromSeconds(3)))
                        throw new TimeoutException("PCM provider still blocked.");
                    if (cleanup != null) throw cleanup;
                    token.ThrowIfCancellationRequested();
                    throw new InvalidOperationException("Expected provider cancellation.");
                }
                finally { exited = true; }
            }
            try
            {
                play("fixture", Next, stop.Token);
                throw new InvalidOperationException("Expected playback to be interrupted.");
            }
            catch (IOException error) when (!cancel && error.Message == "PulseAudio disconnected.") { }
            catch (OperationCanceledException) when (cancel && cleanup == null) { }
            catch (IOException error) when (cancel && ReferenceEquals(error, cleanup)) { }
            if (!exited || writes() != blocks || calls != blocks + 1)
                throw new InvalidOperationException("Unexpected playback, poll thread or cleanup.");
        }
        Console.WriteLine("PASS PulseAudio idle disconnect, silent playback, owner thread, cancellation and release.");

        foreach (short[]? invalid in new short[]?[] { null, [], [1, 2, 3] })
        {
            int calls = 0;
            try
            {
                play("fixture", _ => ++calls == 1 ? invalid! : throw new IOException("Invalid PCM skipped."), default);
                throw new InvalidOperationException("Invalid speaker block accepted.");
            }
            catch (ArgumentException error) when (error.ParamName == "next") { }
            if (calls != 1 || writes() != 0)
                throw new InvalidOperationException("Invalid PCM reached the device or the stream was not released.");
        }
        Console.WriteLine("PASS PulseAudio rejects null, empty and incomplete stereo blocks before writing.");

        using (var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
        {
            int calls = 0;
            try
            {
                play("partial", _ =>
                {
                    if (++calls == 1) return [1, 2, 3, 4, 5, 6, 7, 8, 9, 10];
                    stop.Cancel();
                    return [];
                }, stop.Token);
                throw new IOException("Missing cancellation after the last frame.");
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            if (calls != 2 || writes() != 3) throw new IOException("Unexpected PulseAudio partial writes.");
        }
        Console.WriteLine("PASS PulseAudio ordered stereo writes across unaligned, empty and oversized buffers.");

        foreach (var (name, message) in new[] { ("bad-size", "PulseAudio output unavailable."), ("bad-write", "PulseAudio write failed.") })
        {
            int calls = 0;
            try
            {
                play(name, token =>
                {
                    if (++calls != 1) throw new IOException("Native failure ignored.");
                    token.Register(() => throw new IOException("Secondary cleanup failure."));
                    return [0, 0];
                }, default);
                throw new IOException("Missing native failure.");
            }
            catch (IOException error) when (error.Message == message) { }
            if (calls != 1 || writes() != 0) throw new IOException("Unexpected write after PulseAudio failure.");
        }
        Console.WriteLine("PASS PulseAudio size and write failures take precedence over provider cleanup failures.");

        var stall = Marshal.GetDelegateForFunctionPointer<StallAfterWrites>(NativeLibrary.GetExport(stub, "stall_after_writes"));
        foreach (bool cancel in new[] { false, true })
        {
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(7));
            int calls = 0;
            var elapsed = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                play("fixture", _ =>
                {
                    if (++calls != 1) throw new IOException("Incomplete PCM block discarded.");
                    stall(1);
                    if (cancel) stop.CancelAfter(150);
                    return [0, 0, 0, 0];
                }, stop.Token);
                throw new InvalidOperationException("Expected a full speaker buffer.");
            }
            catch (OperationCanceledException) when (cancel && stop.IsCancellationRequested) { }
            catch (IOException error) when (!cancel && error.InnerException is TimeoutException &&
                error.Message.Contains("PulseAudio") && elapsed.ElapsedMilliseconds >= 2900) { }
            if (calls != 1 || writes() != 1)
                throw new InvalidOperationException("Stalled PulseAudio write lost its partial progress or leaked its stream.");
        }
        Console.WriteLine("PASS PulseAudio write stall, mid-block cancellation and release.");

        var read = sdk.GetType("HaishinKit.Mixer.Devices.PulseAudio", true)!
            .GetMethod("Read", BindingFlags.Public | BindingFlags.Static)!
            .CreateDelegate<Action<string, Action<short[]>, CancellationToken>>();
        foreach (bool cancel in new[] { false, true })
        {
            using var stop = new CancellationTokenSource();
            using var resume = new ManualResetEventSlim();
            Task notification = Task.CompletedTask;
            int calls = 0;
            try
            {
                read("fixture", pcm =>
                {
                    if (++calls != 1 || pcm is not [0, 0]) throw new IOException("Unexpected input block.");
                    disconnect(); // Only the next Pump can see this.
                    if (!cancel) return;
                    // Hold linked-token notifications until the capture loop exits.
                    stop.Token.Register(() =>
                    {
                        if (!resume.Wait(TimeSpan.FromSeconds(3))) throw new TimeoutException();
                    });
                    notification = stop.CancelAsync();
                }, stop.Token);
                if (!cancel) throw new IOException("Missing capture disconnect.");
            }
            catch (OperationCanceledException) when (cancel && stop.IsCancellationRequested) { }
            catch (IOException error) when (!cancel && error.Message == "PulseAudio disconnected.") { }
            finally
            {
                resume.Set();
                notification.GetAwaiter().GetResult();
            }
            if (calls != 1 || writes() != 0) throw new IOException("Unexpected capture or cleanup.");
        }
        Console.WriteLine("PASS PulseAudio capture stop before cancellation dispatch and independent disconnect.");
        CheckCapture(stub, read);
    }

    private static void CheckCapture(nint stub, Action<string, Action<short[]>, CancellationToken> read)
    {
        var drops = Marshal.GetDelegateForFunctionPointer<ReleasedCount>(NativeLibrary.GetExport(stub, "released_drops"));
        var borrow = typeof(MediaDeviceSession).Assembly.GetType("HaishinKit.Mixer.Devices.PulseAudio", true)!
            .GetMethod("ReadSession", BindingFlags.NonPublic | BindingFlags.Static)!
            .CreateDelegate<Action<string, Action<ReadOnlySpan<short>>, CancellationToken>>();
        static void Verify(ReadOnlySpan<short> samples, int i)
        {
            int count = i == 4 ? 8194 : i % 2 == 0 ? 1920 : 2;
            short value = i % 4 == 3 ? (short)0 : (short)(i + 1);
            if (samples.Length != count || samples.ContainsAnyExcept(value))
                throw new IOException($"Unexpected PulseAudio PCM at block {i}.");
        }

        var retained = new List<short[]>();
        using var stop = new CancellationTokenSource();
        try
        {
            read("variable", samples =>
            {
                retained.Add(samples);
                if (retained.Count == 8) stop.Cancel();
            }, stop.Token);
            throw new IOException("Lost PulseAudio capture cancellation.");
        }
        catch (OperationCanceledException error) when (error.CancellationToken == stop.Token) { }
        if (drops() != 8 || retained.Distinct().Count() != 8)
            throw new IOException("Lost PulseAudio ownership or cleanup.");
        for (int i = 0; i < retained.Count; i++) Verify(retained[i], i);

        int blocks = 0;
        long before = 0, allocated = -1;
        var failure = new IOException("Receiver failed.");
        try
        {
            borrow("variable", samples =>
            {
                Verify(samples, blocks++);
                if (blocks == 128) before = GC.GetAllocatedBytesForCurrentThread();
                if (blocks == 128 + 1024)
                {
                    allocated = GC.GetAllocatedBytesForCurrentThread() - before;
                    throw failure;
                }
            }, default);
            throw new IOException("Lost PulseAudio receiver failure.");
        }
        catch (IOException error) when (ReferenceEquals(error, failure)) { }
        if (drops() != blocks || allocated is < 0 or >= 1024 * 32)
            throw new IOException($"PulseAudio cleanup or PCM allocation regression ({allocated} bytes).");
        Console.WriteLine($"PASS PulseAudio owned and borrowed blocks, holes, oversized input, cleanup and {allocated} bytes per 1024 transfers.");
    }

    private static void CheckDiscovery(nint stub)
    {
        var setup = Marshal.GetDelegateForFunctionPointer<ConfigureDiscovery>(NativeLibrary.GetExport(stub, "configure_discovery"));
        var ok = Marshal.GetDelegateForFunctionPointer<DiscoveryOk>(NativeLibrary.GetExport(stub, "discovery_ok"));
        const int source = 1, sink = 2;
        var mic = new MediaDevice("pulse:in", "Mic", MediaDeviceKind.Microphone);
        var speaker = new MediaDevice("pulse:out", "Speaker", MediaDeviceKind.Speaker);
        var pwMic = mic with { Id = "pw:in" };
        var pwSpeaker = speaker with { Id = "pw:out" };
        Check(source | sink, 0, [pwMic, pwSpeaker]);
        Check(source, source, [pwMic, speaker]);
        Check(sink, sink, [pwSpeaker, mic]);
        Check(0, 0, [mic, speaker]);
        Check(0, source, [speaker], mic.Kind);
        Check(0, sink, [mic], speaker.Kind);
        Check(0, -source, [mic, speaker], mic.Kind); // A late error preserves the devices already reported.
        Console.WriteLine("PASS PipeWire direction preference, independent PulseAudio probes, partial results and cleanup.");

        void Check(int nodes, int failure, MediaDevice[] expected, MediaDeviceKind? failedKind = null)
        {
            void Verify(IReadOnlyList<MediaDevice> devices)
            {
                var audio = devices.Where(d => d.Kind is MediaDeviceKind.Microphone or MediaDeviceKind.Speaker);
                if (!audio.SequenceEqual(expected) || ok() == 0)
                    throw new IOException($"Unexpected audio endpoints, probe counts or release ({nodes}, {failure}).");
            }

            setup(nodes, failure);
            MediaDeviceDiscoveryResult result;
            if (OperatingSystem.IsLinux())
            {
                Verify(MediaDevices.ListDevices());
                setup(nodes, failure);
                result = MediaDevices.DiscoverEndpoints();
            }
            else
            {
                // The portable build also contains the Linux discovery path on macOS.
                var type = typeof(MediaDevices);
                var scan = Activator.CreateInstance(type.Assembly.GetType("HaishinKit.Mixer.Devices.EndpointDiscovery", true)!)!;
                const BindingFlags hidden = BindingFlags.NonPublic;
                type.GetMethod("DiscoverLinuxAudio", hidden | BindingFlags.Static)!.Invoke(null, [scan]);
                result = (MediaDeviceDiscoveryResult)scan.GetType().GetProperty("Result", hidden | BindingFlags.Instance)!.GetValue(scan)!;
            }
            Verify(result.Devices);
            var errors = result.Diagnostics.Where(d => d.Kind is MediaDeviceKind.Microphone or MediaDeviceKind.Speaker).ToArray();
            if (failedKind == null ? errors.Length != 0 :
                errors is not [{ Backend: "PulseAudio", Reason: MediaDeviceFailure.EnumerationFailed, Error: IOException }] ||
                errors[0].Kind != failedKind)
                throw new IOException($"Unexpected audio diagnostics ({nodes}, {failure}).");
        }
    }
}
