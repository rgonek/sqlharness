using System.Globalization;

namespace SqlHarness.Core.Targets;

internal static class FabricEndpoint
{
    private const string Suffix = ".datawarehouse.fabric.microsoft.com";

    private const string UnsupportedBenchmarkMessage =
        "The '{0}' command is not supported on Microsoft Fabric SQL endpoints; use 'query', 'snapshot', or 'watch' instead.";

    internal static bool IsFabricSqlEndpoint(string? server)
    {
        if (string.IsNullOrWhiteSpace(server))
            return false;

        var candidate = server.Trim();

        var colonIndex = candidate.IndexOf(':');
        if (colonIndex >= 0)
        {
            var prefix = candidate[..colonIndex];
            if (!prefix.Equals("tcp", StringComparison.OrdinalIgnoreCase))
                return false;
            candidate = candidate[(colonIndex + 1)..].Trim();
        }

        if (candidate.Contains('\\') || candidate.Contains('/'))
            return false;

        var commaIndex = candidate.IndexOf(',');
        if (commaIndex >= 0)
        {
            var port = candidate[(commaIndex + 1)..].Trim();
            if (!ushort.TryParse(port, NumberStyles.None, CultureInfo.InvariantCulture, out var portNumber) || portNumber == 0)
                return false;
            candidate = candidate[..commaIndex].Trim();
        }

        if (candidate.EndsWith('.'))
            candidate = candidate[..^1];

        if (candidate.Length <= Suffix.Length)
            return false;

        if (!candidate.EndsWith(Suffix, StringComparison.OrdinalIgnoreCase))
            return false;

        var hostPrefix = candidate[..^Suffix.Length];
        return IsValidDnsPrefix(hostPrefix);
    }

    internal static bool IsFabricSqlEndpoint(ResolvedTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);
        return target.Platform == TargetPlatform.Fabric;
    }

    /// <summary>Platform implied by an endpoint, for targets that name none or name plain SQL Server.</summary>
    internal static TargetPlatform PlatformOf(SqlEngine engine, string? server) =>
        engine == SqlEngine.Postgres ? TargetPlatform.Postgres
        : IsFabricSqlEndpoint(server) ? TargetPlatform.Fabric
        : TargetPlatform.SqlServer;

    internal static void RejectBenchmarkCommand(ResolvedTarget target, string commandName)
    {
        if (IsFabricSqlEndpoint(target))
        {
            throw new SqlHarnessSafetyException(
                string.Format(CultureInfo.InvariantCulture, UnsupportedBenchmarkMessage, commandName));
        }
    }

    private static bool IsValidDnsPrefix(string hostPrefix)
    {
        if (hostPrefix.Length == 0 || hostPrefix.StartsWith('.') || hostPrefix.EndsWith('.'))
            return false;

        foreach (var label in hostPrefix.Split('.'))
        {
            if (label.Length is 0 or > 63)
                return false;
            if (label[0] == '-' || label[^1] == '-')
                return false;

            foreach (var ch in label)
            {
                if (!char.IsAsciiLetterOrDigit(ch) && ch != '-')
                    return false;
            }
        }

        return true;
    }
}