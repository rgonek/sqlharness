using System.Text.Json.Nodes;

namespace SqlHarness.Tests;

/// <summary>
/// Builds a targets.json document from a flat map: one entry per address, with connection fields,
/// database, vars, mutations and protection side by side. Every entry gets its own connection, and
/// its environment is the first address segment. An unknown field stays on the connection, where the
/// strict reader rejects it.
/// </summary>
internal static class TestTargets
{
    internal static string Document(string flat)
    {
        var connections = new JsonObject();
        var environments = new JsonObject();
        var targets = new JsonObject();
        foreach (var (address, node) in JsonNode.Parse(flat)!.AsObject())
        {
            var connection = node!.DeepClone().AsObject();
            var name = $"c{connections.Count + 1}";
            connection["platform"] = Take(connection, "platform") ?? Take(connection, "engine") ?? "sqlserver";
            var target = new JsonObject { ["connection"] = name, ["database"] = Take(connection, "database") };
            if (Take(connection, "vars") is JsonObject { Count: > 0 } vars)
                target["vars"] = vars;
            var policy = Take(connection, "policy") as JsonObject ?? [];
            if (Take(connection, "mutations") is { } mutations)
                policy["mutations"] = mutations;
            if (policy.Count > 0)
                target["policy"] = policy;
            var protection = Take(connection, "protection");
            var environment = address.Split('/')[0];
            if (!environments.ContainsKey(environment))
                environments[environment] = new JsonObject { ["protection"] = protection ?? "open" };
            connections[name] = connection;
            targets[address] = target;
        }
        return new JsonObject { ["connections"] = connections, ["environments"] = environments, ["targets"] = targets }.ToJsonString();
    }

    private static JsonNode? Take(JsonObject source, string name) =>
        source.Remove(name, out var value) ? value : null;
}