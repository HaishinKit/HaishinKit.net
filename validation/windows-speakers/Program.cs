using HaishinKit.Mixer.Devices;

WasapiRuntimeChecks.Run();
var timeout = TimeSpan.FromSeconds(5);
int blocks = 0;
var silence = new short[1920 * 2]; // A 40 ms stereo block exceeds the direct monitor's limit.
await using var output = MediaDeviceSession.Speaker(token =>
{
    Interlocked.Increment(ref blocks);
    return silence;
});

async Task Reject<T>(string id) where T : Exception
{
    await output.SwitchAsync(new(id, "Invalid", MediaDeviceKind.Speaker));
    try { await output.Completion.WaitAsync(timeout); }
    catch (T) when (Volatile.Read(ref blocks) == 0) { return; }
    throw new Exception("An invalid speaker must fail before consuming any audio.");
}

await Reject<ArgumentException>("wasapi:");
await Reject<ArgumentException>("pulse:foreign-id");
Console.WriteLine("PASS: Windows target rejects empty endpoint IDs and other backends.");
if (!OperatingSystem.IsWindows())
{
    Console.WriteLine("SKIP: endpoint enumeration and WASAPI playback require Windows.");
    return;
}

await Reject<IOException>("wasapi:" + Guid.NewGuid().ToString());
await output.SwitchAsync(null);
var devices = await Task.Run(MediaDevices.ListDevices);
var system = MediaDevices.GetDefaultSpeaker(devices);
if (system is not { Kind: MediaDeviceKind.Speaker, Id: "default" })
    throw new Exception("The existing Windows default output is missing.");
var speakers = devices.Where(d => d.Kind == MediaDeviceKind.Speaker).ToArray();
if (speakers.Any(d => !d.Id.StartsWith("wasapi:", StringComparison.Ordinal) || d.Id.Length == 7 ||
        string.IsNullOrWhiteSpace(d.Name)) || speakers.DistinctBy(d => d.Id).Count() != speakers.Length)
    throw new Exception("Expected named, unique, non-default render endpoints.");
Console.WriteLine($"PASS: {speakers.Length} Windows speaker(s), separate default and stale endpoint rejection.");

if (!args.Contains("--play-silence"))
{
    Console.WriteLine("SKIP: pass --play-silence to test playback on all active outputs.");
    return;
}

if (speakers.Length == 0) throw new Exception("At least one active speaker is required.");
foreach (var device in speakers.Prepend(system).Append(system))
{
    var old = output.Completion;
    await output.SwitchAsync(device).WaitAsync(timeout);
    if (!old.IsCompleted || old.IsFaulted) throw new Exception("Previous worker did not shut down cleanly.");
    int initial = Volatile.Read(ref blocks);
    using var stop = new CancellationTokenSource(timeout);
    while (Volatile.Read(ref blocks) - initial < 15)
    {
        if (output.Completion.IsCompleted)
        {
            await output.Completion;
            throw new Exception("The speaker stopped prematurely.");
        }
        await Task.Delay(10, stop.Token);
    }
}
var final = output.Completion;
await output.SwitchAsync(null).WaitAsync(timeout);
await final.WaitAsync(timeout);
Console.WriteLine("PASS: WASAPI shared PCM rendering, endpoint switching and cancellation.");
