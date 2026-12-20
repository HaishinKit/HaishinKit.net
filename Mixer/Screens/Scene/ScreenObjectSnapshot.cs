using System.Text.Json;
using System.Text.Json.Serialization;

namespace HaishinKit.Mixer.Screens.Scene;

/// <summary>Width and height of a scene object in composition pixels.</summary>
public readonly record struct SceneSize(
    [property: JsonPropertyName("width")] int Width,
    [property: JsonPropertyName("height")] int Height);

/// <summary>Space around a scene object in composition pixels.</summary>
public readonly record struct SceneInsets(
    [property: JsonPropertyName("top")] int Top,
    [property: JsonPropertyName("left")] int Left,
    [property: JsonPropertyName("bottom")] int Bottom,
    [property: JsonPropertyName("right")] int Right);

/// <summary>Renderer-independent hierarchy used by the shared HaishinKit scene format.</summary>
public sealed record ScreenObjectSnapshot(
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("size")] SceneSize Size,
    [property: JsonPropertyName("isVisible")] bool IsVisible,
    [property: JsonPropertyName("layoutMargin")] SceneInsets LayoutMargin,
    [property: JsonPropertyName("horizontalAlignment")] int HorizontalAlignment,
    [property: JsonPropertyName("verticalAlignment")] int VerticalAlignment,
    [property: JsonPropertyName("elements")] IReadOnlyDictionary<string, string> Elements,
    [property: JsonPropertyName("children")] IReadOnlyList<ScreenObjectSnapshot> Children,
    [property: JsonPropertyName("cornerRadius"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault),
        JsonConverter(typeof(SceneCornerRadiusConverter))]
    double CornerRadius = 0);

internal sealed class SceneCornerRadiusConverter : JsonConverter<double>
{
    public override double Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        reader.TokenType == JsonTokenType.Null ? 0 : reader.GetDouble();

    public override void Write(Utf8JsonWriter writer, double value, JsonSerializerOptions options) =>
        writer.WriteNumberValue(value);
}
