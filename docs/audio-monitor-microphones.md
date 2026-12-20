# Bounded PCM monitoring and multiple microphone inputs

The SDK now owns the audio primitives previously maintained by Studio:

- `PcmInputBuffer`: a thread-safe, 100 ms FIFO of 48 kHz stereo PCM16. Append
  copies input, overflow drops oldest samples, underflow zero-fills, and mute
  transitions discard old PCM.
- `MicrophoneInputTrack`: lazy device capture through `MediaDeviceSession`, with
  per-input gain, mute and failure state. Passing a `PcmInputBuffer` creates a
  caller-fed track without opening any device; the track owns/clears that buffer.
- `MultiMicrophoneMixer`: sums primary PCM and additional microphone tracks in a
  wide accumulator, then clamps once. It excludes the currently selected primary
  device to avoid double capture. Removed tracks release their sessions; membership is stored as an owned snapshot
  even when callers reuse/mutate the original array between mix calls. The
  mute flag applies to additional microphones; base PCM can contain unrelated
  receiver audio and is preserved. Callers mute captured primary PCM upstream.
- `AudioMonitorOutput`: copies PCM into a bounded five-block drop-oldest queue,
  serializes speaker switching and exposes asynchronous failures/completion.
  Stop/switch/DisposeAsync cancel and await the prior renderer before clearing
  its queue or releasing it.

Scene rows, gain sliders, selected devices, translated notifications and monitor
choices remain in Studio. These SDK types do not request input/output permissions
until a device session is actually selected/read. A buffered track or custom
monitor renderer can be used without hardware.

```csharp
await using var monitor = new AudioMonitorOutput();
await monitor.SetAsync(selectedSpeaker); // null stops playback
monitor.Push(stereoPcm);                 // copies immediately, never waits for a speaker
if (monitor.LastError is { } error) HandleMonitorFailure(error);

using var mixer = new MultiMicrophoneMixer();
mixer.ReleasePrimary(primaryMicrophone);
mixer.Mix(extraMicrophones, primaryPcm, gain: 100, muted: microphonesMuted);
```

The microphone mixer preserves Studio's 20 ms maximum block (1920 interleaved
samples). Direct monitor Push accepts up to 1024 stereo frames per block (2048 samples).
Registered mixer delivery splits longer stereo blocks into bounded chunks so
monitoring does not interrupt other outputs.
On a worker thread, call `MediaDevices.ListDevices()` and filter on
`MediaDeviceKind.Speaker` to select a specific output. Offer
`MediaDevices.GetDefaultSpeaker(devices)` separately when available.
Windows uses shared-mode WASAPI for both the existing `default` choice and
individual render endpoints. Treat endpoint IDs as opaque. A missing pinned
device fails the session instead of routing audio to another device. Refresh
the list and select an available device to recover. Default selection resolves
when playback starts.

`MediaDeviceSession.Speaker(next, renderer)` and the optional monitor renderer
callback allow a host-owned backend; the callback must honor cancellation.
This also permits testing queue ownership/switching/failure without opening a
real speaker. SDK errors are generic; translated UI messages belong to the host.

## Independent stereo mixes

A timed `MediaMixer` render can send multiple stereo mixes alongside its program.
Set each bus to a nonzero output track ID and register an `IMediaTrackOutput`
that accepts that ID. For a publisher, declare each ID in
`MediaMixerEncoding.AudioMixTracks` with an `AudioMixTrack` bitrate and optional
language code. A legacy output continues to receive the program alone.

```csharp
var media = new MediaMixer(1280, 720);
media.RegisterOutput(trackOutput);
media.SetAudioBus(3, 0, 1); // microphone tracks
media.SetAudioBus(4, 2);    // playback track
media.MixAudio([primary, guest, playback], program, presentationTime, 48_000);
```

In timed `MixAudio`, input numbers are positions in the supplied span.
In `TryMixAttachedAudio`, they are the track numbers from `AttachAudio` or
`AttachAudioAtSampleRate`. Each source is pulled once. Its gain, channel
mapping and mute apply to all mixes. A bus with no available inputs delivers
silence at the program sample rate and timestamp. The mixer mute silences
every bus. Use `RemoveAudioBus` to stop supplying an ID.

Hosts with a separate capture loop can reuse an `AudioBusMixer` with a
fixed frame count. Call `BeginBlock` for each new timestamp, `Add` each source
with its group bits and gain, then `Mix` once per destination with the desired
groups. `Add` copies PCM so the input buffer can be reused immediately. A
source matching multiple selected groups contributes once.

## Validation

```sh
dotnet run --project validation/audio-monitor-microphones/AudioMonitorMicrophonesValidation.csproj
```

Tests cover independent bus selection, sparse attached tracks, synchronized
delivery, FIFO copying/bounds/mute, final-only saturation, primary exclusion,
microphone-only mute, bounded monitor queues, old-block dropping, serialized
renderer switching, cancellation, teardown and asynchronous failures. No real
camera, microphone or speaker is opened by these tests. Windows is cross-built;
actual device playback/capture remains a platform runtime validation step.
