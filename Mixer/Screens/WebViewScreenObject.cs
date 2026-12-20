namespace HaishinKit.Mixer.Screens;

/// <summary>A live browser layer. The optional VisualSources assembly supplies the platform Open factory.</summary>
public sealed class WebViewScreenObject(IScreenRenderer renderer) : RenderedScreenObject(renderer);
