using System.Diagnostics;
using HaishinKit.Mixer;
using HaishinKit.Mixer.Graphics;
using HaishinKit.Mixer.Audio;
using HaishinKit.Mixer.Video;

const int size = 16, length = size * size * 3 / 2;
var scratch = new byte[length];
Require(GpuVideoCapabilities.Probe(0, size).Storage == null && GpuVideoCapabilities.Probe(size, 3).Storage == null);
Require(!GpuVideoCapabilities.CanCompose(size, size, []) && !GpuVideoCapabilities.CanCompose(size, size, [default]));
Reject<ArgumentOutOfRangeException>(() => new GpuPlaybackDecoderFactory(HaishinKit.Streaming.VideoStreamCodec.H264AnnexB)
    { MaximumRetainedBytes = 0 });
Reject<ArgumentOutOfRangeException>(() => HaishinKit.Codecs.CodecCapabilities.CreateHlgDecoderRegistry(
    "vaapi", HaishinKit.Streaming.VideoStreamCodec.HevcAnnexB, preferGpuFrames: true, maximumRetainedBytes: 0));
#if WINDOWS
Reject<ArgumentOutOfRangeException>(() => new HaishinKit.Codecs.VideoCodecRegistry { HlgMaximumRetainedBytes = 0 });
#endif
if (args is ["--child", var path])
{
    using var reader = SharedVideoPreview.Open(path, size, size);
    long sequence = 0;
    var deadline = Stopwatch.StartNew();
    while (sequence != 5001 && deadline.Elapsed < TimeSpan.FromSeconds(10))
    {
        if (!reader.TryRead(scratch, ref sequence, out var pts)) { Thread.Yield(); continue; }
        Require(pts.Ticks == sequence && !scratch.AsSpan().ContainsAnyExcept((byte)sequence));
    }
    Require(sequence == 5001 && !reader.TryRead(scratch, ref sequence, out _));
    return;
}

CapabilityCheck.Run();
#if !WINDOWS
CompositionLayerCheck.Run();
#endif

var name = Path.Combine(Path.GetTempPath(), $"hk-{Guid.NewGuid():N}");
using (var writer = SharedVideoPreview.Create(name, size, size))
{
    Reject<IOException>(() => SharedVideoPreview.Create(name, size, size));
    Reject<InvalidDataException>(() => SharedVideoPreview.Open(name, 8, 32));
    using var reader = SharedVideoPreview.Open(name, size, size);
    Reject<InvalidOperationException>(() => reader.Publish(scratch, default));
    long sequence = 0;
    Require(!reader.TryRead(scratch, ref sequence, out _));
    var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false };
    if (Path.GetFileNameWithoutExtension(start.FileName) == "dotnet")
        start.ArgumentList.Add(typeof(Program).Assembly.Location);
    start.ArgumentList.Add("--child");
    start.ArgumentList.Add(name);
    using var child = Process.Start(start)!;
    for (int i = 1; i <= 5001; i++)
    {
        scratch.AsSpan().Fill((byte)i);
        writer.Publish(scratch, TimeSpan.FromTicks(i));
        if (i % 20 == 0) Thread.Sleep(1);
    }
    Require(child.WaitForExit(15000) && child.ExitCode == 0);
}
Require(!File.Exists(name));
if (!OperatingSystem.IsWindows())
{
    using (var writer = SharedVideoPreview.Create(name, size, size))
    {
        File.Move(name, name + ".moved");
        File.Copy(name + ".moved", name);
    }
    Require(File.Exists(name));
    File.Delete(name);
    File.Delete(name + ".moved");
    using var missing = SharedVideoPreview.Create(name, size, size);
    File.Delete(name);
}
Console.WriteLine("PASS: separate preview reader, 5001 publications, rejected layout, exclusive creation and cleanup");

// Inject failures into the private lazy memory owner without a native decoder.
foreach (Exception? error in new Exception?[] { null, new IOException(), new InvalidDataException(),
    new UnauthorizedAccessException(), new ArgumentException(), new InvalidCastException(), new TimeoutException() })
foreach (bool evictFirst in new[] { false, true })
{
    var failed = new Counters { Fail = true, Error = error };
    using var input = new Image(failed);
    var type = typeof(GpuPlaybackDecoderFactory).GetNestedType("Image", System.Reflection.BindingFlags.NonPublic)!;
    using var owner = (System.Buffers.MemoryManager<byte>)Activator.CreateInstance(type,
        System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance, null, [input], null)!;
    var memory = (ReadOnlyMemory<byte>)type.GetProperty("Pixels",
        System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(owner)!;
    long failures = GpuVideoStatistics.Capture().PlaybackReadbackFailures;
    if (evictFirst) ((IDisposable)owner).Dispose();
    var span = memory.Span;
    Require(!span[..(size * size)].ContainsAnyExcept((byte)16) && !span[(size * size)..].ContainsAnyExcept((byte)128));
    ((IDisposable)owner).Dispose();
    Require(memory.Span.SequenceEqual(span) && failed.Reads == 1 && failed.Live == 1);
    Require(GpuPlaybackDecoderFactory.Retain(new(memory, size, size, 0, 0, size, size)) == null);
    Require(GpuVideoStatistics.Capture().PlaybackReadbackFailures == failures + 1);
}
Console.WriteLine("PASS: failed readback and eviction leave readable NV12 black without a retained GPU image");

PlaybackReadbackCheck.Run();
FrameLifetimeCheck.Run();
AutomaticDecoderCheck.Run();

var mixer = new MediaMixer(size, size);
var previewCounters = new Counters();
using (var pending = new VideoPreviewOutput())
using (var frame = new Image(previewCounters))
{
    var mono = new MediaMixer(size, size, null, new MixerAudioFormat(48000, 1));
    mono.RegisterOutput(pending);
    mono.UnregisterOutput(pending);
    mixer.RegisterOutput(pending);
    var before = GpuVideoStatistics.Capture();
    for (int i = 0; i < 64; i++)
    {
        Require(mixer.DeliverGpuVideo(frame, TimeSpan.FromTicks(i), Span<byte>.Empty) == 1);
        Require(previewCounters.Live == 2 && previewCounters.Reads == 0);
    }
    var after = GpuVideoStatistics.Capture();
    Require(after.MixerDirectSubmissions - before.MixerDirectSubmissions == 64 &&
        after.PreviewReplacements - before.PreviewReplacements == 63 &&
        after.MixerOutputReadbacks == before.MixerOutputReadbacks);
    Require(pending.TryTake(out var owned, out var cpu, out var time));
    Require(owned != null && cpu == null && time == TimeSpan.FromTicks(63));
    Require(!pending.TryTake(out _, out _, out _));
    pending.SubmitGpuVideo(default, frame);
    pending.Clear();
    Require(previewCounters.Live == 2);
    Require(GpuVideoStatistics.Capture().PreviewReplacements == after.PreviewReplacements);
    pending.SubmitGpuVideo(default, frame);
    byte[] bytes = new byte[length];
    ((HaishinKit.Streaming.IStreamPlaybackOutput)pending).OnVideo(new(bytes, size, size));
    Require(GpuVideoStatistics.Capture().PreviewReplacements == after.PreviewReplacements + 1);
    bytes[0] = 42;
    Require(pending.TryTake(out var empty, out var copy, out var none) &&
        empty == null && copy?.Pixels.Span[0] == 0 && none == null);
    pending.SubmitGpuVideo(default, frame);
    pending.Dispose();
    Require(pending.SubmitGpuVideo(default, frame) == GpuVideoSubmission.Skipped);
    Require(GpuVideoStatistics.Capture().PreviewReplacements == after.PreviewReplacements + 1);
    Require(previewCounters.Live == 2 && previewCounters.Reads == 0);
    owned!.Dispose();
    mixer.UnregisterOutput(pending);
}
Require(previewCounters.Live == 0);
Console.WriteLine("PASS: bounded preview, skipped frames, no readback, CPU fallback and independent lifetime.");
var counters = new Counters();
var direct = new Sink(true);
var host = new Sink(false);
using (var frame = new Image(counters))
{
    var before = GpuVideoStatistics.Capture();
    var ignored = new Sink(false, skip: true);
    mixer.RegisterOutput(ignored);
    Require(mixer.DeliverGpuVideo(frame, default, Span<byte>.Empty) == 0 && counters.Reads == 0 && ignored.Host == 0);
    mixer.RegisterOutput(direct);
    GpuVideoLayer layer = new(frame, 0, 0, size, size);
    Require(mixer.MixGpuVideo([layer], scratch, default) == 1 && counters.Reads == 0 && direct.Gpu == 1);
    mixer.RegisterOutput(host);
    mixer.RegisterOutput(new Sink(false));
    mixer.RegisterOutput(new Sink(true));
    Require(mixer.MixGpuVideo([layer], scratch, default, out var reason) == 2 &&
        reason == null && counters.Reads == 1 && host.Host == 1);
    var delivered = GpuVideoStatistics.Capture();
    Require(delivered.MixerPassthroughFrames - before.MixerPassthroughFrames == 2 &&
        delivered.MixerComposedFrames == before.MixerComposedFrames &&
        delivered.MixerDirectSubmissions - before.MixerDirectSubmissions == 3 &&
        delivered.MixerOutputReadbacks - before.MixerOutputReadbacks == 1 &&
        delivered.MixerCompositionFallbacks == before.MixerCompositionFallbacks);
    Require(mixer.MixGpuVideo([layer with { DrawWidth = 8 }], scratch, default, out reason) == 0 &&
        reason is { Stage: GpuVideoStage.Composition, Reason: GpuVideoFailure.Unsupported } && counters.Reads == 2);
    using (var cpu = new VideoCompositor(VideoCompositorMode.Cpu))
        Require(cpu.TryComposeGpu(size, size, [layer], out reason) == null &&
            reason?.Reason == GpuVideoFailure.PackedInputRequired);
    byte[] alpha = new byte[size * size];
    Array.Fill(alpha, (byte)255);
    alpha[8 * size + 8] = 0;
    var source = new VideoLayer(new byte[length], size, size, 0, 0, size, size, Alpha: alpha)
        { Format = VideoLayerFormat.Nv12SrgbBt601, CornerRadius = 6 };
    var masked = new GpuVideoLayer(frame, source);
    Require(masked.HasMask && masked.Format == source.Format && masked.MaskWidth == size &&
        (masked with { CornerRadius = double.NaN }).CornerRadius == 0);
    Require(mixer.MixGpuVideo([masked], scratch, default) == 0 && counters.Reads == 3 &&
        scratch[0] == 16 && scratch[8 * size + 8] == 16 && scratch[8 * size + 5] == 88);
    Reject<ArgumentException>(() => mixer.MixGpuVideo([layer with { Alpha = new byte[1] }], scratch, default));
    Reject<ArgumentException>(() => mixer.MixGpuVideo([layer with { Format = VideoLayerFormat.P010HlgBt2020 }], scratch, default));
    Require(counters.Reads == 3 && direct.Gpu == 2);
    var composed = GpuVideoStatistics.Capture();
    Require(composed.MixerCompositionFallbacks - delivered.MixerCompositionFallbacks == 2 &&
        composed.MixerOutputReadbacks == delivered.MixerOutputReadbacks &&
        composed.MixerDirectSubmissions == delivered.MixerDirectSubmissions &&
        composed.FrameReadbacks == before.FrameReadbacks);
    Require(!GpuVideoCapabilities.CanComposeHlg(size, size, [default]));
    Console.WriteLine("PASS: rounded and alpha masks survive fallback, invalid planes and formats rejected");
}
Require(counters.Live == 0);
Console.WriteLine("PASS: native-only delivery, one readback for multiple outputs, scaled fallback");
GpuFallbackCheck.Run();

foreach (string mode in new[] { "native", "skip", "host", "packed", "resize", "transform", "unreadable",
    "overflow", "stop", "cancel", "closed", "throw" })
{
    var stats = new Counters { Fail = mode == "unreadable" };
    using var queue = new MediaSendQueue(size, size, 2);
    long drops = GpuVideoStatistics.Capture().QueueDrops;
    using (var frame = new Image(stats))
    {
        queue.VideoGpu(default, frame);
        queue.VideoGpu(TimeSpan.FromMilliseconds(33), frame);
        if (mode == "overflow") queue.VideoGpu(TimeSpan.FromMilliseconds(66), frame);
    }
    Require(stats.Live == 2);
    Require(GpuVideoStatistics.Capture().QueueDrops - drops == (mode == "overflow" ? 1 : 0));
    var sink = new Sink(mode is not ("host" or "unreadable"), mode == "throw", mode == "skip");
    IFormattedMediaMixerOutput output = mode == "packed" ? new PackedSink(sink) : sink;
    using var cancel = new CancellationTokenSource();
    queue.Drain();
    if (mode == "stop") queue.Stop();
    if (mode == "cancel") cancel.Cancel();
    var transport = mode == "closed" ? Task.CompletedTask : new TaskCompletionSource().Task;
    Require(queue.LastGpuReadbackDiagnostic == null);
    void Run() => queue.Send(output, transport, new(48000, 2), cancel, TimeSpan.FromSeconds(5),
        _ => { }, mode == "resize" ? 8 : size, size, mode == "transform" ? layers => layers[0].Pixels : null);
    if (mode == "cancel") Reject<OperationCanceledException>(Run);
    else if (mode is "overflow" or "closed") Reject<IOException>(Run);
    else if (mode == "throw") Reject<InvalidOperationException>(Run);
    else if (mode == "unreadable") Reject<NotSupportedException>(Run);
    else Run();
    GpuVideoFailure? reason = mode switch
    {
        "resize" => GpuVideoFailure.OutputSizeMismatch,
        "transform" => GpuVideoFailure.OutputTransformRequired,
        "packed" => GpuVideoFailure.PackedInputRequired,
        "host" or "unreadable" => GpuVideoFailure.OutputRequestedReadback,
        _ => null
    };
    Require(queue.LastGpuReadbackDiagnostic?.Reason == reason &&
        queue.LastGpuReadbackDiagnostic is null or { Stage: GpuVideoStage.Output });
    Require(stats.Live == 0 && stats.Reads == (mode == "unreadable" ? 1 : reason != null ? 2 : 0));
    Require(sink.Host == (mode == "unreadable" ? 0 : stats.Reads) && sink.Gpu == (mode == "native" ? 2 : mode == "throw" ? 1 : 0));
    int expectedDrops = mode switch
    {
        "overflow" => 3, // One rejected packet and two still pending.
        "stop" or "cancel" or "closed" => 2,
        "throw" or "unreadable" => 1, // Processing started on the first packet.
        _ => 0
    };
    long actualDrops = GpuVideoStatistics.Capture().QueueDrops - drops;
    if (actualDrops != expectedDrops)
        throw new InvalidDataException($"{mode} dropped {actualDrops} GPU packets, expected {expectedDrops}.");
    if (mode == "stop")
    {
        using var late = new Image(stats);
        queue.VideoGpu(default, late);
        Require(stats.Live == 1 && GpuVideoStatistics.Capture().QueueDrops - drops == expectedDrops + 1);
    }
}
Console.WriteLine("PASS: queue readback reasons, transforms, failed copies, retain/release, drain, overflow, stop and cancellation");

static void Reject<T>(Action test) where T : Exception
{
    try { test(); }
    catch (T) { return; }
    throw new InvalidDataException($"Expected {typeof(T).Name}.");
}
static void Require(bool ok)
{
    if (!ok) throw new InvalidDataException("GPU handoff invariant failed.");
}
sealed class Counters { public int Live, Reads; public bool Fail; public Exception? Error; }
sealed class Image : GpuVideoFrame
{
    readonly Counters state;
    bool disposed;
    public Image(Counters state, VideoSurfaceStorage storage = VideoSurfaceStorage.DxgiTexture)
        : base(16, 16, VideoLayerFormat.Nv12Bt601, storage)
    {
        this.state = state;
        state.Live++;
    }
    public override GpuVideoFrame Retain() => disposed ? throw new ObjectDisposedException(nameof(Image)) : new Image(state, Storage);
    public override bool TryCopyTo(Span<byte> pixels)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        state.Reads++;
        pixels.Fill(88);
        if (state.Error != null) throw state.Error;
        return !state.Fail;
    }
    public override void Dispose()
    {
        if (!disposed) state.Live--;
        disposed = true;
    }
}
sealed class PackedSink(Sink sink) : IFormattedMediaMixerOutput
{
    public void OnVideo(TimeSpan time, ReadOnlySpan<byte> data, int width, int height) => sink.OnVideo(time, data, width, height);
    public void OnAudio(TimeSpan time, ReadOnlySpan<short> samples, MixerAudioFormat format) => throw new InvalidOperationException();
}
sealed class Sink(bool direct, bool fail = false, bool skip = false) : IFormattedMediaMixerOutput, IGpuVideoOutput
{
    public int Host, Gpu;
    public GpuVideoSubmission SubmitGpuVideo(TimeSpan time, GpuVideoFrame frame)
    {
        if (skip) return GpuVideoSubmission.Skipped;
        if (!direct) return GpuVideoSubmission.Readback;
        using var check = frame.Retain();
        Gpu++;
        if (fail) throw new InvalidOperationException();
        return GpuVideoSubmission.Accepted;
    }
    public void OnVideo(TimeSpan time, ReadOnlySpan<byte> data, int width, int height)
    {
        if (data.Length != width * height * 3 / 2 || !data.Contains((byte)88)) throw new InvalidDataException();
        Host++;
    }
    public void OnAudio(TimeSpan time, ReadOnlySpan<short> samples, MixerAudioFormat format) => throw new InvalidOperationException();
}
