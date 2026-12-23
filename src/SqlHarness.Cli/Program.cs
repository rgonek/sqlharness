using System.Text;

using SqlHarness.Cli;
using SqlHarness.Cli.Infrastructure;
using SqlHarness.Core;
using SqlHarness.Core.Targets;

if (args is ["-v" or "-V" or "--version"])
{
    Console.WriteLine(CliIdentity.Version);
    return 0;
}

return await RunCliAsync(args);

static async Task<int> RunCliAsync(string[] args)
{
    var config = SqlHarnessConfigLoader.Load();
    if (config.Warning is not null && !SqlHarnessCli.PrintsOwnConfigWarning(args))
        Console.Error.WriteLine(config.Warning);

    var module = new JournalingModule(
        new SqlHarnessModule(() => ProfileStore.Load(), config.Config.Compare, config.Config.Connection, OperationLimits.CliQueryTimeoutSecondsMax)
        {
            LoadConcurrency = () => config.Config.Concurrency,
        },
        () => ActivityJournal.Open(config.Config.Journal, Console.Error),
        () => SessionIdentities.Cli(ProcessInfo.Current),
        diagnostics: config.Config.Diagnostics,
        bindTarget: request => TargetResolver.Bind(request, ProfileStore.Load()));

    // TOON emits literal Unicode. Use UTF-8 even when Windows stdout inherits an OEM code page.
    var toon = OutputContext.RequestsToon(args) && !SqlHarnessCli.PrintsOwnConfigWarning(args);
    using var redirectedOutput = toon && Console.IsOutputRedirected
        ? new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true }
        : null;
    var originalEncoding = toon && redirectedOutput is null ? Console.OutputEncoding : null;
    if (originalEncoding is not null)
        Console.OutputEncoding = new UTF8Encoding(false);

    try
    {
        return await SqlHarnessCli.Create(module, output: redirectedOutput, compareConfig: config.Config.Compare,
            mutationApprovalTimeoutSeconds: config.Config.Mutations.ApprovalTimeoutSeconds, config: config.Config).RunAsync(args);
    }
    finally
    {
        if (originalEncoding is not null)
            Console.OutputEncoding = originalEncoding;
    }
}