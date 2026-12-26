namespace HaishinKit.Mixer.Screens;

/// <summary>Portable text properties. Font size is in pixels and color is 0xAARRGGBB.</summary>
public readonly record struct ScreenText(string Value, double FontSize = 32, uint Color = 0xFFFFFFFF);

/// <summary>Text rasterized once on the caller's thread, then sampled like a still image.</summary>
/// <remarks>Create a new object when the text or layout changes. The renderer is never retained
/// or invoked on the mixer's thread. HaishinKit.ScreenObjects.All provides a default renderer.</remarks>
public sealed class TextScreenObject : ImageScreenObject
{
    public new const string TypeIdentifier = "text";
    public string Value { get; }
    public double FontSize { get; }
    public uint Color { get; }

    public TextScreenObject(ScreenText text, Func<ScreenText, ScreenFrame> render) : base(RenderOnce(text, render))
    {
        Value = text.Value;
        FontSize = text.FontSize;
        Color = text.Color;
    }

    static ScreenFrame RenderOnce(ScreenText text, Func<ScreenText, ScreenFrame> render)
    {
        ArgumentNullException.ThrowIfNull(render);
        ArgumentNullException.ThrowIfNull(text.Value);
        if (!(text.FontSize > 0 && double.IsFinite(text.FontSize)))
            throw new ArgumentOutOfRangeException(nameof(text), "Font size must be finite and positive.");
        return render(text);
    }
}
