# 🔊 macOS audio devices

Runtime: macOS 27.2+. Building this backend requires Xcode 27.2+ with macOS SDK 27; runtime availability guards do not make older SDK headers compatible.

The macOS device backend enumerates CoreAudio microphone and speaker endpoints, preferring
the current system default within each kind. Selecting a device affects only the app's stream;
the backend does not change system default devices, volume or mute settings.

Offer `MediaDevices.GetDefaultSpeaker(devices)` alongside the individual speakers.
Every time playback starts with this choice, the SDK queries CoreAudio's default
output UID and matches it to a fresh speaker list. An unavailable, blank or
unlisted UID faults `MediaDeviceSession.Completion` with an `IOException` before
any output opens. The SDK never substitutes the first listed speaker.
Choosing an individual speaker bypasses the default lookup.

Rebuild `libhkmacaudio.dylib` for the `hk_mac_audio_default_output` export.
Older bridges still support enumeration and explicit selections. With an older
bridge, default playback fails with an `IOException` containing the missing
entry point error. See [discovery diagnostics](media-device-diagnostics.md#provider-behavior)
for how to present the available choices.

Microphone capture uses AVFoundation and converts the selected endpoint to owned, interleaved
48 kHz stereo PCM16 blocks of 960 frames. Mono is duplicated to both channels; multichannel
inputs use their first two channels. Playback uses an AVAudioEngine source node with the
same PCM format and a bounded 100 ms queue. The speaker accepts variable-length blocks
and submits at most 960 frames per native write. A stalled capture consumer drops stale samples;
playback applies backpressure. Cancellation interrupts waiting transfers and closes the native
session before managed callback delegates can be released. Device removal or engine configuration
changes end the attempt, allowing the existing sample to report the failure and select again.

Rebuild `libhkmacaudio.dylib` for the timed `hk_mac_audio_write` entry point.
The [speaker write deadline](audio-monitor-microphones.md#device-failures)
restarts as the output callback consumes frames. Older bridges retain
untimed playback for explicitly selected speakers.

## 🔧 Build and test

From the repository root, with .NET 10 and Xcode's Swift compiler available:

```sh
dotnet build validation/macos-audio-io -c Release -p:TargetFrameworks=net10.0
out=validation/macos-audio-io/bin/Release/net10.0
bash Mixer/Devices/MacOS/audio/build.sh "$out/libhkmacaudio.dylib"
bash validation/macos-audio-io/native-tests.sh
dotnet "$out/MacOSAudioValidation.dll"
dotnet "$out/MacOSAudioValidation.dll" --silent-output
```

The first C# check enumerates endpoints, verifies the current default UID when
speakers are present and checks cancellation before opening.
The silent output check plays 960-frame blocks on a selected speaker, cancels playback
and opens the default output with 1920-frame blocks. Neither check changes system volume
or mute state. To play a one-second quiet stereo test signal, pass `--tone-output`
(left 440 Hz, right 880 Hz).

An optional input check requires microphone permission to have already been granted; it never
requests permission itself:

```sh
dotnet "$out/MacOSAudioValidation.dll" --microphone
```

That check captures for three seconds twice, reports sample count/RMS, verifies owned buffers,
and discards all PCM without writing a recording. It runs capture on a worker while pumping the
main CFRunLoop, corresponding to the desktop app's GUI/worker arrangement.

For a fresh application identity, provide `NSMicrophoneUsageDescription` in the app's Info.plist.
The backend requests access when the user first selects a microphone and cancels the wait if
that selection is stopped. A denied/restricted permission is reported without repeatedly requesting.
Run the desktop app from its macOS bundle so the OS can associate permission with a stable identity.

## 🧪 Validation boundary

Development on 2026-12-14, macOS 27.2 ARM64 / Xcode 27.2 / .NET SDK 10.0.405, based on `93aeba4`:

- Native and portable C# builds passed.
- Synthetic 44.1 kHz mono resampling, stereo channel order, bounded capture retention and
  blocked output cancellation passed.
- CoreAudio enumeration and silent physical output cancellation/reopen passed.
- Built-in microphone capture, cancellation, reopen and independent managed buffers passed
  under existing authorization. Quiet/zero source PCM is not evidence of audible microphone signal.

Initial AVAudioEngine input-only attempts did not deliver usable samples; capture was replaced
with AVCaptureAudioDataOutput before the passing input checks. Hardware unplug behavior,
Bluetooth input switching, new-identity permission interaction and audible playback capture
require separate desktop validation. Intel Macs and Windows/Linux runtime regression tests
were not performed by this backend check.
