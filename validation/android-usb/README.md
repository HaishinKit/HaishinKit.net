# Android USB input loopback

Use .NET 10. On Linux, make the built SDK OpenH264 bridge available to the dynamic loader. Generate a short fixture with FFmpeg and run from the repository root.

```text
ffmpeg -f lavfi -i testsrc2=size=160x96:rate=30 -t 2 -c:v libx264 -preset ultrafast -tune zerolatency -pix_fmt yuv420p -x264-params aud=1:repeat-headers=1:keyint=15 -f h264 test.h264
dotnet run --project validation/android-usb -- test.h264
```

This uses a temporary loopback port and a simulated ADB transport. It checks USB device filtering, framing, H.264 decoding, stereo PCM delivery, startup timeout, independent audio failure, and stop/cleanup. Physical USB, Android device compatibility, and hardware audio/video synchronization require separate device tests.