using HaishinKit.Mixer.Audio;

namespace HaishinKit.Mixer;

/// <summary>An independent SDR source on the same timeline and cadence as the main video.</summary>
public sealed record VideoInputEncoding(byte TrackId, int Width, int Height, int Bitrate);

/// <summary>An independent stereo bus at the mixer sample rate.</summary>
public sealed record AudioMixTrack(byte TrackId, int Bitrate, string? Language = null);

/// <summary>Optional additional inputs. Buffers are borrowed only for the synchronous callback.</summary>
public interface IMediaTrackOutput : IFormattedMediaMixerOutput
{
    bool AcceptsVideoTrack(byte trackId);
    bool AcceptsAudioTrack(byte trackId);
    void OnVideoTrack(byte trackId, TimeSpan presentationTime, ReadOnlySpan<byte> nv12, int width, int height);
    void OnAudioTrack(byte trackId, TimeSpan presentationTime, ReadOnlySpan<short> samples, MixerAudioFormat format);
}

/// <summary>Controls local encoder errors after negotiation. A transport error always stops the publication.</summary>
public enum AdditionalTrackFailurePolicy { StopPublication, DisableFailedTrack }
