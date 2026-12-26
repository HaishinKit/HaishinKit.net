using System.Globalization;
using HaishinKit.Mixer.Video;

namespace HaishinKit.Mixer.Screens;

/// <summary>Generates a 720p moving color-bar pattern and independent 48 kHz stereo test tones.</summary>
/// <remarks>Use <see cref="CreateScreenObject"/> to place the signal on a screen or register
/// <see cref="VideoSource"/> and <see cref="AudioSource"/> independently with a mixer.
/// The caller supplies both timelines. This source opens no devices and starts no timers.</remarks>
public class TestSignalScreenObject
{
    /// <summary>Type identifier used by portable scene snapshots.</summary>
    public const string TypeIdentifier = "testSignal";
    public const int Width = 1280;
    public const int Height = 720;
    public const int FrameRate = 30;
    public const int SampleRate = 48000;
    public const int LeftFrequency = 440;
    public const int RightFrequency = 880;

    private const int LumaSize = Width * Height;
    private const int MarkerWidth = 24;
    private const int GlyphScale = 4;
    private static readonly byte[] Background = CreateBackground();
    private readonly byte[] pixels = new byte[Background.Length];
    private readonly ScreenFrame frame;
    private Int128 lastIndex = -1;
    private readonly int outputFrameRate;
    private readonly int patternFrameRate;
    private readonly int audioSampleRate;
    private readonly string? labelPrefix;

    public ScreenVideoSource VideoSource { get; }
    public ScreenAudioSource AudioSource { get; }

    /// <param name="outputFrameRate">Frame rate of the mixer timeline supplied to the video source.</param>
    /// <param name="patternFrameRate">Animation frame rate, clamped to 1–240 as in Kotlin.</param>
    /// <param name="audioSampleRate">Sample rate of the mixer timeline supplied to the audio source.</param>
    public TestSignalScreenObject(int outputFrameRate = FrameRate, int patternFrameRate = FrameRate, int audioSampleRate = SampleRate)
        : this(outputFrameRate, patternFrameRate, audioSampleRate, drawFrameLabel: true) { }

    /// <summary>Creates a test source that optionally leaves the caption to the caller.</summary>
    public TestSignalScreenObject(int outputFrameRate, int patternFrameRate, int audioSampleRate, bool drawFrameLabel)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(outputFrameRate);
        ArgumentOutOfRangeException.ThrowIfLessThan(audioSampleRate, 8000);
        this.outputFrameRate = outputFrameRate;
        this.patternFrameRate = Math.Clamp(patternFrameRate, 1, 240);
        this.audioSampleRate = audioSampleRate;
        if (drawFrameLabel)
            labelPrefix = string.Create(CultureInfo.InvariantCulture, $"HaishinKit • 1280 × 720 • {this.patternFrameRate} fps • #");
        frame = new ScreenFrame(pixels, Width, Height) { Format = VideoLayerFormat.Nv12SrgbBt601 };
        VideoSource = GetVideo;
        AudioSource = (firstSample, count) => GetAudio(firstSample, count);
    }

    /// <summary>Creates a scene layer with color bars and stereo test tones.</summary>
    /// <remarks>Set <see cref="ScreenObject.AudioMuted"/> on the returned object for video-only use.
    /// Placements of the same signal share its video buffer and must use the same rendering thread.</remarks>
    public ScreenObject CreateScreenObject(Guid id, string name, ScreenPlacement placement, int zIndex = 0) =>
        new(id, name, placement, Video: VideoSource, Audio: AudioSource, ZIndex: zIndex);

    /// <summary>Renders the supplied frame index on the configured pattern timeline.</summary>
    /// <remarks>Use from a single video worker. The next distinct index overwrites the returned buffer.</remarks>
    public ScreenFrame GetVideo(long frameIndex)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(frameIndex);
        Int128 patternIndex = (Int128)frameIndex * patternFrameRate / outputFrameRate;
        if (patternIndex == lastIndex)
            return frame;

        Background.CopyTo(pixels, 0);
        int x = (int)(patternIndex % (Width - MarkerWidth) * 9 % (Width - MarkerWidth));
        FillWhite(x, 150, MarkerWidth, 560);
        if (labelPrefix != null)
            DrawLabel(labelPrefix, patternIndex);
        lastIndex = patternIndex;
        return frame;
    }

    /// <summary>Returns PCM16 with a 440 Hz left tone and 880 Hz right tone at 20% peak amplitude.</summary>
    public ScreenAudioFrame GetAudio(long firstSample, int samplesPerChannel)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(firstSample);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(samplesPerChannel);
        var samples = new short[checked(samplesPerChannel * 2)];
        WriteAudio(firstSample, samples);
        return new ScreenAudioFrame(samples, 2);
    }

    /// <summary>Writes the reference tones to a caller-owned interleaved stereo PCM16 buffer.</summary>
    public void WriteAudio(long firstSample, Span<short> samples)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(firstSample);
        if (samples.Length % 2 != 0)
            throw new ArgumentException("A whole number of stereo frames is required.", nameof(samples));
        int samplesPerChannel = samples.Length / 2;
        int offset = (int)(firstSample % audioSampleRate);
        for (int i = 0; i < samplesPerChannel; i++)
        {
            double phase = (offset + (long)i) % audioSampleRate * (2 * Math.PI / audioSampleRate);
            samples[2 * i] = (short)(Math.Sin(phase * LeftFrequency) * 0.2 * short.MaxValue);
            samples[2 * i + 1] = (short)(Math.Sin(phase * RightFrequency) * 0.2 * short.MaxValue);
        }
    }

    private void FillWhite(int left, int top, int width, int height)
    {
        for (int y = top; y < top + height; y++)
            pixels.AsSpan(y * Width + left, width).Fill(235);

        int alignedLeft = (left + 1) & ~1;
        int alignedRight = (left + width) & ~1;
        for (int y = top / 2; y < (top + height) / 2; y++)
        {
            int row = LumaSize + y * Width;
            pixels.AsSpan(row + alignedLeft, alignedRight - alignedLeft).Fill(128);
            if ((left & 1) != 0)
            {
                // An odd edge covers half of a chroma sample.
                BlendPair(row + alignedLeft - 2);
                BlendPair(row + alignedRight);
            }
        }

        void BlendPair(int i)
        {
            pixels[i] = (byte)((pixels[i] + 128) / 2);
            pixels[i + 1] = (byte)((pixels[i + 1] + 128) / 2);
        }
    }

    private void DrawLabel(string prefix, Int128 index)
    {
        // The frame rate has at most three digits and long.MaxValue * 240 has 22.
        Span<char> buffer = stackalloc char[64];
        prefix.CopyTo(buffer);
        if (!index.TryFormat(buffer[prefix.Length..], out int digits, provider: CultureInfo.InvariantCulture))
            throw new InvalidOperationException("Test signal label exceeds the buffer size.");
        var label = buffer[..(prefix.Length + digits)];
        int left = 30;
        int scale = left + label.Length * (5 * GlyphScale + 2) <= Width ? GlyphScale : 2;
        foreach (char character in label)
        {
            if (Glyphs.TryGetValue(character, out byte[]? rows))
            {
                for (int y = 0; y < rows.Length; y++)
                {
                    for (int x = 0; x < 5; x++)
                    {
                        if ((rows[y] & (16 >> x)) != 0)
                            FillWhite(left + x * scale, 56 - (7 - y) * scale, scale, scale);
                    }
                }
            }
            left += 5 * scale + 2;
        }
    }

    // Five-by-seven bitmap glyphs avoid a UI or font dependency in the SDK.
    private static readonly Dictionary<char, byte[]> Glyphs = new()
    {
        ['H'] = [17,17,17,31,17,17,17],
        ['K'] = [17,18,20,24,20,18,17],
        ['a'] = [0,0,14,1,15,17,15],
        ['i'] = [4,0,12,4,4,4,14],
        ['s'] = [0,0,15,16,14,1,30],
        ['h'] = [16,16,22,25,17,17,17],
        ['n'] = [0,0,22,25,17,17,17],
        ['t'] = [8,8,30,8,8,9,6],
        ['f'] = [6,9,8,28,8,8,8],
        ['p'] = [0,0,30,17,30,16,16],
        ['•'] = [0,0,0,4,0,0,0],
        ['×'] = [0,17,10,4,10,17,0],
        ['#'] = [10,10,31,10,31,10,10],
        ['0'] = [14,17,19,21,25,17,14],
        ['1'] = [4,12,4,4,4,4,14],
        ['2'] = [14,17,1,2,4,8,31],
        ['3'] = [30,1,1,14,1,1,30],
        ['4'] = [2,6,10,18,31,2,2],
        ['5'] = [31,16,16,30,1,1,30],
        ['6'] = [14,16,16,30,17,17,14],
        ['7'] = [31,1,2,4,8,8,8],
        ['8'] = [14,17,17,14,17,17,14],
        ['9'] = [14,17,17,15,1,1,14]
    };

    private static byte[] CreateBackground()
    {
        var bgra = new byte[LumaSize * 4];
        ReadOnlySpan<uint> colors = [0xFFFFFF, 0xFFFF00, 0x00FFFF, 0x00FF00, 0xFF00FF, 0xFF0000, 0x0000FF, 0x000000];
        for (int y = 0; y < Height; y++)
        {
            for (int x = 0; x < Width; x++)
            {
                uint color = colors[x / (Width / 8)];
                int offset = (y * Width + x) * 4;
                int scale = y < 140 ? 255 - 217 : 255;
                bgra[offset] = (byte)((int)(color & 255) * scale / 255);
                bgra[offset + 1] = (byte)((int)((color >> 8) & 255) * scale / 255);
                bgra[offset + 2] = (byte)((int)(color >> 16) * scale / 255);
            }
        }
        var nv12 = new byte[LumaSize * 3 / 2];
        ScreenFrame.CopyOpaqueBgra32ToNv12(bgra, Width, Height, Width * 4, nv12);
        return nv12;
    }
}
