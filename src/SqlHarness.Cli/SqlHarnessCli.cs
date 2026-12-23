using System.Reflection;

using Spectre.Console.Cli;

using SqlHarness.Cli.Commands;
using SqlHarness.Cli.Infrastructure;
using SqlHarness.Core;
using SqlHarness.Core.Mutations;
using SqlHarness.Dashboard.Mutations;

namespace SqlHarness.Cli;

public static class SqlHarnessCli
{
    /// <summary>
    /// The MCP branch (McpHost) and the dashboard command (DashboardHost) load config.json
    /// themselves and report an invalid file once on stderr, so the process entry point must
    /// not print the same warning for them.
    /// </summary>
    public static bool PrintsOwnConfigWarning(IReadOnlyList<string> args)
    {
        ArgumentNullException.ThrowIfNull(args);
        return args.Count > 0 && (string.Equals(args[0], "mcp", StringComparison.Ordinal)
            || string.Equals(args[0], "dashboard", StringComparison.Ordinal));
    }

    internal const int RetryWithHelp = -100;

    public static SqlHarnessApp Create(ISqlHarnessModule module, TextWriter? output = null, TextReader? stdin = null, bool? stdinRedirected = null, Stream? planStdin = null, TextWriter? mcpError = null, SqlHarness.Dashboard.IDashboardLauncher? dashboardLauncher = null, CompareConfig? compareConfig = null, SqlHarness.Dashboard.IDashboardLifecycle? dashboardLifecycle = null, IMutationBrokerClient? mutationBroker = null, int mutationApprovalTimeoutSeconds = 120, Func<string>? mutationSessionKey = null, SqlHarnessConfig? config = null)
    {
        config = (config ?? SqlHarnessConfig.Default) with { Compare = compareConfig ?? config?.Compare ?? new CompareConfig() };
        var registrar = new Registrar();
        registrar.Add(new McpHostConsole(mcpError ?? Console.Error));
        registrar.Add(dashboardLauncher ?? new SqlHarness.Dashboard.DetachedDashboardLauncher());
        registrar.Add(dashboardLifecycle ?? new SqlHarness.Dashboard.DashboardLifecycleService(ProcessInfo.Current));
        registrar.Add(mutationBroker ?? new HttpMutationBrokerClient());
        registrar.Add(mutationApprovalTimeoutSeconds);
        registrar.Add(config);
        registrar.Add(mutationSessionKey?.Invoke() ?? SessionIdentities.Cli(ProcessInfo.Current).SessionKey);
        var outputContext = new OutputContext(output ?? Console.Out);
        registrar.Add(module); registrar.Add(outputContext); registrar.Add(new Renderer());
        registrar.Add(config.Compare);
        registrar.Add(new CliInput(stdin ?? Console.In, stdinRedirected ?? Console.IsInputRedirected));
        registrar.Add(new PlanInput(planStdin ?? Console.OpenStandardInput()));
        var app = new CommandApp(registrar);
        var commands = new Dictionary<string, Type>(StringComparer.OrdinalIgnoreCase);
        void Register<T>(IConfigurator configurator, string name, string description) where T : class, ICommand
        {
            configurator.AddCommand<T>(name).WithDescription(description);
            commands.Add(name, typeof(T).GetNestedType("Settings")!);
        }

        static Dictionary<string, bool> OptionsFor(Type? settings)
        {
            var options = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase)
            {
                ["--help"] = false,
                ["-h"] = false,
                ["--version"] = false,
                ["-v"] = false,
            };
            if (settings is not null)
            {
                foreach (var option in settings.GetProperties().Select(property => property.GetCustomAttribute<CommandOptionAttribute>()).OfType<CommandOptionAttribute>())
                {
                    foreach (var name in option.LongNames) options["--" + name] = option.ValueName is not null;
                    foreach (var name in option.ShortNames) options["-" + name] = option.ValueName is not null;
                }
            }
            return options;
        }

        static string[] PositionalsFor(Type settings) =>
            settings.GetProperties().Select(property => property.GetCustomAttribute<CommandArgumentAttribute>())
                .OfType<CommandArgumentAttribute>().OrderBy(argument => argument.Position)
                .Select(argument => $"[{argument.ValueName.Trim('[', ']')}]").ToArray();

        int HandleException(Exception exception)
        {
            if (string.Equals(outputContext.Command, "mcp", StringComparison.Ordinal))
            {
                // The MCP server owns process stdout for protocol frames only,
                // so branch parse errors go to stderr with the CLI contract code.
                (mcpError ?? Console.Error).WriteLine("sqlharness-mcp: Invalid command line arguments. Choose targets with --targets, for example --targets \"uat/**\".");
                return (int)SqlHarnessExitCode.Safety;
            }
            if (exception is CommandParseException && outputContext.HasHelp)
                return RetryWithHelp;

            if (string.Equals(outputContext.Command, "dashboard", StringComparison.Ordinal) && exception is CommandAppException)
            {
                // The dashboard is an operator command with its own exit contract: 2 for invalid arguments.
                (mcpError ?? Console.Error).WriteLine("sqlharness: Invalid command line arguments.");
                return (int)SqlHarnessExitCode.Safety;
            }
            var knownCommand = commands.TryGetValue(outputContext.CommandPath, out var settings);
            var options = OptionsFor(settings);
            var issue = exception is CommandParseException && settings is not null
                ? outputContext.InspectArguments(options, PositionalsFor(settings))
                : default;
            var invalidFlag = issue.UnknownFlag;
            var message = exception switch
            {
                CliUsageException usage => usage.Message,
                CommandAppException => invalidFlag is null ? issue.Surplus ?? "Invalid command line arguments." : $"Unknown option {invalidFlag}.",
                _ => "SQLHarness could not complete the command.",
            };
            var hint = !knownCommand
                ? "Run sqlharness --help for the command list."
                : $"Options for {outputContext.CommandPath}: {string.Join(", ", options.Keys)}. Run sqlharness {outputContext.CommandPath} --help for usage.";
            if (invalidFlag is "--allow-mutation" or "--confirm-database")
                hint = "For persistent changes, use sqlharness mutation --help. The dashboard applies the target approval policy.";
            if (invalidFlag is "--var")
                hint = "Variable values are part of the target address, for example uat/orders/pl. List addresses with: sqlharness targets list.";
            var exitCode = exception is CommandAppException or CliUsageException ? SqlHarnessExitCode.Safety : (SqlHarnessExitCode)1;
            var error = exitCode == SqlHarnessExitCode.Safety
                ? new SqlHarnessError("safety_rejected", "validation", message, hint)
                : new SqlHarnessError("command_failed", "execution", message);

            if (outputContext.Mode is OutputMode.Text or OutputMode.Ndjson)
            {
                outputContext.Capture.WriteLine(message);
                if (error.Hint is not null) outputContext.Capture.WriteLine(error.Hint);
            }
            else
                new Renderer().RenderError(exitCode, message, outputContext.Mode, outputContext.Command, outputContext.Capture, error, outputContext.AgentOptions);
            outputContext.Capture.Flush();
            return (int)exitCode;
        }

        app.Configure(c =>
        {
            c.SetApplicationName("sqlharness");
            c.SetApplicationVersion(CliIdentity.Version);
            c.SetExceptionHandler((exception, _) => HandleException(exception));
            // Relaxed parsing would ignore --matrix on measure and query instead of rejecting it.
            c.UseStrictParsing();
            Register<QueryCommand>(c, "query", "Run a bounded SQL query passing the static visible-effects check.");
            Register<MutationCommand>(c, "mutation", "Submit a persistent change through the dashboard mutation policy. SET options are not admitted.");
            Register<MeasureCommand>(c, "measure", "Measure performance across repeated runs, including approved, rolled-back SQL Server DML.");
            Register<CompareCommand>(c, "compare", "Compare baseline and candidate performance and results, including approved, rolled-back SQL Server DML cost.");
            Register<PlanCommand>(c, "plan", "Distill a saved execution plan offline.");
            Register<ArtifactCommand>(c, "artifact", "Read safe sections of a saved benchmark artifact.");
            Register<WatchCommand>(c, "watch", "Poll a bounded query passing the static visible-effects text check until a condition is met.");
            Register<SnapshotCommand>(c, "snapshot", "Capture or compare a named query result.");
            Register<CapabilitiesCommand>(c, "capabilities", "Describe local commands, engines, limits, and output modes.");
            Register<DoctorCommand>(c, "doctor", "Check local installation and the targets file without connecting.");
            Register<DashboardCommand>(c, "dashboard", "Serve the local activity dashboard on 127.0.0.1.");
            c.AddBranch("targets", targets =>
            {
                targets.SetDescription("List the configured targets or convert a legacy targets.json.");
                targets.AddCommand<TargetsListCommand>("list").WithDescription("List target addresses with their environment, protection and allowed operations.");
                targets.AddCommand<TargetsMigrateCommand>("migrate").WithDescription("Convert a legacy targets.json once; a profile that selects its environment with a variable is refused.");
                commands.Add("targets list", typeof(TargetsListCommand.Settings));
                commands.Add("targets migrate", typeof(TargetsMigrateCommand.Settings));
            });
            c.AddBranch("mcp", mcp =>
            {
                mcp.SetDescription("Model Context Protocol adapter.");
                mcp.AddCommand<McpServeCommand>("serve").WithDescription("Serve the targets selected with --targets over stdio.");
                commands.Add("mcp serve", typeof(McpServeCommand.Settings));
            });
        });
        return new SqlHarnessApp(app, outputContext, config, commands.Keys, () =>
        {
            if (outputContext.HasHelp || outputContext.Command is "mcp" or "dashboard" ||
                !commands.TryGetValue(outputContext.CommandPath, out var settings))
                return null;

            var issue = outputContext.InspectArguments(OptionsFor(settings), PositionalsFor(settings));
            return issue.MissingValue is { } flag
                ? HandleException(new CliUsageException($"Option {flag} requires a value."))
                : null;
        });
    }
    private sealed class Registrar : ITypeRegistrar
    {
        private readonly Dictionary<Type, object> _services = [];
        public void Add(object service)
        {
            _services[service.GetType()] = service;
            foreach (var contract in service.GetType().GetInterfaces()) _services[contract] = service;
        }
        public ITypeResolver Build() => new Resolver(_services);
        public void Register(Type service, Type implementation) => _services[service] = implementation;
        public void RegisterInstance(Type service, object implementation) => _services[service] = implementation;
        public void RegisterLazy(Type service, Func<object> factory) => _services[service] = factory;
    }
    private sealed class Resolver(Dictionary<Type, object> services) : ITypeResolver, IDisposable
    {
        public object? Resolve(Type? type)
        {
            if (type is null) return null;
            if (services.TryGetValue(type, out var value)) return value switch { Type t => Create(t), Func<object> f => f(), _ => value };
            if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(IEnumerable<>))
                return Array.CreateInstance(type.GetGenericArguments()[0], 0);
            if (type.IsInterface || type.IsAbstract) return null;
            return Create(type);
        }
        private object Create(Type type) => Activator.CreateInstance(type, type.GetConstructors().Single().GetParameters().Select(p => Resolve(p.ParameterType)).ToArray())!;
        public void Dispose() { }
    }
}

public sealed class SqlHarnessApp(CommandApp app, OutputContext output, SqlHarnessConfig config, IEnumerable<string> commandPaths, Func<int?>? validateValueOptions = null)
{
    public async Task<int> RunAsync(IEnumerable<string> args, CancellationToken ct = default)
    {
        var normalized = args.ToArray();
        if (normalized.Length == 0)
        {
            CliIdentity.WriteHome(output.Capture, config);
            output.Capture.Flush();
            return 0;
        }

        if (normalized.Length >= 2 && string.Equals(normalized[0], "plan", StringComparison.OrdinalIgnoreCase) && normalized[1] == "-")
            normalized = [normalized[0], .. normalized.Skip(2)];
        output.Configure(normalized);
        if (validateValueOptions?.Invoke() is { } invalid)
            return invalid;
        var code = await app.RunAsync(normalized, ct);
        if (code != SqlHarnessCli.RetryWithHelp)
            return code;

        var path = commandPaths.Contains(output.CommandPath, StringComparer.OrdinalIgnoreCase) || output.CommandPath is "mcp" or "targets"
            ? output.CommandPath.Split(' ')
            : [];
        return await app.RunAsync([.. path, "--help"], ct);
    }
}