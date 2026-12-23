using System.Text.Json;

namespace SqlHarness.Core.Targets;

/// <summary>Reads targets.json and compiles it into one entry per address template.</summary>
public static class ProfileStore
{
    public static IReadOnlyDictionary<string, TargetProfile> Load(string? path = null)
    {
        path ??= SqlHarnessPaths.TargetsFile;
        if (!File.Exists(path))
            return new Dictionary<string, TargetProfile>(StringComparer.Ordinal);

        try
        {
            return Parse(File.ReadAllBytes(path));
        }
        catch (Exception exception) when (exception is JsonException or NotSupportedException)
        {
            throw new SqlHarnessSafetyException($"Could not parse targets file '{path}'.{SafeDetail(exception)}");
        }
    }

    public static IReadOnlyDictionary<string, TargetProfile> Parse(ReadOnlyMemory<byte> bytes) =>
        TargetsDocument.Parse(bytes).Compile();

    /// <summary>Our own message with a leading space; empty for parser text, which can quote file content.</summary>
    public static string SafeDetail(Exception exception) =>
        exception is TargetsFormatException format ? $" {format.Message}" : string.Empty;

    public static void RejectDuplicateProperties(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var property in element.EnumerateObject())
            {
                if (!names.Add(property.Name))
                    throw new JsonException("A duplicate JSON property was found.");
                RejectDuplicateProperties(property.Value);
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
                RejectDuplicateProperties(item);
        }
    }
}