namespace HaishinKit.Mixer.Screens;

/// <summary>Captures immutable video frames asynchronously. Dispose starts shutdown.</summary>
public interface IScreenRenderer : IDisposable, IAsyncDisposable
{
    ScreenFrame? Latest { get; }
    string Status { get; }
    /// <summary>Completes after the worker and any native views have stopped.</summary>
    Task Completion { get; }
}
