namespace HaishinKit.Mixer.Devices;

internal static class LinuxAudioDevices
{
    // A PipeWire source does not imply that a sink is available, or vice versa.
    // Preserve individual device IDs and avoid probing Pulse when both directions exist.
    internal static IEnumerable<MediaDevice> Select(IReadOnlyList<MediaDevice> pipeWire,
        Func<MediaDeviceKind[], IReadOnlyList<MediaDevice>> listPulse)
    {
        bool hasMic = false, hasSpeaker = false;
        foreach (var device in pipeWire)
        {
            hasMic |= device.Kind == MediaDeviceKind.Microphone;
            hasSpeaker |= device.Kind == MediaDeviceKind.Speaker;
            yield return device with { Id = "pw:" + device.Id };
        }
        if (hasMic && hasSpeaker) yield break;
        MediaDeviceKind[] missing = hasMic ? [MediaDeviceKind.Speaker] : hasSpeaker
            ? [MediaDeviceKind.Microphone] : [MediaDeviceKind.Microphone, MediaDeviceKind.Speaker];
        foreach (var device in listPulse(missing))
            if (device.Kind == MediaDeviceKind.Microphone ? !hasMic : !hasSpeaker)
                yield return device with { Id = "pulse:" + device.Id };
    }
}
