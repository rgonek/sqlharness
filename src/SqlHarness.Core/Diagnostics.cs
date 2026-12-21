using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace SqlHarness.Core;

internal enum StatisticsIoTableKind { Unknown, LocalTemp, AnonymousTableVariable }

internal readonly record struct StatisticsIoTableIdentity(StatisticsIoTableKind Kind, string Name)
{
    internal static StatisticsIoTableIdentity Unknown(string name) => new(StatisticsIoTableKind.Unknown, name);
    internal static StatisticsIoTableIdentity LocalTemp(string name) => new(StatisticsIoTableKind.LocalTemp, name);
    internal static StatisticsIoTableIdentity AnonymousTableVariable => new(StatisticsIoTableKind.AnonymousTableVariable, "");
    internal string DisplayName => Kind == StatisticsIoTableKind.AnonymousTableVariable ? "table variables" : Name;

    internal static StatisticsIoTableIdentity FromRawName(string rawName)
    {
        if (AnonymousTableVariableName.IsMatch(rawName))
            return AnonymousTableVariable;

        var normalized = TempTableKey.Normalize(rawName);
        return normalized != rawName && rawName.Contains('#')
            ? LocalTemp(normalized)
            : Unknown(rawName);
    }

    internal static IReadOnlyDictionary<StatisticsIoTableIdentity, string> AllocateDisplayNames(
        IEnumerable<StatisticsIoTableIdentity> identities)
    {
        var ordered = identities.Distinct()
            .OrderBy(identity => identity.Kind == StatisticsIoTableKind.Unknown ? 0 : 1)
            .ThenBy(identity => identity.DisplayName, StringComparer.Ordinal)
            .ThenBy(identity => identity.Kind)
            .ToArray();
        var reserved = ordered.Where(identity => identity.Kind != StatisticsIoTableKind.AnonymousTableVariable)
            .Select(identity => identity.DisplayName)
            .ToHashSet(StringComparer.Ordinal);
        var labels = new Dictionary<StatisticsIoTableIdentity, string>();
        var used = new HashSet<string>(StringComparer.Ordinal);
        foreach (var identity in ordered.Where(identity => identity.Kind != StatisticsIoTableKind.AnonymousTableVariable))
        {
            var label = identity.DisplayName;
            if (!used.Add(label))
            {
                var suffix = identity.Kind == StatisticsIoTableKind.LocalTemp ? "local temp" : "object";
                label = UniqueLabel(label, suffix, used, reserved);
                used.Add(label);
            }
            labels[identity] = label;
        }

        foreach (var identity in ordered.Where(identity => identity.Kind == StatisticsIoTableKind.AnonymousTableVariable))
        {
            var label = !used.Contains(identity.DisplayName) && !reserved.Contains(identity.DisplayName)
                ? identity.DisplayName
                : UniqueLabel(identity.DisplayName, "aggregate", used, reserved);
            used.Add(label);
            labels[identity] = label;
        }
        return labels;
    }

    private static string UniqueLabel(string name, string suffix, HashSet<string> used, HashSet<string> reserved)
    {
        var candidate = $"{name} ({suffix})";
        var ordinal = 2;
        while (used.Contains(candidate) || reserved.Contains(candidate))
            candidate = $"{name} ({suffix} {ordinal++})";
        return candidate;
    }

    private static readonly Regex AnonymousTableVariableName = new(
        @"^#[0-9A-Fa-f]{8}$", RegexOptions.Compiled | RegexOptions.CultureInvariant);
}

internal sealed record StatisticsIo(long LogicalReads, IReadOnlyDictionary<string, long> Tables)
{
    internal IReadOnlyDictionary<StatisticsIoTableIdentity, long>? TypedTables { get; init; }
}

internal static partial class TempTableKey
{
    internal static string Normalize(string table)
    {
        var bracketed = Bracketed().Match(table);
        if (bracketed.Success)
            return bracketed.Groups["head"].Value + "]";
        var bare = Bare().Match(table);
        return bare.Success ? bare.Groups["head"].Value : table;
    }

    [GeneratedRegex(@"^(?<head>(?:\[[^\]]+\]\.)?\[#.+?)_{2,}[0-9A-Fa-f]{12}\]$", RegexOptions.CultureInvariant)]
    private static partial Regex Bracketed();

    [GeneratedRegex(@"^(?<head>#.+?)_{2,}[0-9A-Fa-f]{12}$", RegexOptions.CultureInvariant)]
    private static partial Regex Bare();
}

internal static class StatisticsIoParser
{
    private static readonly Regex IoLine = new(
        @"Table\s+'(?<table>(?:''|[^'])+)'\.[^\r\n]*?\blogical reads\s+(?<logical>\d+)(?<tail>[^\r\n]*)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex LobLogicalReads = new(
        @"\blob logical reads\s+(?<logical>\d+)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    internal static StatisticsIo Parse(string text)
    {
        var tables = new Dictionary<string, long>(StringComparer.Ordinal);
        var typedTables = new Dictionary<StatisticsIoTableIdentity, long>();

        foreach (Match match in IoLine.Matches(text))
        {
            var rawTable = match.Groups["table"].Value.Replace("''", "'", StringComparison.Ordinal);
            var identity = StatisticsIoTableIdentity.FromRawName(rawTable);
            var table = TempTableKey.Normalize(rawTable);
            var reads = ParseLong(match.Groups["logical"].Value);
            var lobMatch = LobLogicalReads.Match(match.Groups["tail"].Value);
            if (lobMatch.Success)
            {
                reads += ParseLong(lobMatch.Groups["logical"].Value);
            }

            tables[table] = tables.GetValueOrDefault(table) + reads;
            typedTables[identity] = typedTables.GetValueOrDefault(identity) + reads;
        }

        return new StatisticsIo(tables.Values.Sum(), tables) { TypedTables = typedTables };
    }

    private static long ParseLong(string value) => long.Parse(value, NumberStyles.None, CultureInfo.InvariantCulture);
}

internal sealed record TableIoCounters(
    string Table,
    long ScanCount,
    long LogicalReads,
    long PhysicalReads,
    long PageServerReads,
    long ReadAheadReads,
    long LobLogicalReads,
    long LobPhysicalReads,
    long LobReadAheadReads)
{
    internal StatisticsIoTableIdentity? Identity { get; init; }
    internal string? RawTableName { get; init; }
}

/// <summary>
/// Per-table SQL Server STATISTICS IO counters for the activity journal only:
/// scan count and logical, physical, page server, read-ahead, and LOB
/// logical/physical/read-ahead reads. Page server read-ahead and LOB page
/// server counters are not kept.
/// Missing counters (older servers) read as zero; a table repeated across
/// statements is summed. Agent reports keep using <see cref="StatisticsIoParser"/>.
/// </summary>
internal static class StatisticsIoDetailParser
{
    private static readonly Regex TableLine = new(
        @"Table\s+'(?<table>(?:''|[^'])+)'\.(?<counters>[^\r\n]*)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex Counter = new(
        @"^(?<name>[A-Za-z][A-Za-z -]*?)\s+(?<value>\d+)\.?$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    internal static IReadOnlyList<TableIoCounters> Parse(string text)
    {
        var tables = new Dictionary<StatisticsIoTableIdentity, TableIoCounters>();
        var order = new List<StatisticsIoTableIdentity>();
        foreach (var counters in ParseRows(text))
            Add(tables, order, counters);

        return order.Select(identity => tables[identity]).ToArray();
    }

    internal static IReadOnlyList<TableIoCounters> ParseRows(string text)
        => ParseRows(text, out _);

    internal static IReadOnlyList<TableIoCounters> ParseRows(string text, out bool complete)
    {
        var counters = new List<TableIoCounters>();
        complete = true;
        foreach (Match line in TableLine.Matches(text))
        {
            if (TryParse(line, out var row))
                counters.Add(row);
            else if (!IsKnownNonIoTableLine(line.Groups["counters"].Value))
                complete = false;
        }
        return counters;
    }

    private static bool IsKnownNonIoTableLine(string counters) =>
        counters.TrimStart().StartsWith("Segment reads", StringComparison.OrdinalIgnoreCase)
        || counters.TrimStart().StartsWith("Segment skipped", StringComparison.OrdinalIgnoreCase);

    internal static void Add(
        Dictionary<StatisticsIoTableIdentity, TableIoCounters> tables,
        List<StatisticsIoTableIdentity> order,
        TableIoCounters counters)
    {
        var identity = counters.Identity ?? StatisticsIoTableIdentity.Unknown(counters.Table);
        counters = counters with { Identity = identity };
        if (tables.TryGetValue(identity, out var existing))
        {
            tables[identity] = existing with
            {
                ScanCount = existing.ScanCount + counters.ScanCount,
                LogicalReads = existing.LogicalReads + counters.LogicalReads,
                PhysicalReads = existing.PhysicalReads + counters.PhysicalReads,
                PageServerReads = existing.PageServerReads + counters.PageServerReads,
                ReadAheadReads = existing.ReadAheadReads + counters.ReadAheadReads,
                LobLogicalReads = existing.LobLogicalReads + counters.LobLogicalReads,
                LobPhysicalReads = existing.LobPhysicalReads + counters.LobPhysicalReads,
                LobReadAheadReads = existing.LobReadAheadReads + counters.LobReadAheadReads,
            };
        }
        else
        {
            tables[identity] = counters;
            order.Add(identity);
        }
    }

    private static bool TryParse(Match line, out TableIoCounters counters)
    {
        var rawTable = line.Groups["table"].Value.Replace("''", "'", StringComparison.Ordinal);
        var identity = StatisticsIoTableIdentity.FromRawName(rawTable);
        var table = TempTableKey.Normalize(rawTable);
        var values = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        foreach (var segment in line.Groups["counters"].Value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var match = Counter.Match(segment);
            if (match.Success && long.TryParse(match.Groups["value"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var value))
                values[match.Groups["name"].Value.Trim()] = value;
        }

        // A line without logical reads is unavailable evidence; never turn it into zero.
        if (!values.ContainsKey("logical reads"))
        {
            counters = null!;
            return false;
        }

        long Get(string name) => values.GetValueOrDefault(name);
        counters = new TableIoCounters(
            table,
            Get("scan count"),
            Get("logical reads"),
            Get("physical reads"),
            Get("page server reads"),
            Get("read-ahead reads"),
            Get("lob logical reads"),
            Get("lob physical reads"),
            Get("lob read-ahead reads"))
        {
            Identity = identity,
            RawTableName = table,
        };
        return true;
    }
}

/// <summary>Incrementally aggregates SQL Server STATISTICS IO messages while the session retains its bounded text window.</summary>
internal sealed class TableIoAccumulator
{
    private readonly Dictionary<StatisticsIoTableIdentity, TableIoCounters> _tables = [];
    private readonly List<StatisticsIoTableIdentity> _order = [];
    private readonly Dictionary<string, long> _rawLogicalReads = new(StringComparer.Ordinal);

    internal bool Complete { get; private set; } = true;

    internal void Add(int messageNumber, string message)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (messageNumber != 3615)
            return;

        if (message.Length > SessionMessageBuffer.MaxCharactersPerCommand)
        {
            Complete = false;
            return;
        }

        var counters = StatisticsIoDetailParser.ParseRows(message, out var messageComplete);
        if (counters.Count == 0)
        {
            Complete = false;
            return;
        }
        if (!messageComplete)
            Complete = false;

        foreach (var counter in counters)
        {
            var rawName = counter.RawTableName ?? counter.Table;
            _rawLogicalReads[rawName] = _rawLogicalReads.GetValueOrDefault(rawName) + counter.LogicalReads + counter.LobLogicalReads;
            StatisticsIoDetailParser.Add(_tables, _order, counter);
        }
    }

    internal IReadOnlyList<TableIoCounters> Snapshot() => _order.Select(identity => _tables[identity]).ToArray();

    internal IReadOnlyDictionary<string, long> RawLogicalReadsByTable => new Dictionary<string, long>(_rawLogicalReads, StringComparer.Ordinal);

    internal void Reset()
    {
        _tables.Clear();
        _order.Clear();
        _rawLogicalReads.Clear();
        Complete = true;
    }
}

internal sealed record StatisticsTime(long CpuTimeMs, long ElapsedTimeMs, int RecognizedBlocks);

internal static class StatisticsTimeParser
{
    private static readonly Regex ExecutionTime = new(
        @"SQL Server Execution Times:\s*CPU time\s*=\s*(?<cpu>\d+)\s*ms,\s*elapsed time\s*=\s*(?<elapsed>\d+)\s*ms\.",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    internal static StatisticsTime Parse(string text)
    {
        long cpuTimeMs = 0;
        long elapsedTimeMs = 0;
        var matches = ExecutionTime.Matches(text);

        foreach (Match match in matches)
        {
            cpuTimeMs += long.Parse(match.Groups["cpu"].Value, NumberStyles.None, CultureInfo.InvariantCulture);
            elapsedTimeMs += long.Parse(match.Groups["elapsed"].Value, NumberStyles.None, CultureInfo.InvariantCulture);
        }

        return new StatisticsTime(cpuTimeMs, elapsedTimeMs, matches.Count);
    }
}

internal sealed record Distribution(long Min, long Median, long Max)
{
    internal static Distribution From(IEnumerable<long> samples)
    {
        var ordered = samples.Order().ToArray();
        if (ordered.Length == 0)
        {
            throw new ArgumentException("At least one sample is required.", nameof(samples));
        }

        var middle = ordered.Length / 2;
        var median = ordered.Length % 2 == 0
            ? (long)(((decimal)ordered[middle - 1] + ordered[middle]) / 2)
            : ordered[middle];

        return new Distribution(ordered[0], median, ordered[^1]);
    }
}

internal sealed record ExecutionPlan(IReadOnlyList<PlanOperator> Operators, int StatementCount = 1);

internal sealed record PlanOperator(
    int NodeId,
    string PhysicalOp,
    string? Object,
    bool HasWarnings,
    bool HasSpill,
    bool HasImplicitConversion)
{
    public int StatementOrdinal { get; init; }

    public string? NodePath { get; init; }

    public int? Cursor { get; init; }

    public OperatorCardinality? Cardinality { get; init; }
}

internal static class ExecutionPlanParser
{
    internal static ExecutionPlan Parse(string xml)
    {
        var trimmed = xml.TrimStart();
        if (trimmed.StartsWith('{') || trimmed.StartsWith('['))
            return ParseJson(xml);

        var document = XDocument.Parse(xml);
        var operators = new List<PlanOperator>();
        var statements = document
            .Descendants()
            .Where(element => element.Name.LocalName == "StmtSimple")
            .ToArray();
        if (statements.Length == 0)
        {
            // Preserve legacy/minimal ShowPlan diagnostics where no statement
            // container can establish a trustworthy statement/path identity.
            // These operators intentionally carry no provenance and cannot form
            // an exact artifact plan reference.
            var legacyOperators = document
                .Descendants()
                .Where(element => element.Name.LocalName == "RelOp")
                .Select(ParseOperator)
                .ToArray();
            return new ExecutionPlan(legacyOperators, 0);
        }

        for (var ordinal = 0; ordinal < statements.Length; ordinal++)
        {
            var queryPlan = statements[ordinal].Elements().FirstOrDefault(element => element.Name.LocalName == "QueryPlan");
            var root = queryPlan?.Elements().FirstOrDefault(element => element.Name.LocalName == "RelOp");
            if (root is null)
                continue;
            var cursor = 0;
            WalkRelOp(root, ordinal, "0", operators, ref cursor);
        }

        return new ExecutionPlan(operators, statements.Length);
    }

    private static ExecutionPlan ParseJson(string json)
    {
        using var document = JsonDocument.Parse(json, Postgres.PostgresBenchmark.PlanJsonOptions);
        var operators = new List<PlanOperator>();
        var statementCount = 0;
        if (document.RootElement.ValueKind == JsonValueKind.Array)
        {
            foreach (var element in document.RootElement.EnumerateArray())
            {
                if (!element.TryGetProperty("Plan", out var plan))
                    continue;
                var cursor = 0;
                WalkJson(plan, statementCount, "0", operators, ref cursor);
                statementCount++;
            }
        }
        else if (document.RootElement.TryGetProperty("Plan", out var plan))
        {
            var cursor = 0;
            WalkJson(plan, 0, "0", operators, ref cursor);
            statementCount = 1;
        }

        return new ExecutionPlan(operators, statementCount == 0 ? 1 : statementCount);
    }

    private static void WalkJson(JsonElement node, int statementOrdinal, string path, List<PlanOperator> operators, ref int cursor)
    {
        var physicalOp = node.TryGetProperty("Node Type", out var nodeType) && nodeType.ValueKind == JsonValueKind.String
            ? nodeType.GetString() ?? string.Empty
            : string.Empty;
        var relation = Postgres.PostgresPlanDistiller.QualifiedRelationName(
            JsonString(node, "Schema"),
            JsonString(node, "Relation Name"));
        var hasWarnings = node.TryGetProperty("Warnings", out _)
            || (node.TryGetProperty("Never Executed", out var neverExecuted) && neverExecuted.ValueKind == JsonValueKind.True);
        operators.Add(new PlanOperator(operators.Count + 1, physicalOp, relation, hasWarnings, false, false)
        {
            StatementOrdinal = statementOrdinal,
            NodePath = path,
            Cursor = cursor,
            Cardinality = ReadPostgresCardinality(node),
        });
        cursor++;
        if (node.TryGetProperty("Plans", out var plans) && plans.ValueKind == JsonValueKind.Array)
        {
            var index = 0;
            foreach (var child in plans.EnumerateArray())
            {
                WalkJson(child, statementOrdinal, path + "/" + index, operators, ref cursor);
                index++;
            }
        }
    }

    private static void WalkRelOp(XElement relOp, int statementOrdinal, string path, List<PlanOperator> operators, ref int cursor)
    {
        operators.Add(ParseOperator(relOp) with
        {
            StatementOrdinal = statementOrdinal,
            NodePath = path,
            Cursor = cursor,
        });
        cursor++;
        var index = 0;
        foreach (var child in DirectChildOperators(relOp))
        {
            WalkRelOp(child, statementOrdinal, path + "/" + index, operators, ref cursor);
            index++;
        }
    }

    private static IEnumerable<XElement> DirectChildOperators(XElement relOp)
    {
        foreach (var child in relOp.Elements())
        {
            if (child.Name.LocalName == "RelOp")
            {
                yield return child;
                continue;
            }

            foreach (var descendant in DirectChildOperators(child))
                yield return descendant;
        }
    }

    private static string? JsonString(JsonElement node, string name) =>
        node.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static PlanOperator ParseOperator(XElement relOp)
    {
        var ownedElements = OwnedElements(relOp).ToArray();
        var objectElement = ownedElements.FirstOrDefault(element => element.Name.LocalName == "Object");
        var objectName = objectElement is null
            ? null
            : Identifier(Attribute(objectElement, "Table"));

        return new PlanOperator(
            int.Parse(Attribute(relOp, "NodeId")!, NumberStyles.None, CultureInfo.InvariantCulture),
            Attribute(relOp, "PhysicalOp") ?? string.Empty,
            objectName,
            ownedElements.Any(element => element.Name.LocalName == "Warnings"),
            ownedElements.Any(element => element.Name.LocalName == "SpillToTempDb"),
            ownedElements.Any(IsImplicitConversion))
        {
            Cardinality = ReadSqlServerCardinality(relOp),
        };
    }

    private static OperatorCardinality? ReadPostgresCardinality(JsonElement node)
    {
        if (!node.TryGetProperty("Plan Rows", out var estimate) || estimate.ValueKind != JsonValueKind.Number
            || !estimate.TryGetDouble(out var estimatedRows) || !double.IsFinite(estimatedRows) || estimatedRows < 0
            || !node.TryGetProperty("Actual Rows", out var actual) || actual.ValueKind != JsonValueKind.Number
            || !actual.TryGetDouble(out var actualRows) || !double.IsFinite(actualRows) || actualRows < 0
            || !node.TryGetProperty("Actual Loops", out var loops) || loops.ValueKind != JsonValueKind.Number
            || !loops.TryGetInt64(out var executions) || executions <= 0)
            return null;

        return new OperatorCardinality(estimatedRows, actualRows, executions);
    }

    private static OperatorCardinality? ReadSqlServerCardinality(XElement relOp)
    {
        if (!double.TryParse(Attribute(relOp, "EstimateRows"), NumberStyles.Float, CultureInfo.InvariantCulture, out var estimate)
            || !double.IsFinite(estimate) || estimate < 0)
            return null;

        double rows = 0;
        long executions = 0;
        var activeThreads = 0;
        var counters = relOp.Elements().Where(element => element.Name.LocalName == "RunTimeInformation")
            .Elements().Where(element => element.Name.LocalName == "RunTimeCountersPerThread");
        foreach (var counter in counters)
        {
            if (!long.TryParse(Attribute(counter, "ActualRows"), NumberStyles.None, CultureInfo.InvariantCulture, out var threadRows)
                || !long.TryParse(Attribute(counter, "ActualExecutions"), NumberStyles.None, CultureInfo.InvariantCulture, out var threadExecutions)
                || (threadExecutions == 0 && threadRows != 0))
                return null;

            rows += threadRows;
            executions = Math.Max(executions, threadExecutions);
            if (threadExecutions > 0)
                activeThreads++;
        }

        // Worker counters cannot identify logical executions of a repeatedly executed parallel node.
        if (executions == 0 || (activeThreads > 1 && executions > 1))
            return null;

        return new OperatorCardinality(estimate, rows / executions, executions);
    }

    private static IEnumerable<XElement> OwnedElements(XElement relOp)
    {
        foreach (var child in relOp.Elements())
        {
            if (child.Name.LocalName == "RelOp")
            {
                continue;
            }

            yield return child;
            foreach (var descendant in OwnedElements(child))
            {
                yield return descendant;
            }
        }
    }

    private static bool IsImplicitConversion(XElement element) =>
        element.Name.LocalName == "PlanAffectingConvert"
        || element.Attributes().Any(attribute =>
            attribute.Value.Contains("CONVERT_IMPLICIT", StringComparison.OrdinalIgnoreCase));

    private static string? Attribute(XElement element, string localName) =>
        element.Attributes().FirstOrDefault(attribute => attribute.Name.LocalName == localName)?.Value;

    private static string? Identifier(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return value.Split('.', StringSplitOptions.RemoveEmptyEntries)[^1].Trim('[', ']');
    }
}