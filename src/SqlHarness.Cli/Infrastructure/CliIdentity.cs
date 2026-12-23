using SqlHarness.Core;

namespace SqlHarness.Cli.Infrastructure;

internal static class CliIdentity
{
    public static string Version => typeof(CliIdentity).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";

    public static void WriteHome(TextWriter output, SqlHarnessConfig config)
    {
        var processPath = Environment.ProcessPath;
        var path = processPath is null || string.Equals(Path.GetFileNameWithoutExtension(processPath), "dotnet", StringComparison.OrdinalIgnoreCase)
            ? Path.Combine(AppContext.BaseDirectory, "sqlharness.dll")
            : processPath;

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (home.Length > 0 && path.StartsWith(home + Path.DirectorySeparatorChar,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            path = "~" + path[home.Length..];

        output.WriteLine($"bin: {path}");
        output.WriteLine("description: Run bounded SQL, compare performance, and inspect plans.");
        output.WriteLine($"version: {Version}");
        output.WriteLine($"targets: {(File.Exists(SqlHarnessPaths.TargetsFile) ? "available" : "file missing")}");
        output.WriteLine($"journal: {(config.Journal.Enabled ? "enabled" : "disabled")}");
        output.WriteLine("help:");
        output.WriteLine("  sqlharness doctor --json");
        output.WriteLine("  sqlharness capabilities --json");
        output.WriteLine("  sqlharness targets list");
    }
}