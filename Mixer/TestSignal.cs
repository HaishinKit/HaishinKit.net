using HaishinKit.Mixer.Screens;

namespace HaishinKit.Mixer;

/// <summary>Compatibility entry point for the original mixer test signal.</summary>
/// <remarks>Use <see cref="TestSignalScreenObject"/> for new screen layers.</remarks>
public sealed class TestSignal : TestSignalScreenObject
{
    public TestSignal(int outputFrameRate = FrameRate, int patternFrameRate = FrameRate, int audioSampleRate = SampleRate)
        : base(outputFrameRate, patternFrameRate, audioSampleRate) { }

    public TestSignal(int outputFrameRate, int patternFrameRate, int audioSampleRate, bool drawFrameLabel)
        : base(outputFrameRate, patternFrameRate, audioSampleRate, drawFrameLabel) { }
}
