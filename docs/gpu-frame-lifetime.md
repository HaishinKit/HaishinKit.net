# GPU frame ownership

Each `GpuVideoFrame` reference has one owner. A decoder callback, an output callback and a
`GpuVideoLayer` borrow their input. Keep the frame and any alpha plane live and immutable
through the call. Use `Retain()` for a separate reference and dispose it when its consumer
finishes. Never race disposal of a reference with its use.

| Operation | Who releases the reference? |
| --- | --- |
| `VideoPreviewOutput.SubmitGpuVideo` | The preview retains its own reference. Replacement, rejection, `Clear` or disposal releases it outside the preview lock. |
| `VideoPreviewOutput.TryTake`, `MediaMixer.TryMixAttachedGpuVideo` | The caller disposes a non-null result, even if the producer has stopped. |
| `MediaSendQueue.VideoGpu` | The queue retains one reference. Rejection, stop and sender exit release pending references. The worker releases its active packet after the sink returns or throws. |
| `MediaSendQueue.VideoHlg` | The queue copies layer descriptors. Keep source pixels and masks immutable until consumed. The worker acquires native references while composing. |
| `VideoCompositor.TryComposeGpu` | The caller disposes a non-null result. A pass-through result owns a separate reference to the input image. |

SDR preview and HLG publishing use the same scoped layer storage for retained images and
uploads. A failed attachment releases the incoming reference and scope exit releases
previous attachments. Backend-specific device checks, color conversion and fallback
policies still apply. An opaque full-canvas P010 foreground can preserve its exact sample
values on DXGI, DMA-BUF and IOSurface. Alpha, rounded corners, scaling or placement
changes require composition. A sink exception never requests a second submission.

Run `dotnet run --project validation/gpu-handoff -c Release` for managed lifetime checks
with simulated images. Use `validation/send-queue` to measure steady-state allocations.
Hardware validation and device requirements are described in [Video surface lifetime](video-surfaces.md).
