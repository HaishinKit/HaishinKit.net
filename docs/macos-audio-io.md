# 🔊 macOS audio devices

Runtime: macOS 27.2+. Building this backend requires Xcode 27.2+ with macOS SDK 27; runtime availability guards do not make older SDK headers compatible.

The macOS device backend enumerates CoreAudio microphone and speaker endpoints, preferring
the current system default within each kind. Selecting a device affects only the app's stream;
the backend does not change system default devices, volume or mute settings.

Microphone capture uses AVFoundation and converts the selected endpoint to owned, interleaved
48 kHz stereo PCM16 blocks of 960 frames. Mono is duplicated to both channels; multichannel
inputs use their first two channels. Playback uses an AVAudioEngine source node with the
same PCM format and a bounded 100 ms queue. A stalled capture consumer drops stale samples;
playback applies backpressure. Cancellation interrupts waiting transfers and closes the native
session before managed callback delegates can be released. Device removal or engine configuration
changes end the attempt, allowing the existing sample to report the failure and select again.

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

The first C# check only enumerates endpoints, validates IDs and checks cancellation before opening.
The silent output check opens, renders zeros, cancels and reopens the default output. Neither
changes system volume or mute state. A one-second quiet stereo test signal can be explicitly
requested with `--tone-output` (left 440 Hz, right 880 Hz); it is not run by the default check.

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
