namespace HaishinKit.Playback;

/// <summary>Decodes AAC-LC or MPEG-TS AAC/Opus into a file layer's 48 kHz stereo buffer.</summary>
/// <remarks>Own this decoder on one processing thread and recreate it after a loop or seek. Unsupported input invokes the callback once and disables further input.</remarks>
public sealed class FileMediaAudioDecoder : IDisposable
{
    readonly FileMediaAudioBuffer output;
    readonly Action onUnavailable;
    readonly MpegTsAudioPlayback transport;

    public FileMediaAudioDecoder(FileMediaAudioBuffer output, Action onUnavailable)
    {
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(onUnavailable);
        this.output = output;
        this.onUnavailable = onUnavailable;
        transport = new(output);
    }

    IAacPlayback? aac;
    bool unavailable;

    /// <summary>Decodes an AAC-LC packet with its AudioSpecificConfig and source timestamp.</summary>
    public void Aac(ReadOnlySpan<byte> config, ReadOnlySpan<byte> packet, TimeSpan pts)
    {
        if (unavailable) return;
        try
        {
            if (config.Length < 2 || (config[0] >> 3) != 2) throw new NotSupportedException();
            aac ??= IAacPlayback.Create(output);
            aac.Configure(config);
            aac.DecodeAac(packet, pts);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { unavailable = true; onUnavailable(); }
    }

    /// <summary>Decodes a PES payload of ADTS AAC (0x0f) or MPEG-TS Opus (0x06).</summary>
    /// <remarks>Supply complete Opus access units. A PTS anchors the first unit.
    /// Pass null to continue the clock. Recreate the decoder after a discontinuity.</remarks>
    public void Transport(byte type, ReadOnlySpan<byte> data, TimeSpan? pts) =>
        Transport(type, data, pts, discontinuity: false);

    internal void Transport(byte type, ReadOnlySpan<byte> data, TimeSpan? pts, bool discontinuity)
    {
        if (unavailable) return;
        try { transport.Push(type, data, pts, discontinuity); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { unavailable = true; onUnavailable(); }
    }

    internal void ResetTransport() => transport.Reset();

    internal void FinishTransport()
    {
        if (unavailable) return;
        try { transport.Finish(); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { unavailable = true; onUnavailable(); }
    }

    public void Dispose()
    {
        unavailable = true;
        using var previous = aac;
        aac = null;
        transport.Dispose();
    }
}
