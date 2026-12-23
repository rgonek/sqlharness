using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;

namespace SqlHarness.Mcp.Tools;

/// <summary>
/// MCP tool argument shapes (spec section 4). These DTOs carry only tool-level
/// inputs: SQL sources, typed parameters, bounds, and modes. They never carry
/// raw target, auth, or credential fields, not even as hidden members. The
/// mutation tool has no caller-supplied approval switch.
/// Unknown JSON properties are rejected at binding time via
/// <see cref="JsonUnmappedMemberHandling.Disallow"/>.
/// </summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record McpParameterArgument
{
    /// <summary>Parameter name without any prefix.</summary>
    [JsonPropertyName("name")]
    public required string Name { get; init; }

    /// <summary>
    /// Optional Core type token (for example "int", "decimal(19,4)",
    /// "nvarchar(max)"). The Core binder owns type validation.
    /// </summary>
    [JsonPropertyName("type")]
    public string? Type { get; init; }

    /// <summary>
    /// Culture-invariant value text, or JSON null for a typed NULL. A
    /// parameter validation error can quote the rejected value; known
    /// credentials are still replaced before the result is returned.
    /// </summary>
    [JsonPropertyName("value")]
    public string? Value { get; init; }

    /// <summary>One of scalar, tvp, or list. Defaults to scalar for existing callers.</summary>
    [JsonPropertyName("kind")]
    public string Kind { get; init; } = "scalar";

    /// <summary>Inline rows for a table-valued parameter.</summary>
    [JsonPropertyName("rows")]
    public string?[][]? Rows { get; init; }

    /// <summary>Read-only SQL returning rows for a table-valued parameter.</summary>
    [JsonPropertyName("rowsFrom")]
    public string? RowsFrom { get; init; }

    /// <summary>Inline values for list expansion.</summary>
    [JsonPropertyName("values")]
    public string?[]? Values { get; init; }

    /// <summary>Read-only SQL returning values for list expansion.</summary>
    [JsonPropertyName("valuesFrom")]
    public string? ValuesFrom { get; init; }
}

/// <summary>One scalar mutation parameter. Table-valued and list inputs do not exist for mutations.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record McpScalarParameterArgument
{
    [JsonPropertyName("name")]
    public required string Name { get; init; }

    [JsonPropertyName("type")]
    public string? Type { get; init; }

    [JsonPropertyName("value")]
    public string? Value { get; init; }
}

/// <summary>One named set of typed parameter values for measure or compare.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record McpParameterSetArgument
{
    [JsonPropertyName("name")]
    public required string Name { get; init; }

    [JsonPropertyName("parameters")]
    public required McpParameterArgument[] Parameters { get; init; }
}

/// <summary>
/// Small shared SQL source object: exactly one of inline sql or a file under
/// an operator input root. Used for query/setup/baseline/candidate inputs.
/// </summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record McpSqlSourceArgument
{
    /// <summary>Inline SQL (at most 1 MiB; larger batches go through file).</summary>
    [JsonPropertyName("sql")]
    public string? Sql { get; init; }

    /// <summary>Path under an operator input root. No file inputs when roots are empty.</summary>
    [JsonPropertyName("file")]
    public string? File { get; init; }
}

/// <summary>
/// One compare matrix dimension: a typed parameter name plus 1..32
/// values in caller order. Each value travels to Core whole: a comma is an
/// ordinary character, an empty string is a text value, and JSON null is a
/// typed NULL of the matrix type. The Core binder owns value validation.
/// </summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record McpMatrixArgument
{
    /// <summary>Matrix parameter name without any prefix.</summary>
    [JsonPropertyName("name")]
    public required string Name { get; init; }

    /// <summary>Core type token for the matrix parameter.</summary>
    [JsonPropertyName("type")]
    public required string Type { get; init; }

    /// <summary>
    /// 1..32 distinct values: culture-invariant value text, or JSON
    /// null for a typed NULL. A parameter validation error can quote the
    /// rejected value; known credentials are still replaced before return.
    /// </summary>
    [MinLength(1), MaxLength(32)]
    [JsonPropertyName("values")]
    public required IReadOnlyList<string?> Values { get; init; }
}