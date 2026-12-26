# Bounded PCM monitoring and multiple microphone inputs

The SDK now owns the audio primitives previously maintained by Studio:

- `PcmInputBuffer` stores the latest 100 ms of 48 kHz stereo PCM16 in a
  thread-safe ring. Append copies input and overwrites the oldest frames on
  overflow. Reads leave queued samples in place and zero-fill any shortfall.
  Mute transitions discard queued PCM.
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

The built-in speaker reuses a monitor block only after it requests the next
one. A custom renderer can keep the arrays it receives. The monitor can
reuse a dropped block that was never delivered.

Device-backed `MicrophoneInputTrack`, `AttachMicrophone` and
`AttachMicrophoneAtSampleRate` with the default session factory copy PCM
into the FIFO, ring or rate converter before the next capture transfer.
CoreAudio and PipeWire reuse a 20 ms array per worker. Media Foundation
and PulseAudio deliver only the valid samples from variable-size blocks.
Each worker retains up to 16 KiB of transfer storage. Larger transfers
use temporary storage. A PulseAudio hole contributes silence. Public
`MediaDeviceSession.Microphone` and `PipeWireAudio.Read` callbacks can keep each
block. Custom session factories retain their usual ownership rules.

For microphones attached through `ManagedMediaMixer`, serialize render calls
on the owner thread. Each microphone reuses its own mix input buffer for up
to 2048 stereo frames. Larger reads use temporary storage.

`MediaDeviceSession.Speaker(next)` accepts nonempty arrays of interleaved
48 kHz stereo PCM16, including blocks longer than 1024 frames. For example,
40 ms of audio contains 1920 frames (3840 samples). The built-in renderers
write each block in order, splitting it to fit the device. Keep the array
unchanged until the next request or session completion. During playback,
a null, empty or odd-length block faults `Completion` with an `ArgumentException`.

Stopping or switching speakers can discard unwritten PCM. CoreAudio and
PipeWire check the session directly before requesting more PCM and before
each native write, even if the provider's cancellation callback is still
pending. A write already in progress can finish during shutdown. If the
session is already stopping, exiting the playback loop leaves the pending
provider notification on the session's cancellation path.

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

## Device failures

After the device and PCM format are ready, the built-in
`MediaDeviceSession.Microphone` backends wait up to 10 seconds for the first
nonempty PCM block. Each time the receiver returns, the next block has
5 seconds to arrive. A missed deadline faults `Completion` with a
`TimeoutException`. Silent PCM counts as input. Permission prompts, setup
and time spent in the receiver are outside these deadlines.
Native shutdown and cleanup can take additional time. On Windows,
Media Foundation gets 250 ms to return from a pending read before the
SDK requests source shutdown.

Save `Completion` before switching devices to observe the previous worker.
A requested stop alone completes normally. If a PipeWire microphone receiver
throws an `IOException` during that stop, the saved `Completion` faults with
the original exception. `PipeWireAudio.Read` propagates it directly.

Host-provided renderers own their timeout policy.
`ManagedMediaMixer.AttachMicrophone` also has a separate 8-second startup
wait for usable audio, which can expire first.

`MicrophoneInputTrack.LastError` exposes the capture exception even before
the audio worker next calls `Read`. When a read fails, it returns false, sets
`Failed` and retains the error while releasing the session. Silence, muting
and an empty input buffer are normal. To retry on the owning audio worker,
set `Failed = false` and call `Read` again. The retry clears the previous
error. A caller-fed buffer does not start a capture worker.

If a cancellation callback fails during a failed read, `LastError` retains
the read error. An explicit `Stop` discards buffered PCM before reporting
callback failures through `AggregateException`. The mixer finishes stopping
all affected tracks. If removing tracks fails during `Mix`, the mixer keeps
only the previous tracks still requested. Retry `Mix` to start new inputs.

`AudioMonitorOutput.LastError` reports the selected speaker's exception.
Switching, stopping or disposing the monitor clears it. Save `Completion`
before a switch if you need to observe the previous renderer. If a cancellation
callback fails, `SetAsync` clears the queue and leaves monitoring disabled.
Call `SetAsync` again to start the replacement. On macOS,
an unavailable audio bridge produces an `IOException` with the loader
error in `InnerException` for both default and selected outputs. Avoid
logging device identifiers or raw exception messages in shared reports.

WASAPI checks the audio client while the PCM provider waits for input.
PulseAudio keeps servicing its event loop during the same wait. Both use a
separate worker to request one block at a time. A blocking provider must
honor its cancellation token so a disconnect or an explicit stop can release
the session. A pause in the supply of PCM alone does not signal a disconnect.

Once a block is available, a three-second stall while waiting for buffer
space faults the saved `Completion` with an `IOException` containing a
`TimeoutException`. The monitor exposes the same error through `LastError`.
Partial writes or consumption from the native output queue restart the
deadline. Readiness events alone do not. Rebuild [libhkaudio](linux-media.md#camera-and-audio-input)
for PipeWire and [libhkmacaudio](macos-audio-io.md) for CoreAudio.
Older bridges keep using their original transfers without a write timeout.

If a pending provider fails during a requested stop, its non-cancellation
exception reaches the saved `Completion`, including on PipeWire. On WASAPI
and PulseAudio this also covers cancellation callbacks left registered
after a block was delivered. On CoreAudio and PipeWire, a callback that
fails when the session requests a stop faults `SwitchAsync` or `DisposeAsync`
with an `AggregateException`.

When a speaker disconnect interrupts the provider, the device failure takes
precedence over cancellation callback errors. On CoreAudio and PipeWire,
a disconnect also takes precedence over an `IOException` or
`OperationCanceledException` from a pending provider. A failed native write
retains its own transfer error. Both backends wait for the callbacks after
closing the native stream. A stop requested during that wait leaves the
disconnect or transfer `IOException` on the saved `Completion`. An active
monitor exposes the same exception through `LastError`.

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
dotnet run --project validation/audio-monitor-microphones -c Release
dotnet run --project validation/managed-inputs -c Release
dotnet run --project validation/windows-speakers -c Release
```

Tests cover independent bus selection, sparse attached tracks, synchronized
delivery, FIFO copying/bounds/mute, final-only saturation, primary exclusion,
microphone-only mute, bounded monitor queues, old-block dropping, serialized
renderer switching, cancellation, teardown, exception identity, microphone
deadlines and retry. Simulated microphone transfers check retained arrays,
ring wraparound, cancellation during a read and allocations after warm-up.
The managed input checks cover 48 kHz capture with 48 kHz and 44.1 kHz mixer output.
Simulated CoreAudio and PipeWire writes cover delayed
cancellation, partial blocks, legacy bridges, repeated disconnect signals,
provider and transfer failures, throwing cancellation callbacks and concurrent stops.

On macOS, run the variable-size capture tests with process-local stubs.
These check PCM lengths, oversized blocks, array ownership, cleanup and
allocations after warm-up. The Media Foundation fixture exercises direct
and resampled capture. The PulseAudio fixture also covers holes.

```sh
stub=$(mktemp -d)
cc -std=c11 -dynamiclib -pthread validation/linux-audio/pulse-stub.c -o "$stub/pulse.dylib"
dotnet run --project validation/linux-audio -c Release -- --pulse-stub "$stub/pulse.dylib"
cc -std=c11 -dynamiclib validation/windows-camera/microphone-stub.c -o "$stub/mic.dylib"
dotnet run --project validation/windows-camera -c Release -- --microphone-stub "$stub/mic.dylib"
```

The `windows-speakers` project uses a simulated WASAPI client to
check ordered partial writes of 1024, 1025 and 1920 stereo frames, mid-block
cancellation, invalid PCM, stalled writes despite readiness events and
device removal while waiting for input. On
Windows it also checks endpoint enumeration and rejection of a stale ID.
Add `-- --play-silence` to exercise 40 ms blocks on the default speaker and
each active Windows output. Live device removal requires a separate check.
