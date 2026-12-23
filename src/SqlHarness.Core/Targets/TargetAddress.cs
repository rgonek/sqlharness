using System.Text.RegularExpressions;

namespace SqlHarness.Core.Targets;

/// <summary>
/// Canonical target addresses. A template such as <c>uat/epic/{country}/{epic}</c> has a literal
/// environment as its first segment; every later segment is a literal or one whole <c>{var}</c>.
/// An address is a template with every variable replaced by its value.
/// </summary>
public static partial class TargetAddress
{
    public const int MaximumLength = 200;
    public const int MaximumEnvironmentLength = 64;
    private const int MaximumSuggestions = 3;

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9._-]*$", RegexOptions.CultureInvariant)]
    private static partial Regex LiteralPattern();

    [GeneratedRegex("^\\{([A-Za-z_][A-Za-z0-9_-]*)\\}$", RegexOptions.CultureInvariant)]
    private static partial Regex VariablePattern();

    public static bool IsEnvironmentName(string? value) =>
        value is { Length: > 0 and <= MaximumEnvironmentLength } && LiteralPattern().IsMatch(value);

    /// <summary>First segment of an address or template; null for a value without segments.</summary>
    public static string? EnvironmentOf(string? address) =>
        address?.IndexOf('/') is > 0 and var separator && IsEnvironmentName(address[..separator]) ? address[..separator] : null;

    /// <summary>Returns the reason a template is malformed, or null when it is valid.</summary>
    internal static string? TemplateError(string template)
    {
        var segments = template.Split('/');
        if (template.Length > MaximumLength || segments.Length < 2)
            return $"must have an environment and at least one more segment within {MaximumLength} characters";
        if (!IsEnvironmentName(segments[0]))
            return "must start with a literal environment name";
        var variables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var segment in segments.Skip(1))
        {
            if (VariableOf(segment) is { } variable)
            {
                if (!variables.Add(variable))
                    return $"repeats variable '{variable}'";
            }
            else if (!LiteralPattern().IsMatch(segment))
                return "has a segment that is neither a literal name nor one whole {variable}";
        }
        return null;
    }

    internal static IReadOnlyList<string> VariablesOf(string template) =>
        template.Split('/').Select(VariableOf).OfType<string>().ToArray();

    internal static string? VariableOf(string segment) =>
        VariablePattern().Match(segment) is { Success: true } match ? match.Groups[1].Value : null;

    /// <summary>Two templates with one shape could both claim an address, so a document may not hold both.</summary>
    internal static string ShapeOf(string template) =>
        string.Join('/', template.Split('/').Select(segment => VariableOf(segment) is null ? segment : "{}"));

    /// <summary>Fills a template. A name without variables is returned unchanged.</summary>
    public static string Format(string template, IReadOnlyDictionary<string, string>? vars)
    {
        ArgumentNullException.ThrowIfNull(template);
        if (vars is null || vars.Count == 0)
            return template;
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in vars)
            values[name] = value;
        return string.Join('/', template.Split('/').Select(segment =>
            VariableOf(segment) is { } variable && values.TryGetValue(variable, out var value) ? value : segment));
    }

    /// <summary>
    /// Picks the template whose shape matches the address. A literal segment beats a variable at the
    /// first difference, so the result never depends on document order. Values are not validated here.
    /// </summary>
    internal static bool TryMatch(
        string address, IEnumerable<string> templates, out string template, out IReadOnlyDictionary<string, string> vars)
    {
        template = string.Empty;
        vars = new Dictionary<string, string>();
        if (!IsWellFormed(address))
            return false;
        var segments = address.Split('/');
        string[]? best = null;
        foreach (var candidate in templates)
        {
            var parts = candidate.Split('/');
            if (parts.Length != segments.Length || parts.Length < 2)
                continue;
            var matches = true;
            for (var index = 0; matches && index < parts.Length; index++)
                matches = VariableOf(parts[index]) is not null || string.Equals(parts[index], segments[index], StringComparison.Ordinal);
            if (matches && (best is null || IsMoreSpecific(parts, best)))
            {
                best = parts;
                template = candidate;
            }
        }
        if (best is null)
            return false;

        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var index = 0; index < best.Length; index++)
            if (VariableOf(best[index]) is { } variable)
                values[variable] = segments[index];
        vars = values;
        return true;
    }

    /// <summary>Rejects blank segments, wildcards and braces, which could make one address read as several.</summary>
    internal static bool IsWellFormed(string? address)
    {
        if (string.IsNullOrEmpty(address) || address.Length > MaximumLength)
            return false;
        var segments = address.Split('/');
        return segments.Length >= 2 && segments.All(segment => segment.Length > 0) &&
            !address.Any(character => char.IsControl(character) || char.IsWhiteSpace(character) || character is '*' or '?' or '{' or '}' or '\\');
    }

    /// <summary>
    /// Closest known templates, only from the environment the caller named: a UAT typo must never
    /// be answered with a production address.
    /// </summary>
    public static IReadOnlyList<string> Suggest(string? address, IEnumerable<string> templates)
    {
        ArgumentNullException.ThrowIfNull(templates);
        if (EnvironmentOf(address) is not { } environment || address!.Length > MaximumLength)
            return [];
        var segments = address.Split('/');
        return templates
            .Where(template => string.Equals(EnvironmentOf(template), environment, StringComparison.OrdinalIgnoreCase))
            .Select(template => (template, distance: Distance(segments, template.Split('/'))))
            .OrderBy(item => item.distance)
            .ThenBy(item => item.template, StringComparer.Ordinal)
            .Take(MaximumSuggestions)
            .Select(item => item.template)
            .ToArray();
    }

    internal static string UnknownMessage(string? address, IEnumerable<string> templates)
    {
        var shown = address is null ? string.Empty : address.Length > MaximumLength ? address[..MaximumLength] : address;
        shown = new string(shown.Select(character => char.IsControl(character) ? '?' : character).ToArray());
        var suggestions = Suggest(address, templates);
        return suggestions.Count == 0
            ? $"Unknown target '{shown}'. List the configured targets to get exact addresses."
            : $"Unknown target '{shown}'. Close matches in the same environment: {string.Join(", ", suggestions)}.";
    }

    private static bool IsMoreSpecific(string[] candidate, string[] current)
    {
        for (var index = 0; index < candidate.Length; index++)
        {
            var candidateLiteral = VariableOf(candidate[index]) is null;
            if (candidateLiteral != (VariableOf(current[index]) is null))
                return candidateLiteral;
        }
        return false;
    }

    // A variable accepts whatever the caller typed there, so only literal differences count.
    private static int Distance(string[] address, string[] template)
    {
        var filled = template.Select((segment, index) =>
            VariableOf(segment) is not null && index < address.Length ? address[index] : segment);
        return Levenshtein(string.Join('/', address), string.Join('/', filled));
    }

    private static int Levenshtein(string left, string right)
    {
        var previous = Enumerable.Range(0, right.Length + 1).ToArray();
        for (var row = 1; row <= left.Length; row++)
        {
            var current = new int[right.Length + 1];
            current[0] = row;
            for (var column = 1; column <= right.Length; column++)
                current[column] = Math.Min(
                    Math.Min(previous[column], current[column - 1]) + 1,
                    previous[column - 1] + (char.ToUpperInvariant(left[row - 1]) == char.ToUpperInvariant(right[column - 1]) ? 0 : 1));
            previous = current;
        }
        return previous[right.Length];
    }
}

/// <summary>
/// A startup allowlist entry: an exact address or a glob. <c>*</c> matches within one segment and a
/// whole <c>**</c> segment matches any number of segments. The environment is always literal, so
/// exposing one environment can never expose another by accident.
/// </summary>
public sealed class TargetGlob
{
    private readonly string[] _segments;

    private TargetGlob(string text)
    {
        Text = text;
        _segments = text.Split('/');
    }

    public string Text { get; }

    public static TargetGlob Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > TargetAddress.MaximumLength)
            throw new SqlHarnessSafetyException("A target pattern must be a nonempty address or glob.");
        var segments = text.Split('/');
        if (segments.Length < 2 || !TargetAddress.IsEnvironmentName(segments[0]))
            throw new SqlHarnessSafetyException($"Target pattern '{text}' must start with a literal environment, for example 'uat/**'.");
        if (segments.Skip(1).Any(segment => segment.Length == 0 || (segment.Contains("**", StringComparison.Ordinal) && segment != "**") ||
                segment.Any(character => char.IsWhiteSpace(character) || char.IsControl(character) || character is '{' or '}' or '?' or '\\')))
            throw new SqlHarnessSafetyException($"Target pattern '{text}' is invalid. Use names, '*' within a segment, or '**' as a whole segment.");
        return new TargetGlob(text);
    }

    public bool Matches(string address)
    {
        ArgumentNullException.ThrowIfNull(address);
        return Match(_segments, address.Split('/'), 0, 0, static (pattern, segment) => SegmentMatches(pattern, segment));
    }

    /// <summary>True when some address of the template can match, so discovery lists what a call could reach.</summary>
    internal bool Overlaps(string template, IReadOnlyDictionary<string, string> rules)
    {
        return Match(_segments, template.Split('/'), 0, 0, (pattern, segment) =>
            TargetAddress.VariableOf(segment) is not { } variable
                ? SegmentMatches(pattern, segment)
                // A literal value can be checked against the rule. A partial wildcard is assumed reachable.
                : pattern.Contains('*') || !rules.TryGetValue(variable, out var rule) || TargetResolver.VariableMatches(rule, pattern));
    }

    private static bool Match(string[] pattern, string[] segments, int left, int right, Func<string, string, bool> segmentMatches)
    {
        if (left == pattern.Length)
            return right == segments.Length;
        if (pattern[left] == "**")
        {
            for (var next = right; next <= segments.Length; next++)
                if (Match(pattern, segments, left + 1, next, segmentMatches))
                    return true;
            return false;
        }
        return right < segments.Length && segmentMatches(pattern[left], segments[right]) &&
            Match(pattern, segments, left + 1, right + 1, segmentMatches);
    }

    private static bool SegmentMatches(string pattern, string segment)
    {
        var parts = pattern.Split('*');
        if (parts.Length == 1)
            return string.Equals(pattern, segment, StringComparison.Ordinal);
        if (segment.Length < parts[0].Length + parts[^1].Length ||
            !segment.StartsWith(parts[0], StringComparison.Ordinal) || !segment.EndsWith(parts[^1], StringComparison.Ordinal))
            return false;
        var position = parts[0].Length;
        var end = segment.Length - parts[^1].Length;
        foreach (var part in parts[1..^1])
        {
            var found = segment.IndexOf(part, position, end - position, StringComparison.Ordinal);
            if (found < 0)
                return false;
            position = found + part.Length;
        }
        return true;
    }
}