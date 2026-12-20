using System.Text.Json;
using System.Text.Json.Serialization;

namespace HaishinKit.Mcp;

/// <summary>A tool registered by the application that owns the composition.</summary>
public sealed record McpTool(string Name, string Description, JsonElement InputSchema,
    Func<JsonElement, CancellationToken, Task<McpToolResult>> Invoke);

public sealed record McpContent(string Type, string? Text = null, string? Data = null, string? MimeType = null);

public sealed record McpToolResult(IReadOnlyList<McpContent> Content, object? StructuredContent = null, bool IsError = false)
{
    public static McpToolResult Error(string message) => new([new("text", Text: message)], IsError: true);
}

/// <summary>JSON-RPC handling for a stateless MCP endpoint. The host owns transport and authorization.</summary>
public sealed class McpToolServer(string name, IReadOnlyList<McpTool> tools)
{
    public const string ProtocolVersion = "2025-11-25";
    private static readonly JsonSerializerOptions WireJson = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };
    private static readonly JsonElement EmptyArguments = JsonSerializer.SerializeToElement(new { });
    private static readonly JsonElement NullId = JsonSerializer.SerializeToElement<object?>(null);

    public static bool SupportsVersion(string? version) =>
        version is ProtocolVersion or "2025-06-18";

    public static JsonElement Error(JsonElement? id, int code, string message) =>
        JsonSerializer.SerializeToElement(new { jsonrpc = "2.0", id = id ?? NullId, error = new { code, message } }, WireJson);

    /// <summary>Returns a wire-ready response, or null for notifications.</summary>
    public async Task<JsonElement?> DispatchAsync(JsonElement request, CancellationToken cancellationToken)
    {
        if (request.ValueKind != JsonValueKind.Object)
            return Error(null, -32600, "Invalid request.");

        bool hasId = request.TryGetProperty("id", out var id);
        if ((hasId && id.ValueKind is not (JsonValueKind.String or JsonValueKind.Number)) ||
            !request.TryGetProperty("jsonrpc", out var rpc) || rpc.ValueKind != JsonValueKind.String ||
            rpc.GetString() != "2.0" || !request.TryGetProperty("method", out var method) ||
            method.ValueKind != JsonValueKind.String)
            return Error(null, -32600, "Invalid request.");

        if (!hasId)
            return null;

        request.TryGetProperty("params", out var parameters);
        JsonElement Result(object result) => JsonSerializer.SerializeToElement(new { jsonrpc = "2.0", id, result }, WireJson);

        switch (method.GetString())
        {
            case "initialize":
                if (!TryString(parameters, "protocolVersion", out var version))
                    return Error(id, -32602, "Expected protocolVersion.");
                return Result(new
                {
                    protocolVersion = SupportsVersion(version) ? version : ProtocolVersion,
                    capabilities = new { tools = new { listChanged = false } },
                    serverInfo = new { name, version = "1.0.0" }
                });
            case "ping":
                return Result(new { });
            case "tools/list":
                return Result(new { tools = tools.Select(tool => new { tool.Name, tool.Description, tool.InputSchema }) });
            case "tools/call":
                if (!TryString(parameters, "name", out var toolName))
                    return Error(id, -32602, "Expected tool name.");
                var tool = tools.FirstOrDefault(candidate => candidate.Name == toolName);
                if (tool is null)
                    return Error(id, -32602, "Unknown tool.");
                var arguments = parameters.TryGetProperty("arguments", out var supplied) ? supplied : EmptyArguments;
                if (arguments.ValueKind != JsonValueKind.Object)
                    return Error(id, -32602, "Expected an arguments object.");
                try
                {
                    return Result(await tool.Invoke(arguments, cancellationToken).ConfigureAwait(false));
                }
                catch (Exception) when (!cancellationToken.IsCancellationRequested)
                {
                    return Result(McpToolResult.Error("The tool could not complete."));
                }
            default:
                return Error(id, -32601, "Method not found.");
        }
    }

    private static bool TryString(JsonElement parent, string property, out string? value)
    {
        value = parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(property, out var element) &&
            element.ValueKind == JsonValueKind.String ? element.GetString() : null;
        return value is not null;
    }
}
