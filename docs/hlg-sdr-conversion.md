# HLG to SDR preview conversion

`HaishinKit.Mixer.Video.HlgSdrConverter.Convert(frame, cancellation)` converts tightly packed little-endian limited-range P010 BT.2020 HLG into a new limited-range BT.601 NV12 `ScreenFrame`. Width and height must be positive and even; the input format and exact pixel/optional alpha lengths are checked. The source is unchanged and alpha is copied. The existing Studio mapping is preserved: inverse HLG curve, BT.2020 primaries, nominal 1000 cd/m2 display, 203 cd/m2 SDR white, highlight compression, BT.709 primary conversion, SDR transfer and BT.601 NV12 packing. It does not provide display-specific HDR rendering or metadata negotiation.

`HlgSdrConversionWorker` keeps at most one conversion active and one replaceable pending request. Call `Request(frame, worker.Generation)` without waiting to obtain the most recent completed SDR frame. Frame memory must remain immutable while retained by the worker. Duplicate frame references do not restart conversion. `Reset()` increments the generation and clears pending/completed state; active old-generation conversions are never published. Requests with old generations or after disposal return null. Invalid frames throw synchronously, and unexpected conversion failures are available through `LastError`. `DisposeAsync()` cancels active conversion and waits for it; concurrent disposal calls share the same completion task. No UI framework, GPU or native library is required.

## Choosing the output lifetime

Use `Request` for an independently readable result. This path uploads packed P010 and reads back NV12 when Vulkan is available. Its host pixels remain accessible after subsequent requests, reset and disposal.

Use `RequestBorrowed` for one synchronous consumer, such as Studio's render worker. The returned `ScreenFrame` is valid until the next request, reset or disposal. Serialize those calls with use of the result. The worker reuses up to three sets of buffers for a given size. One result can still be borrowed while the next one is ready and a third is being written. CPU and GPU previews reuse storage for the copied alpha mask. Only CPU conversion needs a packed NV12 output buffer. Copy any planes you need to keep before the borrow ends. When switching to `Request`, allow for a null result while the first owned picture is being converted.

For GPU previews, pass the original pixel memory into the scene. Reading `Pixels.Span`, pinning or copying pixels requests a host image. To keep a native picture longer, call `GpuPlaybackDecoderFactory.Retain` before the borrow ends and dispose the owned reference after use. This retains the GPU pixels only. Copy `preview.Alpha` separately if you also need the mask.

```csharp
if (worker.RequestBorrowed(frame, generation) is { } preview)
{
    var layer = new VideoLayer(preview.Pixels, preview.Width, preview.Height,
        0, 0, preview.Width, preview.Height, Alpha: preview.Alpha) { Format = preview.Format };
    using var image = GpuPlaybackDecoderFactory.Retain(layer);
    // A null image means the packed CPU result is available through layer.Pixels.
    // For a Vulkan image, pass layer to VideoCompositor for same-device composition.
    // Other native images can be placed with new GpuVideoLayer(image, layer).
}
```

The worker uses the same three lookup tables as the CPU converter. Alpha remains a separate copied plane. The native path requires a matching, still-retained playback image. It does not suppress compatibility copies made when the decoder evicts its own history.

| Input | Borrowed NV12 result | Requirements |
| --- | --- | --- |
| IOSurface | IOSurface | Metal and an updated `hkvt` bridge |
| DXGI P010 | DXGI texture | D3D11 compute and plane views on the input device |
| VA-API DMA-BUF | DMA-BUF | Vulkan DRM modifier import on the selected render node and a compatible VA writer |
| Vulkan P010 buffer | Vulkan buffer | Same device and synchronized queue as the source |
| Packed P010 | Vulkan buffer | One upload when Vulkan is available |

Vulkan writes tightly packed rows even for widths such as 854. Repeated placements of one preview reuse its GPU picture. The final Avalonia canvas, CPU filters and incompatible consumers may still need host pixels.

A native surface failure records `NativeFallbackReason` and retries with packed input. A failed Vulkan conversion records `GpuFallbackReason` and uses CPU for that frame and future packed requests. Inspect `IsUsingGpu` after a result arrives. Set `preferGpu: false` to use CPU only. Set `allowVulkan: false` with `preferGpu: true` to allow Metal or D3D11 without loading Vulkan. The synchronous converter always uses CPU.

## Local verification

Run `dotnet run --project validation/hlg-sdr` for the original Studio mapping, malformed inputs, cancellation, alpha ownership, replacement, reset and disposal. The following switches require the specified path.

- `dotnet run --project validation/hlg-sdr -p:HaishinKitEnableVulkan=true -- --expect-vulkan` checks both packed and retained P010, non-word-aligned rows, repeated scene placements, and GPU output surviving worker disposal.
- `dotnet run --project validation/hlg-sdr -p:HaishinKitEnableVulkan=true -- --expect-native` requires the platform surface path above. Place the native bridge alongside the validation executable where required.
- `--expect-fallback` checks exact CPU output when the Vulkan driver or SDK support is absent.
