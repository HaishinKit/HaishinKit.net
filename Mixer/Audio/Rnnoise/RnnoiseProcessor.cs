using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace HaishinKit.Mixer.Audio;

/// <summary>
/// In-place 48 kHz PCM16 microphone processing. Both paths delay audio by 30 ms.
/// Use one instance per continuous input and serialize processing and disposal.
/// </summary>
public sealed class RnnoiseProcessor : IDisposable
{
    public const int SampleRate = 48000;
    private const int FrameSize = 480;
    public const int DelaySamplesPerChannel = 3 * FrameSize;
    private readonly State[] states;
    private readonly float[][] input;
    private readonly float[][] output;
    private readonly short[] dry;
    private int framePosition;
    private int dryPosition;
    private bool disposed;

    public RnnoiseProcessor(int sampleRate, int channels)
    {
        if (sampleRate != SampleRate)
            throw new ArgumentOutOfRangeException(nameof(sampleRate), "RNNoise requires 48 kHz.");
        if (channels is not (1 or 2))
            throw new ArgumentOutOfRangeException(nameof(channels), "RNNoise requires mono or stereo.");
        if (Native.GetFrameSize() != FrameSize)
            throw new InvalidOperationException("Unexpected RNNoise frame size.");

        states = new State[channels];
        input = new float[channels][];
        output = new float[channels][];
        dry = new short[DelaySamplesPerChannel * channels];
        try
        {
            for (int channel = 0; channel < channels; channel++)
            {
                input[channel] = new float[FrameSize];
                output[channel] = new float[FrameSize];
                State state = Native.Create(IntPtr.Zero);
                states[channel] = state;
                if (state.IsInvalid)
                    throw new InvalidOperationException("Unable to create RNNoise state.");
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    /// <summary>Processes complete interleaved PCM frames and keeps the filter warm during bypass.</summary>
    public void Process(Span<short> samples, bool bypass)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        int channels = states.Length;
        if (samples.Length % channels != 0)
            throw new ArgumentException("Incomplete interleaved PCM frame.", nameof(samples));

        for (int offset = 0; offset < samples.Length; offset += channels)
        {
            for (int channel = 0; channel < channels; channel++)
            {
                short current = samples[offset + channel];
                input[channel][framePosition] = current;
                samples[offset + channel] = bypass ? dry[dryPosition + channel] :
                    (short)Math.Clamp(MathF.Round(output[channel][framePosition]), short.MinValue, short.MaxValue);
                dry[dryPosition + channel] = current;
            }

            dryPosition += channels;
            if (dryPosition == dry.Length)
                dryPosition = 0;

            // Reading the previous output block adds one frame to RNNoise's two-frame delay.
            if (++framePosition == FrameSize)
            {
                framePosition = 0;
                for (int channel = 0; channel < channels; channel++)
                    Native.Process(states[channel], output[channel], input[channel]);
            }
        }
    }

    public void Dispose()
    {
        disposed = true;
        foreach (State? state in states)
            state?.Dispose();
    }

    private sealed class State() : SafeHandleZeroOrMinusOneIsInvalid(true)
    {
        protected override bool ReleaseHandle()
        {
            Native.Destroy(handle);
            return true;
        }
    }

    private static class Native
    {
        private const string Library = "hkrnnoise";

        [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.SafeDirectories)]
        [DllImport(Library, EntryPoint = "rnnoise_get_frame_size", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int GetFrameSize();

        [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.SafeDirectories)]
        [DllImport(Library, EntryPoint = "rnnoise_create", CallingConvention = CallingConvention.Cdecl)]
        internal static extern State Create(IntPtr model);

        [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.SafeDirectories)]
        [DllImport(Library, EntryPoint = "rnnoise_destroy", CallingConvention = CallingConvention.Cdecl)]
        internal static extern void Destroy(IntPtr state);

        [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.SafeDirectories)]
        [DllImport(Library, EntryPoint = "rnnoise_process_frame", CallingConvention = CallingConvention.Cdecl)]
        internal static extern float Process(State state, [Out] float[] output, [In] float[] input);
    }
}
