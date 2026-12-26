namespace HaishinKit.Mixer.Screens;

/// <summary>A live browser layer. HaishinKit.ScreenObjects.All supplies the platform Open factory.</summary>
public sealed class WebViewScreenObject(IScreenRenderer renderer) : RenderedScreenObject(renderer);
