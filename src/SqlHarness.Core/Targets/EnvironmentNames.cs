using System.Text.RegularExpressions;

namespace SqlHarness.Core.Targets;

/// <summary>
/// Recognizes conventional environment names. Text is compared word by word and without case: '-', '_',
/// '.', digits and every other non-letter end a word, so prod-eu, prod1 and Pre-Prod all contain prod.
/// </summary>
internal static partial class EnvironmentNames
{
    private static readonly HashSet<string> Protected = new(StringComparer.OrdinalIgnoreCase)
    {
        "prod", "prd", "production", "live", "staging", "stage", "stg", "preprod",
    };

    internal static readonly IReadOnlySet<string> All = new HashSet<string>(Protected, StringComparer.OrdinalIgnoreCase)
    {
        "dev", "development", "test", "tst", "testing", "qa", "sit", "uat", "int", "integration", "sandbox", "demo",
    };

    [GeneratedRegex("[A-Za-z]+", RegexOptions.CultureInvariant)]
    private static partial Regex Word();

    // Rule syntax that is not literal text: negative lookaround, group names, escapes and character classes.
    [GeneratedRegex(@"\(\?<?![^()]*\)|\(\?(?:<[A-Za-z_]\w*>|'\w+')|\\(?:[A-Za-z](?:\{[^}]*\})?|[^A-Za-z])|\[(?<class>[^\]]*)\]", RegexOptions.CultureInvariant)]
    private static partial Regex RuleSyntax();

    /// <summary>A name that suggests production or staging, where writes need extra care.</summary>
    internal static bool LooksProtected(string? name) => name is not null && Words(name).Any(Protected.Contains);

    /// <summary>The literal text of a variable rule names at least one environment.</summary>
    internal static bool RuleNames(string rule) => Words(RuleSyntax().Replace(rule, match =>
        // [Uu] is one letter in either case; any other class is a pattern, not text.
        match.Groups["class"] is { Success: true, Length: 2 } letters && char.ToUpperInvariant(letters.Value[0]) == char.ToUpperInvariant(letters.Value[1])
            ? letters.Value[..1]
            : " ")).Any(All.Contains);

    private static IEnumerable<string> Words(string text) => Word().Matches(text).Select(match => match.Value);
}