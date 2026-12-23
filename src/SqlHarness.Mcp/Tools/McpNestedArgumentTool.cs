using System.Text.Json;

using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

using SqlHarness.Core;

namespace SqlHarness.Mcp.Tools;

/// <summary>Reports unknown fields in closed nested inputs before SDK binding.</summary>
internal sealed class McpNestedArgumentTool(McpServerTool inner) : DelegatingMcpServerTool(inner)
{
    public override ValueTask<CallToolResult> InvokeAsync(
        RequestContext<CallToolRequestParams> request, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (TargetProblem(request.Params?.Arguments) is { } problem)
            return ValueTask.FromResult(Reject(problem));
        if (request.Params?.Arguments is { } arguments &&
            ProtocolTool.InputSchema.TryGetProperty("properties", out var properties))
        {
            foreach (var (name, value) in arguments)
            {
                if (TryGetProperty(properties, name, out var property) &&
                    FindUnknown(value, property.Value, property.Name) is { } message)
                    return ValueTask.FromResult(Reject(message));
            }
        }
        return base.InvokeAsync(request, cancellationToken);
    }

    private CallToolResult Reject(string message) => McpResultAdapter.Adapt(
        new SqlHarnessOutcome(SqlHarnessExitCode.Safety, null, message),
        ProtocolTool.Name, new McpResultBudget(McpLimits.MinCallToolResultBudgetBytes));

    /// <summary>The SDK reports a missing or mistyped argument without saying which one or how to fix it.</summary>
    private string? TargetProblem(IDictionary<string, JsonElement>? arguments)
    {
        if (!ProtocolTool.InputSchema.TryGetProperty("required", out var required) ||
            !required.EnumerateArray().Any(name => name.ValueEquals("target")))
            return null;
        var supplied = (arguments ?? new Dictionary<string, JsonElement>())
            .FirstOrDefault(argument => argument.Key.Equals("target", StringComparison.OrdinalIgnoreCase));
        if (supplied.Key is null)
            return "The target argument is required. Get exact addresses from sqlharness_capabilities.";
        return supplied.Value.ValueKind == JsonValueKind.String
            ? null
            : "The target argument must be one address string, for example \"uat/orders\". Get exact addresses from sqlharness_capabilities.";
    }

    private static string? FindUnknown(JsonElement value, JsonElement schema, string path)
    {
        if (schema.ValueKind != JsonValueKind.Object)
            return null;

        if (value.ValueKind == JsonValueKind.Array && schema.TryGetProperty("items", out var items) && HasObjectShape(items))
        {
            var index = 0;
            foreach (var item in value.EnumerateArray())
            {
                if (FindUnknown(item, items, $"{path}[{index}]") is { } error)
                    return error;
                index++;
            }
        }

        if (value.ValueKind != JsonValueKind.Object || !schema.TryGetProperty("properties", out var properties))
            return null;

        var closed = schema.TryGetProperty("additionalProperties", out var additional) && additional.ValueKind == JsonValueKind.False;
        foreach (var field in value.EnumerateObject())
        {
            if (TryGetProperty(properties, field.Name, out var property))
            {
                if (FindUnknown(field.Value, property.Value, $"{path}.{property.Name}") is { } error)
                    return error;
            }
            else if (closed)
            {
                var location = McpMappingException.IsSafeArgumentName(field.Name) ? $"'{path}.{field.Name}'" : $"in '{path}'";
                return $"Unknown field {location}. Supported fields: {string.Join(", ", properties.EnumerateObject().Select(item => item.Name))}.";
            }
        }
        return null;
    }

    private static bool HasObjectShape(JsonElement schema) =>
        schema.ValueKind == JsonValueKind.Object &&
        (schema.TryGetProperty("properties", out _) ||
         schema.TryGetProperty("items", out var items) && HasObjectShape(items));

    private static bool TryGetProperty(JsonElement properties, string name, out JsonProperty result)
    {
        foreach (var property in properties.EnumerateObject())
        {
            if (property.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                result = property;
                return true;
            }
        }
        result = default;
        return false;
    }
}