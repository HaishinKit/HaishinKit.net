using HaishinKit.Mixer;
using HaishinKit.Mixer.Audio;
using HaishinKit.Mixer.Devices;
using HaishinKit.Mixer.Screens;
using System.Runtime.CompilerServices;

static void Check(bool ok, [CallerLineNumber] int line = 0)
{
    if (!ok) throw new InvalidOperationException($"Managed input validation failed on line {line}.");
}

static T Expect<T>(Action run, T? original = null) where T : Exception
{
    try { run(); }
    catch (T error) when (original == null || ReferenceEquals(error, original)) { return error; }
    throw new InvalidOperationException($"Expected {typeof(T).Name}.");
}

var camera = new MediaDevice("camera", "test", MediaDeviceKind.Camera);
var mic = new MediaDevice("mic", "test", MediaDeviceKind.Microphone);
int cameras = 0, microphones = 0;
MediaDeviceSession Camera(Action<ScreenFrame> receive) =>
    MediaDeviceSession.Video(MediaDeviceKind.Camera, receive, (device, push, token) =>
    {
        Check(device == camera);
        Interlocked.Increment(ref cameras);
        try
        {
            push(new ScreenFrame(new byte[] { 64, 64, 64, 64, 128, 128 }, 2, 2));
            token.WaitHandle.WaitOne();
        }
        finally { Interlocked.Decrement(ref cameras); }
    });

Func<Action<short[]>, MediaDeviceSession> Microphone(short value) => receive =>
    MediaDeviceSession.Microphone(receive, (device, push, token) =>
    {
        Check(device == mic);
        Interlocked.Increment(ref microphones);
        try
        {
            push(Enumerable.Repeat(value, 960 * 2).ToArray());
            token.WaitHandle.WaitOne();
        }
        finally { Interlocked.Decrement(ref microphones); }
    });

using (var managed = new ManagedMediaMixer(2, 2))
{
    Expect<ArgumentException>(() => managed.AttachCamera(0, mic));
    Expect<ArgumentException>(() => managed.AttachMicrophone(0, camera));
    Expect<ArgumentOutOfRangeException>(() => managed.AttachMicrophoneAtSampleRate(0, mic, 0));
    managed.AttachCamera(2, camera, sessionFactory: Camera);
    managed.AttachMicrophone(2, mic, gain: 0.5f, sessionFactory: Microphone(1000));
    Check(cameras == 0 && microphones == 0);
    managed.StartRunning();
    Check(cameras == 1 && microphones == 1);

    byte[] picture = new byte[6];
    short[] block = new short[480 * 2];
    Check(managed.Mixer.TryMixAttachedVideo(0, picture, TimeSpan.Zero) && picture[0] == 64);
    Check(managed.Mixer.TryMixAttachedAudio(0, block, TimeSpan.Zero, 48_000) && block.All(x => x == 500));
    var stats = managed.GetCaptureStatistics(true);
    Check(stats.Single(s => s.IsVideo).Statistics.Total is { VideoUnits: 1, VideoBytes: 6 });
    Check(stats.Single(s => !s.IsVideo).Statistics.Total is { AudioUnits: 1, AudioBytes: 3840 });
    Check(managed.GetCaptureStatistics().All(s => s.Statistics.Interval == default));

    // A failing replacement preserves the active input. A successful one drops the old buffered PCM.
    Expect<IOException>(() => managed.AttachMicrophone(2, mic,
        sessionFactory: r => MediaDeviceSession.Microphone(r, (_, _, _) => throw new IOException("offline"))));
    Check(microphones == 1 && managed.IsRunning);
    managed.AttachMicrophone(2, mic, sessionFactory: Microphone(2000));
    Check(microphones == 1);
    Check(managed.Mixer.TryMixAttachedAudio(480, block, TimeSpan.Zero, 48_000) && block.All(x => x == 2000));
    managed.StopRunning();
    Check(cameras == 0 && microphones == 0 && managed.GetCaptureStatistics().Count == 0);
    managed.StartRunning();
    short[] restarted = new short[1024 * 2];
    Check(managed.Mixer.TryMixAttachedAudio(0, restarted, TimeSpan.Zero, 48_000));
    Check(restarted[0] == 2000 && restarted[960 * 2] == 0);
    managed.AttachMicrophone(2, mic, muted: true, sessionFactory: Microphone(3000));
    Check(managed.Mixer.TryMixAttachedAudio(1024, block, TimeSpan.Zero, 48_000) && block.All(x => x == 0));
    Check(managed.TrySetAudioTrackMix(2, 0.25f));
    Check(managed.Mixer.TryMixAttachedAudio(1504, block, TimeSpan.Zero, 48_000) && block.All(x => x == 0));
    managed.AttachCamera(2, null);
    managed.AttachMicrophone(2, null);
    Check(cameras == 0 && microphones == 0 && managed.GetCaptureStatistics().Count == 0);
}

// Each attached microphone owns its render scratch. Shrinking a read must neither
// drain the larger backing array from the FIFO nor replay the tail on a later read.
foreach (int channels in new[] { 1, 2 })
{
    using var managed = new ManagedMediaMixer(2, 2, null, new MixerAudioFormat(48_000, channels));
    void Attach(int track, int frames, short left, short right)
    {
        var samples = new short[frames * 2];
        for (int i = 0; i < samples.Length; i += 2) (samples[i], samples[i + 1]) = (left, right);
        managed.AttachMicrophone(track, mic with { Id = $"mic:{track}" }, sessionFactory: receive =>
            MediaDeviceSession.Microphone(receive, (_, push, token) =>
            {
                push(samples);
                token.WaitHandle.WaitOne();
            }));
    }
    Attach(0, 1000, 10, 30);
    Attach(1, 960, 100, 200);
    managed.StartRunning();
    long first = 0;
    var audio = new short[24_000 * channels];
    void Pull(int frames)
    {
        var slice = audio.AsSpan(0, frames * channels);
        Check(managed.Mixer.TryMixAttachedAudio(first, slice, TimeSpan.FromSeconds(first / 48000d)));
        first += frames;
    }
    Pull(960);
    Check(channels == 1 ? audio[0] == 170 : audio[0] == 110 && audio[1] == 230);
    Pull(10);
    Check(channels == 1 ? audio[0] == 20 : audio[0] == 10 && audio[1] == 30);
    Pull(960);
    Check(audio[30 * channels - 1] == (channels == 1 ? 20 : 30));
    Check(!audio.AsSpan(30 * channels).ContainsAnyExcept((short)0));
    Pull(24_000);
    Check(!audio.AsSpan().ContainsAnyExcept((short)0));
    for (int i = 0; i < 128; ++i) Pull(i % 2 == 0 ? 960 : 1024);
    long before = GC.GetAllocatedBytesForCurrentThread();
    for (int i = 0; i < 1024; ++i) Pull(i % 2 == 0 ? 960 : 1024);
    long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
    Check(allocated < 1024 * 32);
    Console.WriteLine($"PASS: two buffered microphones, {channels}-channel output, {allocated} bytes per 1024 alternating reads.");
}

// Simulate one capture worker reusing a transfer array. The mixer must finish
// copying before push returns, including for inputs with a rate converter.
foreach (int rate in new[] { 48_000, 44_100 })
{
    using var sent = new ManualResetEventSlim();
    using var managed = new ManagedMediaMixer(2, 2, null, new MixerAudioFormat(rate, 2));
    long allocated = -1;
    bool stopped = false;
    managed.AttachMicrophone(0, mic, sessionFactory: receive =>
        MediaDeviceSession.Microphone(receive, (_, push, token) =>
        {
            var block = new short[1920];
            for (int i = 0; i < 128; ++i) push(block);
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 1024; ++i) push(block);
            allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            for (short i = 1; i <= 5; ++i)
            {
                block.AsSpan().Fill(i);
                push(block);
            }
            Array.Clear(block);
            sent.Set();
            token.WaitHandle.WaitOne();
            stopped = true;
        }));
    managed.StartRunning();
    Check(sent.Wait(TimeSpan.FromSeconds(5)) && allocated is >= 0 and < 1024 * 32);
    Check(managed.GetCaptureStatistics().Single().Statistics.Total.AudioUnits == 128 + 1024 + 5);
    var reference = new MixerAudioBlockConverter(new(rate, 2));
    var output = new short[rate / 10 * 2];
    Check(managed.Mixer.TryMixAttachedAudio(0, output, TimeSpan.Zero));
    int offset = 0;
    for (short i = 1; i <= 5; ++i)
    {
        var expected = reference.Convert(Enumerable.Repeat(i, 1920).ToArray());
        Check(output.AsSpan(offset, expected.Length).SequenceEqual(expected));
        offset += expected.Length;
    }
    Check(offset == output.Length);
    managed.StopRunning();
    Check(stopped);
    Console.WriteLine($"PASS: {rate} Hz attached microphone retained 100 ms, {allocated} bytes per 1024 input callbacks.");
}

// A window selection may be tied to the original MediaDevice instance.
using (var managed = new ManagedMediaMixer(2, 2))
{
    var window = new MediaDevice("window:fixture", "test", MediaDeviceKind.Screen);
    int open = 0;
    MediaDeviceSession Screen(Action<ScreenFrame> receive) =>
        MediaDeviceSession.Video(MediaDeviceKind.Screen, receive, (device, push, token) =>
        {
            Check(ReferenceEquals(device, window));
            Interlocked.Increment(ref open);
            try
            {
                push(new ScreenFrame(new byte[] { 96, 96, 96, 96, 128, 128 }, 2, 2));
                token.WaitHandle.WaitOne();
            }
            finally { Interlocked.Decrement(ref open); }
        });
    Expect<ArgumentException>(() => managed.AttachScreen(0, camera));
    Expect<ArgumentException>(() => managed.AttachScreenAtSourceSize(0, mic));
    Expect<ArgumentOutOfRangeException>(() => managed.AttachScreen(0, window, width: 319));
    Expect<ArgumentOutOfRangeException>(() => managed.AttachScreen(0, window, height: 8194));
    Expect<ArgumentOutOfRangeException>(() => managed.AttachScreen(0, window, frameRate: 0));
    Expect<ArgumentOutOfRangeException>(() => managed.AttachScreenAtSourceSize(0, window, frameRate: -1));
    managed.AttachScreen(0, window, sessionFactory: Screen);
    Check(open == 0);
    managed.StartRunning();
    byte[] picture = new byte[6];
    Check(open == 1 && managed.Mixer.TryMixAttachedVideo(0, picture, TimeSpan.Zero) && picture[0] == 96);
    Check(managed.GetCaptureStatistics().Single() is { Track: 0, IsVideo: true, Statistics.Total.VideoBytes: 6 });
    Expect<IOException>(() => managed.AttachScreen(0, window, sessionFactory: r =>
        MediaDeviceSession.Video(MediaDeviceKind.Screen, r, (_, _, _) => throw new IOException("window closed"))));
    Check(open == 1 && managed.Mixer.TryMixAttachedVideo(1, picture, TimeSpan.Zero) && picture[0] == 96);
    managed.AttachCamera(0, camera, sessionFactory: Camera);
    Check(open == 0 && cameras == 1);
    Check(managed.Mixer.TryMixAttachedVideo(2, picture, TimeSpan.Zero) && picture[0] == 64);
    managed.AttachScreenAtSourceSize(0, window, sessionFactory: Screen);
    Check(cameras == 0 && open == 1);
    managed.StopRunning();
    Check(open == 0);
    managed.StartRunning();
    Check(open == 1 && managed.Mixer.TryMixAttachedVideo(0, picture, TimeSpan.Zero) && picture[0] == 96);
    managed.AttachScreen(0, null);
    Check(open == 0 && managed.GetCaptureStatistics().Count == 0);
}

// A worker can fail before its first frame and still have a failing cancellation callback.
foreach (var device in new[] { camera, new MediaDevice("display", "test", MediaDeviceKind.Screen), mic })
{
    using var managed = new ManagedMediaMixer(2, 2);
    var startup = new IOException("failed to open");
    var cleanup = new IOException("failed to cancel");
    var offline = new IOException("still offline");
    int attempts = 0;
    [MethodImpl(MethodImplOptions.NoInlining)]
    void StartDevice(CancellationToken token)
    {
        if (++attempts == 1)
        {
            token.Register(() => throw cleanup);
            throw startup;
        }
        if (attempts == 2) throw offline;
    }
    MediaDeviceSession Video(Action<ScreenFrame> receive) =>
        MediaDeviceSession.Video(device.Kind, receive, (_, push, token) =>
        {
            StartDevice(token);
            push(new ScreenFrame(new byte[6], 2, 2));
            token.WaitHandle.WaitOne();
        });
    if (device == camera) managed.AttachCamera(0, device, sessionFactory: Video);
    else if (device == mic) managed.AttachMicrophone(0, device, sessionFactory: receive =>
        MediaDeviceSession.Microphone(receive, (_, push, token) =>
        {
            StartDevice(token);
            push([1, 1]);
            token.WaitHandle.WaitOne();
        }));
    else managed.AttachScreen(0, device, sessionFactory: Video);

    var error = Expect<AggregateException>(managed.StartRunning);
    Check(error.InnerExceptions is [var first, AggregateException cancellation] && first == startup &&
        cancellation.InnerExceptions is [var second] && second == cleanup);
    Check(!managed.IsRunning && managed.GetCaptureStatistics().Count == 0);
    Expect(managed.StartRunning, offline);
    Check(offline.StackTrace?.Contains(nameof(StartDevice)) == true);
    managed.StartRunning();
    Check(managed.IsRunning && attempts == 3 && managed.GetCaptureStatistics().Count == 1);
}

// Reject a bad source without detaching the active track, even if its new handle fails to close.
using (var managed = new ManagedMediaMixer(2, 2))
{
    managed.AttachCamera(0, camera, sessionFactory: Camera);
    managed.StartRunning();
    var cleanup = new IOException("handle failed to close");
    var handle = new FailingHandle(cleanup);
    var error = Expect<AggregateException>(() => managed.AttachVideo(0, () => (null!, handle)));
    Check(error.InnerExceptions is [ArgumentNullException { ParamName: "source" }, var second] && second == cleanup);
    byte[] picture = new byte[6];
    Check(cameras == 1 && managed.Mixer.TryMixAttachedVideo(0, picture, TimeSpan.Zero) && picture[0] == 64);
    managed.AttachCamera(0, camera, sessionFactory: Camera);
    Check(cameras == 1 && managed.Mixer.TryMixAttachedVideo(1, picture, TimeSpan.Zero) && picture[0] == 64);
    managed.StopRunning();
    Check(cameras == 0 && handle.Closes == 1);
}

// A muted device has queued, partially converted and historical samples.
// Resume without an intervening pull and compare with a fresh converter.
foreach (int rate in new[] { 48_000, 44_100 })
foreach (bool mute in new[] { true, false })
{
    using var resume = new ManualResetEventSlim();
    using var delivered = new ManualResetEventSlim();
    using var managed = new ManagedMediaMixer(2, 2, null, new MixerAudioFormat(rate, 2));
    short[] fresh = Enumerable.Repeat((short)1200, 960 * 2).ToArray();
    managed.AttachMicrophone(0, mic, sessionFactory: receive =>
        MediaDeviceSession.Microphone(receive, (_, push, token) =>
        {
            push(Enumerable.Repeat((short)4000, 1440 * 2).ToArray());
            resume.Wait(token);
            push(fresh);
            delivered.Set();
            token.WaitHandle.WaitOne();
        }));
    managed.StartRunning();
    Check(managed.TrySetAudioTrackMix(0, gain: mute ? 1 : 0, muted: mute));
    Check(managed.TrySetAudioTrackMix(0));
    resume.Set();
    Check(delivered.Wait(TimeSpan.FromSeconds(2)));
    var expected = new MixerAudioBlockConverter(new(rate, 2)).Convert(fresh).ToArray();
    var actual = new short[expected.Length];
    Check(managed.Mixer.TryMixAttachedAudio(0, actual, TimeSpan.Zero) && actual.SequenceEqual(expected));
}

// Exercise fragmented device callbacks, a pulled block crossing a converter boundary,
// and both explicit and mixer-selected rates without opening physical devices.
foreach (var (rate, channels, fixedFormat) in new[] { (44_100, 1, true), (44_100, 2, false), (11_025, 2, true) })
{
    var format = new MixerAudioFormat(rate, channels);
    using var managed = fixedFormat ? new ManagedMediaMixer(2, 2, null, format) : new ManagedMediaMixer(2, 2);
    short[] samples = Enumerable.Range(0, 1920).SelectMany(i => new short[] { (short)i, (short)(i + 200) }).ToArray();
    using var sent = new ManualResetEventSlim();
    MediaDeviceSession Open(Action<short[]> receive) => MediaDeviceSession.Microphone(receive, (_, push, token) =>
    {
        push(samples[..200]);
        push(samples[200..2100]);
        push(samples[2100..]);
        sent.Set();
        token.WaitHandle.WaitOne();
    });
    if (fixedFormat)
    {
        Expect<ArgumentException>(() => managed.AttachMicrophoneAtSampleRate(1, mic, 48_000));
        managed.AttachMicrophone(1, mic, sessionFactory: Open);
    }
    else managed.AttachMicrophoneAtSampleRate(1, mic, rate, sessionFactory: Open);
    managed.StartRunning();
    Check(sent.Wait(TimeSpan.FromSeconds(2)));
    var reference = new MixerAudioBlockConverter(new(rate, 2));
    var stereo = reference.Convert(samples.AsSpan(0, 1920)).ToArray()
        .Concat(reference.Convert(samples.AsSpan(1920)).ToArray()).ToArray();
    short[] expected = channels == 1 ? stereo.Chunk(2).Select(a => (short)Math.Round((a[0] + a[1]) / 2d)).ToArray() : stereo;
    var audio = new short[expected.Length];
    bool Pull(int first, Span<short> destination) => fixedFormat
        ? managed.Mixer.TryMixAttachedAudio(first, destination, TimeSpan.FromSeconds((double)first / rate))
        : managed.Mixer.TryMixAttachedAudio(first, destination, TimeSpan.FromSeconds((double)first / rate), rate);
    Check(Pull(0, audio.AsSpan(0, 127 * channels)));
    Check(Pull(127, audio.AsSpan(127 * channels)));
    Check(audio.SequenceEqual(expected));
}

using (var managed = new ManagedMediaMixer(2, 2))
{
    managed.AttachCamera(0, camera, sessionFactory: Camera);
    managed.AttachMicrophone(1, mic, sessionFactory: r =>
        MediaDeviceSession.Microphone(r, (_, push, _) => push(new short[1])));
    Expect<IOException>(managed.StartRunning);
    Check(!managed.IsRunning && cameras == 0);

    // Fail after the first video pull. The mixer must surface the worker's error on the
    // next frame, keep audio live and allow replacing just the stalled camera.
    using var stall = new ManualResetEventSlim();
    var timeout = new TimeoutException("camera stopped delivering frames");
    MediaDeviceSession? video = null;
    managed.AttachCamera(0, camera, sessionFactory: receive => video =
        MediaDeviceSession.Video(MediaDeviceKind.Camera, receive, (_, push, token) =>
        {
            push(new ScreenFrame(new byte[] { 80, 80, 80, 80, 128, 128 }, 2, 2));
            stall.Wait(token);
            throw timeout;
        }));
    using var disconnect = new ManualResetEventSlim();
    var disconnected = new IOException("microphone disconnected");
    MediaDeviceSession? current = null;
    managed.AttachMicrophone(1, mic, sessionFactory: r => current =
        MediaDeviceSession.Microphone(r, (_, push, token) =>
        {
            push(Enumerable.Repeat((short)1000, 960 * 2).ToArray());
            disconnect.Wait(token);
            throw disconnected;
        }));
    managed.StartRunning();
    byte[] picture = new byte[6];
    Check(managed.Mixer.TryMixAttachedVideo(0, picture, TimeSpan.Zero) && picture[0] == 80);
    var oldVideo = video!.Completion;
    stall.Set();
    Check(SpinWait.SpinUntil(() => oldVideo.IsFaulted, TimeSpan.FromSeconds(2)));
    Expect(() => managed.Mixer.TryMixAttachedVideo(1, picture, TimeSpan.Zero), timeout);
    short[] audio = new short[8];
    Check(managed.Mixer.TryMixAttachedAudio(0, audio, TimeSpan.Zero, 48_000) && audio.All(s => s == 1000));
    managed.AttachCamera(0, camera, sessionFactory: Camera);
    Check(managed.Mixer.TryMixAttachedVideo(2, picture, TimeSpan.Zero) && picture[0] == 64);
    disconnect.Set();
    Check(SpinWait.SpinUntil(() => current!.Completion.IsFaulted, TimeSpan.FromSeconds(2)));
    Expect(() => managed.Mixer.TryMixAttachedAudio(4, audio, TimeSpan.Zero, 48_000), disconnected);
    Check(managed.Mixer.TryMixAttachedVideo(3, picture, TimeSpan.Zero) && picture[0] == 64);
    Check(oldVideo.IsFaulted && managed.IsRunning);
}
Check(cameras == 0 && microphones == 0);
Console.WriteLine("PASS managed camera/screen/microphone lifecycle, capture statistics, PCM conversion, independent failures, replacement and rollback.");

sealed class FailingHandle(Exception failure) : IDisposable
{
    public int Closes { get; private set; }
    public void Dispose()
    {
        Closes++;
        throw failure;
    }
}
