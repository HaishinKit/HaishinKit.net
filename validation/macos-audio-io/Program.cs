using System.Reflection;
using HaishinKit.Mixer.Devices;

if (!OperatingSystem.IsMacOS()) throw new PlatformNotSupportedException();
var type = typeof(MediaDevices).Assembly.GetType("HaishinKit.Mixer.Devices.MacAudio")!;
var flags = BindingFlags.Static | BindingFlags.NonPublic;
var list = type.GetMethod("EnumerateDevices", flags)!.CreateDelegate<Func<IReadOnlyList<MediaDevice>>>();
var resolve = type.GetMethod("ResolveDefaultOutput", flags)!.CreateDelegate<Func<IReadOnlyList<MediaDevice>, string>>();
var play = type.GetMethod("Play", flags)!.CreateDelegate<Action<string, Func<CancellationToken, short[]>, CancellationToken>>();
var read = type.GetMethod("Read", flags)!.CreateDelegate<Action<string, Action<short[]>, CancellationToken>>();
var devices = list();
if (devices.Count == 0) throw new InvalidOperationException("No CoreAudio endpoints were discovered.");
var defaultSpeaker = MediaDevices.GetDefaultSpeaker(devices);
if ((defaultSpeaker != null) != devices.Any(d => d.Kind == MediaDeviceKind.Speaker) ||
    MediaDevices.GetDefaultSpeaker(devices.Where(d => d.Kind == MediaDeviceKind.Microphone).ToArray()) != null)
    throw new InvalidDataException("Invalid default output selection.");
var resolved = defaultSpeaker == null ? null : resolve(devices);
if (resolved != null)
{
    if (devices.Count(d => d.Kind == MediaDeviceKind.Speaker && d.Id == resolved) != 1)
        throw new InvalidDataException("Default output UID must identify a listed speaker.");
    Console.WriteLine("PASS CoreAudio default output UID matches a listed speaker.");
}
foreach (var device in devices)
{
    if (string.IsNullOrWhiteSpace(device.Name) ||
        !device.Id.StartsWith(device.Kind == MediaDeviceKind.Speaker ? "mac-audio-out:" : "mac-audio-in:", StringComparison.Ordinal))
        throw new InvalidDataException("Invalid endpoint metadata.");
    Console.WriteLine($"{device.Kind}: {device.Name}");
}
Console.WriteLine($"Microphone authorization: {type.GetProperty("MicrophoneAuthorization", flags)!.GetValue(null)} (not requested)");
Expect<ArgumentException>(() => read("bad-id", _ => { }, CancellationToken.None));
Expect<ArgumentException>(() => play("mac-audio-in:not-an-output", _ => new short[1920], CancellationToken.None));
using (var cancelled = new CancellationTokenSource())
{
    cancelled.Cancel();
    Expect<OperationCanceledException>(() => read("mac-audio-in:unused", _ => { }, cancelled.Token));
    Expect<OperationCanceledException>(() => play("mac-audio-out:unused", _ => new short[1920], cancelled.Token));
    Expect<OperationCanceledException>(() => play("default:mac", _ => new short[1920], cancelled.Token));
}
Console.WriteLine("PASS enumeration, endpoint validation and pre-cancelled capture/playback");

if (args.Contains("--silent-output") || args.Contains("--tone-output"))
{
    var speaker = devices.Single(d => d.Kind == MediaDeviceKind.Speaker && d.Id == resolved);
    bool tone = args.Contains("--tone-output");
    for (int attempt = 0; attempt < (tone ? 1 : 2); attempt++)
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromMilliseconds(tone ? 1000 : 500));
        int blockFrames = attempt == 0 ? 960 : 1920;
        int blocks = 0;
        long position = 0;
        try
        {
            play(attempt == 0 ? speaker.Id : defaultSpeaker!.Id, token =>
            {
                token.ThrowIfCancellationRequested(); blocks++;
                var pcm = new short[blockFrames * 2];
                if (tone)
                    for (int frame = 0; frame < blockFrames; frame++, position++)
                    {
                        pcm[frame * 2] = (short)(Math.Sin(position * 440 * 2 * Math.PI / 48000) * 820);
                        pcm[frame * 2 + 1] = (short)(Math.Sin(position * 880 * 2 * Math.PI / 48000) * 820);
                    }
                return pcm;
            }, stop.Token);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        // The most recent request can still be waiting for space in the 4800-frame ring.
        if ((blocks - 1) * blockFrames <= 4800) throw new InvalidOperationException("Speaker render callback did not consume the bounded output queue.");
        Console.WriteLine($"PASS {(tone ? "quiet tone" : "silent")} speaker open/render/cancel/close/reopen: {blocks} blocks of {blockFrames} frames");
    }
}

if (args.Contains("--microphone"))
{
    if ((int)type.GetProperty("MicrophoneAuthorization", flags)!.GetValue(null)! != 3)
        throw new InvalidOperationException("Microphone validation requires existing authorization; this test will not request it.");
    var microphone = devices.First(d => d.Kind == MediaDeviceKind.Microphone);
    for (int attempt = 0; attempt < 2; attempt++)
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        long samples = 0;
        double squares = 0;
        short[]? last = null, first = null, snapshot = null;
        var capture = Task.Run(() => read(microphone.Id, pcm =>
            {
                if (pcm.Length != 1920 || ReferenceEquals(last, pcm))
                    throw new InvalidDataException("Capture buffers are not owned 20ms stereo blocks.");
                first ??= pcm; snapshot ??= pcm.ToArray(); last = pcm;
                samples += pcm.Length;
                foreach (short sample in pcm) squares += (double)sample * sample;
            }, stop.Token));
        while (!capture.IsCompleted) MacRunLoop.Pump();
        try { capture.GetAwaiter().GetResult(); }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        if (samples < 1920 * 3 || !first!.SequenceEqual(snapshot!))
            throw new InvalidDataException($"Microphone supplied insufficient samples ({samples / 2} frames) or reused a retained buffer.");
        double db = squares == 0 ? double.NegativeInfinity : 20 * Math.Log10(Math.Sqrt(squares / samples) / 32768);
        Console.WriteLine($"PASS microphone read/cancel/close/reopen: {samples / 2} stereo frames, RMS {db:F1} dBFS (no recording saved)");
    }
}

static void Expect<T>(Action action) where T : Exception
{
    try { action(); } catch (T) { return; }
    throw new InvalidOperationException($"Expected {typeof(T).Name}.");
}

internal static class MacRunLoop
{
    private const string Framework = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    private static readonly nint Handle = System.Runtime.InteropServices.NativeLibrary.Load(Framework);
    private static readonly nint DefaultMode = System.Runtime.InteropServices.Marshal.ReadIntPtr(
        System.Runtime.InteropServices.NativeLibrary.GetExport(Handle, "kCFRunLoopDefaultMode"));
    [System.Runtime.InteropServices.DllImport(Framework)]
    private static extern int CFRunLoopRunInMode(nint mode, double seconds,
        [System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.I1)] bool returnAfterSourceHandled);
    internal static void Pump() => CFRunLoopRunInMode(DefaultMode, .02, true);
}
