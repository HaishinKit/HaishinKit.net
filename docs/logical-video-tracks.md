# Logical video tracks and portable placements

Device identity belongs to a source, routing belongs to a logical track, and layout belongs to a scene object. `DeviceVideoSource` owns its `MediaDevice` / `DeviceId` and a lazily opened camera/screen capture. `VideoTrackRegistry` owns no device handles and does not dispose registered sources. `VideoScreenObject` saves a track number and placement, never a device ID.

```csharp
using var source = new DeviceVideoSource(device);
var mixer = new MediaMixer(1280, 720);
mixer.VideoTracks.AttachVideo(0, source.GetVideo);
var video = new VideoScreenObject(0)
{
    Placement = new ScreenPlacement(64, 40, 640, 360, Fit: true)
};
var screen = new Screen([video.CreateScreenObject(mixer.VideoTracks)]);
// mixer.MixVideo(screen.VideoAt(frameIndex), destination);
```

Several objects/scenes can reference track 0. The registry pulls a source once per track/frame index (including missing frames). Replacing or unbinding the source preserves existing object references and layout; replacement invalidates that track's cached frame. IDs are nonnegative integers, with no fixed track count. Swift's UInt8 tracks require IDs 0–255 when sharing with Swift.

`video.Capture()` produces a `video` snapshot with a `track` element. `VideoScreenObject.Restore(snapshot)` restores explicit top-left placement, visibility, aspect fit and opacity. Use `SceneFile` / `SceneCollection` to persist hierarchies; sibling order supplies stacking order. Hosts resolve relative/centered layouts before calling `Restore`. Studio also preserves its automatic-height option and optional background-track reference.

A registered source remains host-owned. Stop/serialize the consumer before disposing a source: an in-flight lookup may still finish against the previous registration. Frame memory must remain valid while retained by scenes/previews. `DeviceVideoSource` supplies owned capture frames. `VideoInputPool` shares these device sources across duplicate references and joins removed captures before replacement.

Run `dotnet run --project validation/logical-video-tracks/LogicalVideoTracksValidation.csproj -c Release -p:TargetFrameworks=net10.0` for routing, caching, replacement, unbinding, scene-file restoration, placement and large-ID checks. `validation/video-inputs` covers capture lifecycle and cleanup failures. Both use synthetic data and open no physical devices.

## Independent video outputs

A logical input can feed the program and a separate output at the same frame index. Attach a whole `Screen` to keep its layout or a single `ScreenObject` with an independent placement. Configure the corresponding `MediaMixerEncoding.VideoInputs` ID and canvas dimensions on each receiving publication.

```csharp
var cameraOnly = video.CreateScreenObject(mixer.VideoTracks) with
{
    Placement = new ScreenPlacement(0, 0, mixer.Width, mixer.Height, Fit: true)
};
mixer.VideoOutputTracks.AttachObject(3, cameraOnly);
mixer.VideoOutputTracks.AttachScreen(4, alternateScreen);
var encoding = new MediaMixerEncoding
{
    VideoInputs = [new(3, mixer.Width, mixer.Height, 2_500_000),
                   new(4, mixer.Width, mixer.Height, 2_500_000)]
};
```

Timed program deliveries render each attached screen once for all registered `IMediaTrackOutput` subscribers that accept its ID. They share the program timestamp. `TryMixAttachedVideo` uses the supplied frame index. Other timed video calls use consecutive indices from zero or the last explicit index plus one. The independent compositor reads packed SDR NV12 layers on the mixer video thread. An empty or hidden screen outputs black. Passing null to `AttachScreen` stops delivery for that ID. To render without sending, call `mixer.VideoOutputTracks.Render(3, frameIndex, destination)` with a separate canvas-sized buffer.
