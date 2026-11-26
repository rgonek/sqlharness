using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SqlHarness.Cli.Infrastructure;

internal static partial class ToonOutput
{
    public static byte[] Encode(JsonElement value)
    {
        var output = new StringBuilder();
        Write(output, value, null, 0);
        return Encoding.UTF8.GetBytes(output.ToString());
    }

    private static void Line(StringBuilder output, int depth)
    {
        if (output.Length > 0) output.Append('\n');
        output.Append(' ', depth * 2);
    }

    private static void Write(StringBuilder output, JsonElement value, string? key, int depth, bool afterListMarker = false)
    {
        if (!afterListMarker) Line(output, depth);
        if (key is not null) output.Append(QuoteKey(key));

        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                WriteObject(output, value, key is not null, depth);
                break;
            case JsonValueKind.Array:
                WriteArray(output, value, key is not null, depth, afterListMarker && key is null);
                break;
            default:
                if (key is not null) output.Append(": ");
                output.Append(Scalar(value));
                break;
        }
    }

    private static void WriteObject(StringBuilder output, JsonElement value, bool hasKey, int depth)
    {
        var entries = value.EnumerateObject().ToArray();
        if (entries.Length >= 2 && TableColumns(entries.Select(entry => entry.Value).ToArray()) is { } columns)
        {
            output.Append('[').Append(entries.Length).Append(":]{")
                .AppendJoin(',', columns.Select(column => column.Header)).Append("}:");
            foreach (var entry in entries)
            {
                Line(output, depth + 1);
                output.Append(QuoteKey(entry.Name)).Append(": ").AppendJoin(',', Cells(columns, entry.Value));
            }
            return;
        }

        if (hasKey) output.Append(':');
        foreach (var entry in entries)
            Write(output, entry.Value, entry.Name, hasKey ? depth + 1 : depth);
    }

    private static void WriteArray(StringBuilder output, JsonElement array, bool hasKey, int depth, bool listItem)
    {
        var items = array.EnumerateArray().ToArray();
        if (items.Length == 0 && hasKey)
        {
            output.Append(": []");
            return;
        }

        output.Append('[').Append(items.Length).Append(']');
        if (items.All(IsPrimitive))
        {
            output.Append(':');
            if (items.Length > 0) output.Append(' ').AppendJoin(',', items.Select(Scalar));
            return;
        }

        if (!listItem && TableColumns(items) is { } columns)
        {
            output.Append('{').AppendJoin(',', columns.Select(column => column.Header)).Append("}:");
            foreach (var row in items)
            {
                Line(output, depth + 1);
                output.AppendJoin(',', Cells(columns, row));
            }
            return;
        }

        output.Append(':');
        foreach (var item in items)
        {
            Line(output, depth + 1);
            output.Append('-');
            if (item.ValueKind == JsonValueKind.Object)
            {
                var first = true;
                foreach (var property in item.EnumerateObject())
                {
                    if (first) output.Append(' ');
                    Write(output, property.Value, property.Name, depth + 2, afterListMarker: first);
                    first = false;
                }
            }
            else
            {
                output.Append(' ');
                Write(output, item, null, depth + 1, afterListMarker: true);
            }
        }
    }

    private sealed record Column(string Name, Column[]? Children)
    {
        public string Header => QuoteKey(Name) + (Children is null ? "" :
            "{" + string.Join(',', Children.Select(column => column.Header)) + "}");
    }

    private static Column[]? TableColumns(JsonElement[] rows)
    {
        if (!rows.All(row => row.ValueKind == JsonValueKind.Object)) return null;
        var fields = rows[0].EnumerateObject().Select(property => property.Name).ToArray();
        if (fields.Length == 0 || rows.Any(row => row.EnumerateObject().Count() != fields.Length)) return null;

        var columns = new List<Column>(fields.Length);
        foreach (var field in fields)
        {
            var values = new JsonElement[rows.Length];
            for (var index = 0; index < rows.Length; index++)
                if (!rows[index].TryGetProperty(field, out values[index])) return null;

            if (values.All(IsPrimitive))
                columns.Add(new Column(field, null));
            else if (TableColumns(values) is { } children)
                columns.Add(new Column(field, children));
            else
                return null;
        }
        return columns.ToArray();
    }

    private static IEnumerable<string> Cells(Column[] columns, JsonElement row) =>
        columns.SelectMany(column => column.Children is null ? [Scalar(row.GetProperty(column.Name))] :
            Cells(column.Children, row.GetProperty(column.Name)));

    private static bool IsPrimitive(JsonElement value) => value.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array);

    private static string Scalar(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => StringValue(value.GetString()!),
        JsonValueKind.Number when value.TryGetDecimal(out var number) && (number == 0 && value.GetDouble() == 0 || Math.Abs(number) is >= 0.000001m and < 1e21m)
            => number.ToString("0.############################", CultureInfo.InvariantCulture),
        _ => value.GetRawText(),
    };

    private static string StringValue(string value) => value.Length == 0 || value[0] is '-' or '#' ||
        value.StartsWith(' ') || value.EndsWith(' ') || value is "true" or "false" or "null" ||
        NumericLike().IsMatch(value) || value.Any(character => character < ' ' || ",:\"\\[]{}".Contains(character))
        ? Quote(value) : value;

    private static string QuoteKey(string value) => KeyIdentifier().IsMatch(value) ? value : Quote(value);

    private static string Quote(string value)
    {
        var result = new StringBuilder().Append('"');
        foreach (var character in value)
            result.Append(character switch
            {
                '\\' => "\\\\",
                '"' => "\\\"",
                '\n' => "\\n",
                '\r' => "\\r",
                '\t' => "\\t",
                < ' ' => "\\u" + ((int)character).ToString("x4", CultureInfo.InvariantCulture),
                _ => character.ToString(),
            });
        return result.Append('"').ToString();
    }

    [GeneratedRegex(@"\A[A-Za-z_][A-Za-z0-9_.]*\z")]
    private static partial Regex KeyIdentifier();

    [GeneratedRegex(@"\A[+-]?[0-9]+(?:\.[0-9]+)?(?:[eE][+-]?[0-9]+)?\z")]
    private static partial Regex NumericLike();
}