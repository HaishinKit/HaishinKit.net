# Automatic video codec selection

Use `CodecCapabilities.GetPlaybackHardware(codec, hlg)` and
`GetPublishingHardware(codec, settings, hlg)` to display the ordered candidates.
These queries filter by target, format and applicable controls without opening a device.
Explicit choices can differ from the automatic list. Keep explicit factories when a
specific backend is required. Their errors propagate to the caller.

## Playback

Create a registry per input so reports are easy to associate with an input. For example,
pass this registry to the receiver or call its `CreateDecoder` for SDR playback.

```csharp
using HaishinKit.Codecs;
using HaishinKit.Mixer.Graphics;

var registry = new VideoCodecRegistry
{
    SdrMaximumRetainedBytes = GpuPlaybackDecoderFactory.DefaultMaximumRetainedBytes,
    DecoderSelectionProgress = new Progress<VideoCodecSelection>(choice =>
    {
        Console.WriteLine($"{choice.Codec} HLG={choice.Hlg} {choice.Backend ?? "standard"}");
        foreach (var failure in choice.Failures)
            Console.WriteLine($"{failure.Backend} {failure.Reason} {failure.Error.Message}");
    })
};
```

Automatic H.264, HEVC and AV1 SDR and HEVC or AV1 HLG playback share a startup policy.
The registry reports each hardware candidate that opens, along with earlier failures in
attempt order. A candidate can change before it delivers a picture. During this window
the decoder can replay a bounded prefix with the original timestamps. Reset starts a
new decision. Registered and explicitly requested factories bypass this observer.

During Enhanced RTMP negotiation, `RtmpInput` uses its input registry to
advertise the SDR formats it can receive. For example, a VP8-only registration
adds `vp08` without requiring a VP9 decoder. HLG negotiation checks HEVC and
AV1 separately from SDR. An advertised format can still fail to decode a
particular stream. Use `DecoderSelectionProgress` to follow automatic selection
when playback starts.

For SDR, use `SdrMaximumRetainedBytes` with automatic selection or pass the
budget to `CodecCapabilities.CreateHardwareDecoderRegistry` to require a
backend. See [native frame retention](video-surfaces.md#owned-gpu-images)
for the defaults and shared-device requirements on Windows.

For HEVC and AV1 Main10 HLG, `HlgMaximumRetainedBytes` sets the automatic
retention budget on all three platforms. On Windows, `HlgPlaybackDevice`
supplies a borrowed D3D11 device to Media Foundation and NVDEC. The AV1 SDR
overrides do not apply to HLG. To require a particular backend, see
[Main10 HLG playback](video-surfaces.md#composing-and-forwarding-main10-hlg).

On macOS, SDR AV1 can choose VideoToolbox when a new sequence arrives. It reports
hardware at the first picture of that sequence. A fallback to libaom after a session
failure persists until reset. If the initial hardware probe already ruled out VideoToolbox,
the registry opens the standard decoder directly. Resetting that decoder does not repeat
the decision. Missing bridge libraries or AV1 exports report `LibraryMissing`, while a
working bridge on hardware without AV1 decoding reports `Unsupported`.
For all automatic paths a null backend signals the decision to try the standard decoder.
The report precedes that attempt so the earlier errors remain available if it also fails.
Handle the decoder exception separately.

The decoder calls `IProgress.Report` on its own thread. Keep custom observers short
and avoid reentry. `Progress<T>` posts asynchronously and can deliver reports after
the decoder has moved on. Use an ordered observer when correlating events. Each
snapshot contains the entire failure history for that decision.

After you call `CloseAsync()`, RTMP or SRT playback can still deliver pictures
until cancellation reaches the decoder. During a synchronous `Push` or `Drain`,
the receiver checks the decoder's cancellation token before notifying the video
observer and again before queueing the picture. A callback already in progress
can finish. A normal end of input still delivers delayed pictures. Await
shutdown before releasing resources used by the decoder.

## Publishing

Probe on a worker thread (MTA on Windows) before connecting. The live output opens
its own session and can choose a different device under load.

```csharp
using HaishinKit.Codecs;
using HaishinKit.Streaming;

var settings = new VideoEncoderSettings(1920, 1080, 60, 6_000_000);
var probe = CodecCapabilities.ProbePublishingEncoder(
    VideoStreamCodec.H264AnnexB, settings, false, out var backend, out var failures);
foreach (var failure in failures)
    Console.WriteLine($"{failure.Backend} {failure.Reason}");
if (probe.Available) Console.WriteLine(backend ?? "standard");
else Console.Error.WriteLine(probe.Error);
```

Choose the [GPU at startup](video-surfaces.md#choosing-a-gpu-at-startup) before
probing. On Windows, pass a shared D3D11 device via
`VideoCodecRegistry.PublishingDevice` for SDR or `HlgVideoOutput` for HLG.
Media Foundation and NVENC borrow this device. Keep it alive until the output
has drained and been disposed. Vulkan Video uses its own buffer path. On Linux,
automatic VA-API selection prefers DMA-BUF for default SDR H.264 settings.
Explicit VA-API registration keeps the direct libva path for those settings.

Call `IVideoEncoder.Drain()` to collect delayed samples before disposal. The
native NVENC and VA-API bridges end input even if the flush fails. Further input
and rate changes fail with `InvalidOperationException` after drain and
`ObjectDisposedException` after disposal. This check precedes a DXGI upload,
a DMA-BUF import or a new AV1 HLG bitrate probe.

`MediaMixerOutput.VideoEncoderSelection` describes the primary live video track.
Renditions and independent video inputs open their own encoders. Check
[each track's selection](gpu-video-statistics.md#gpu-decisions-by-video-track)
for the selected backend and earlier failures. A null selection means automatic
selection was bypassed, for example by recording, an explicit encoder, disabled
hardware preference or B-frame controls. A selection with a null `Backend`
indicates the standard route. `SelectedVideoHardware` remains a shortcut for
the primary backend.

The standard route can itself use hardware. To check whether a picture is native,
use [the frame and surface APIs](video-surfaces.md). A codec name alone cannot tell
you whether a transfer occurred.
