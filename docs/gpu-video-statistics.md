# GPU video statistics

Take two snapshots around a workload. Warm up the pipeline before the first
snapshot and drain workers before the last one. Include disposal if you want
to account for decoder eviction and the final buffer budget.

```csharp
using HaishinKit.Mixer.Graphics;

var start = GpuVideoStatistics.Capture();
// Run the playback, preview and publishing workload here.
var end = GpuVideoStatistics.Capture();
Console.WriteLine($"Original images {end.MixerPassthroughFrames - start.MixerPassthroughFrames}");
Console.WriteLine($"GPU copies {end.GpuCopies - start.GpuCopies}");
Console.WriteLine($"Readbacks {end.FrameReadbacks - start.FrameReadbacks}");
Console.WriteLine($"Known reuploads {end.PlaybackReuploads - start.PlaybackReuploads}");
Console.WriteLine($"Currently buffered {end.BufferedPlaybackBytes} bytes");
```

Counters are shared by all users of the loaded SDK assembly, including probes.
Each read is atomic. Work can continue between reads, so take measurements in
an isolated process if you need exact deltas. Reading a snapshot never resets it.

## Why a scene used packed input

Use the diagnostic overload at the point where the mixer decides how to compose.
Keep the original layer references alive until the call returns.

```csharp
int accepted = mixer.MixGpuVideo(layers, scratch, timestamp, out var diagnostic);
if (diagnostic != null)
    Console.WriteLine($"{diagnostic.Reason} {diagnostic.Message}");
```

`PackedInputRequired` means the chosen compositor expects packed data.
`Unsupported` covers incompatible native layers and scenes declined by the backend.
A recoverable native exception is available through `diagnostic.Error` when one was
caught. For native SDR or HLG composition without the mixer, use
`VideoCompositor.TryComposeGpu(width, height, layers, out var diagnostic)`.
Dispose its returned frame after use. For a subsequent fallback from packed Vulkan
composition to CPU, inspect the compositor's separate `FallbackDiagnostic`.

On Linux, if VA-API composition fails to initialize, the compositor keeps
the original diagnostic for subsequent compatible DMA-BUF scenes at the
same canvas size. A different valid canvas size triggers a new attempt.
A rejected scene has its own diagnostic and leaves the cached failure intact.

The mixer can return zero because all native outputs skipped the picture or
because only host outputs were registered. A null diagnostic is compatible with
either situation. Use `MixerOutputReadbacks` to detect output-side copies.

When the built-in NV12 CPU compositor handles the fallback, the mixer validates
all layers but skips readback for zero-opacity or offscreen placements and
layers behind an opaque, unmasked, unscaled canvas. Visible placements of the
same `GpuVideoFrame` object share one readback within that call. Separate
`Retain()` results can still require separate copies. A scene with only
zero-opacity layers increments `MixerCompositionFallbacks` once and needs no
frame readbacks on this path. Custom compositors receive every layer in order.

## Why an HLG scene used packed input

When `MediaSendQueue.SendHlg` evaluates a scene for an `IGpuVideoOutput`,
it records the decision on the corresponding `HlgVideoOutput`. This includes
SDR conversion. Inspect both snapshots after the worker has drained.

```csharp
if (hlg.LastGpuCompositionDiagnostic is { } scene)
    Console.WriteLine($"HLG scene {scene.Stage} {scene.Reason}");
if (queue.LastGpuReadbackDiagnostic is { } sink)
    Console.WriteLine($"GPU submission {sink.Reason}");
```

The native surface path reports `LayerLimitExceeded` above 128 input layers.
It applies the 256 MiB upload limit after excluding layers hidden behind
an unscaled, fully opaque canvas without a mask or rounded corners. Host
images and masks above that limit trigger `UploadBudgetExceeded`.
`RetryDeferred` identifies a temporary pause in uploads or composition.
Check `Stage` to distinguish them. A recoverable native failure can include
the original exception in `Error`. Packed composition may still use Vulkan.

The scene snapshot starts at null. A successful native composite or a direct
P010 scene clears it, even if the sink then requests readback. A scene
evaluated with `PreferGpuFrames` disabled also clears it. Direct GPU packets
that bypass scene evaluation, sinks without GPU input and standalone
`Compose` or `ComposeSurface` calls leave it unchanged. Each snapshot tracks
its own latest decision, so the two can refer to different frames.

## Why one output requested packed input

After `MixGpuVideo` or `DeliverGpuVideo`, inspect each registered
`MediaMixerOutput` separately. For a queued publisher, inspect its
`MediaSendQueue` on the worker after processing the packet, or after draining.
Enqueuing with `VideoGpu` only retains the frame. The worker chooses the route.

```csharp
// Deliver a canvas-sized NV12 frame to the registered publisher.
mixer.DeliverGpuVideo(frame, timestamp, scratch);
if (publisher.LastGpuReadbackDiagnostic is { } output)
    Console.WriteLine($"Publisher requested packed input ({output.Reason})");

// For a separate queued publisher, after its worker has drained
if (queue.LastGpuReadbackDiagnostic is { } queued)
    Console.WriteLine($"Queue requested packed input ({queued.Reason})");
```

Both properties report `GpuVideoStage.Output`. A reason describes a request,
even if the subsequent copy fails. Multiple publishers can share a single
mixer readback while a preview accepts the original GPU image.

| Reason | Decision |
| --- | --- |
| `OutputSizeMismatch` | The image and destination dimensions differ. The SDR queue resizes on the worker. This check takes precedence over transforms. |
| `OutputTransformRequired` | A queued transform or SDR-to-HLG conversion needs packed input. P010 still requires a matching HLG destination. |
| `PackedInputRequired` | The queue's sink has no `IGpuVideoOutput` interface. |
| `EncoderRequiresPixels` | The active encoder behind the SDK wrappers has no `IGpuVideoEncoder` interface. |
| `EncoderRejectedFrame` | `CanEncode` declined the image. The device, storage, format or import path may be incompatible. The precise cause is unknown. |
| `OutputRequestedReadback` | An external GPU sink returned `Readback` without further detail. |

These thread-safe snapshots start at null. A completed GPU submission replaces
the previous decision, clearing it on `Accepted` or `Skipped`.
`MediaMixerOutput.LastGpuReadbackDiagnostic` covers the main encoder only.
The queue reports the first handoff of each
`VideoGpu` packet, preserving an SDR readback reason across any later HLG
composition. For `VideoHlg` scenes, it tracks native submissions, including
requests to recompose from packed layers.

Packed input, scenes with no GPU submission, queue drops and exceptions before
a decision leave the previous value intact. Check that a GPU handoff actually
ran before attributing a snapshot to a specific picture. Polling can miss
intermediate decisions. Use transfer counters for actual copies.

## GPU decisions by video track

Call `MediaMixerOutput.GetVideoTrackDiagnostics` with the configured video
track ID. ID 0 mirrors the main encoder properties. An unknown ID or an
audio-only ID returns null. You can read the snapshot from any thread,
including after disposal.

```csharp
if (publisher.GetVideoTrackDiagnostics(7) is { } track)
{
    if (track.VideoEncoderSelection is { } choice)
        Console.WriteLine($"Encoder {choice.Backend ?? "standard"}, rejected {choice.Failures.Count}");
    if (track.LastGpuReadbackDiagnostic is { } decision)
        Console.WriteLine($"Track {track.TrackId} requested pixels at {decision.Stage} ({decision.Reason})");
}
```

A failed GPU resize reports `Scaling` on each active rendition that needs
the shared readback, even if the copy fails. On Linux, the scaler retains
DMA-BUF pool initialization failures by resolution until disposal.
An encoder that requires packed pixels or rejects its resized image
reports `Output` only on that rendition.
Smaller renditions can still use the GPU. Direct acceptance clears that
rendition's reason. Packed submissions and skipped or disabled renditions
preserve it. Independent `VideoInputs` receive packed pictures, so they
report encoder selection only.

Use `GetTrackStatistics()` for GPU inputs and failures per track.
`FrameReadbacks` counts successful copies across the process. Several
tracks can report the same decision for one copy.

## What the counters measure

| Counters | Counting point |
| --- | --- |
| `MixerPassthroughFrames`, `MixerComposedFrames` | One per `MixGpuVideo` scene forwarded with the original image or a new native composite, respectively. Counted before individual outputs run. |
| `MixerDirectSubmissions`, `EncoderSubmissions` | One per output that accepts a native frame from `DeliverGpuVideo`, and one per successful GPU input to a mixer encoder, respectively. Each rendition counts separately. |
| `MixerOutputReadbacks` | One successful packed copy shared by all outputs requiring host pixels during one delivery. |
| `MixerCompositionFallbacks` | One nonempty GPU scene staged for packed composition. This can reflect an explicit compositor choice or an unsupported native scene. |
| `AutomaticCpuFrames` | Successful CPU renders after an Auto Vulkan fallback. Check the affected `VideoCompositor.FallbackDiagnostic` for the stage, reason and original error. Explicit CPU renders are excluded. |
| `FrameReadbacks`, `FrameUploads` | Successful full-picture transfers in the built-in frame APIs and Vulkan compositor. Explicit copies from Vulkan mappings count. Borrowing a mapping, reading an already packed CPU surface and uploading masks do not. |
| `PlaybackReuploads` | Subset of uploads where HLG composition or Vulkan can still identify a playback image whose readback succeeded. Copying pixels into another array loses this identity. |
| `GpuCopies` | Explicit D3D11 and Vulkan GPU picture copies, once per image across all planes. Includes DXGI export snapshots, import copies and texture staging for GPU sampling. Excludes shader work and staging for host access. |
| `PlaybackReadbackFailures` | Failed playback readbacks replaced with black. |
| `PreviewReplacements`, `QueueDrops` | Unread GPU images overwritten in a preview, and GPU packets rejected by a send queue or discarded on shutdown. |
| `BufferedPlaybackBytes` | Current sum of packed image sizes in decoder windows. Excludes independent retained references, pools, driver padding and other GPU resources. |

One picture can affect multiple counters. A preview and an encoder can each
accept a native frame while a third output needs a readback. An encoder can
perform its own conversion or fallback. Custom frames, application code,
native libraries and drivers can also copy data outside the measured calls.
Zero observed transfers alone cannot establish end-to-end zero-copy operation.

## Local checks

Run `validation/gpu-handoff` for delivery, retention, NV12 and P010 queue
decisions, failures and drops, `validation/mixer-output` for per-output
readback reasons and shared copies, `validation/send-queue` for worker allocations,
and `validation/video-compositor` for automatic fallback and mapped copies.
Run `validation/hlg-output` for HLG composition decisions. On macOS,
`validation/mac-surfaces` checks automatic and explicit VideoToolbox playback,
Metal conversion of a retained image and reupload of an evicted picture.
Run `validation/mixer-output` with `--metal-renditions` for
per-track submissions. Use `validation/windows-surfaces` and
`validation/dxgi-preview` on Windows for texture copies and direct rendering.
