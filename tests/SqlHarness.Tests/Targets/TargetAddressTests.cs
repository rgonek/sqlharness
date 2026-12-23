using SqlHarness.Core;
using SqlHarness.Core.Targets;

namespace SqlHarness.Tests.Targets;

public sealed class TargetAddressTests
{
    private static readonly string[] Templates = ["uat/epic/{country}/{epic}", "uat/epic/pl/master", "uat/logs", "prod/logs", "prod/epic/{country}/{epic}"];

    [Fact]
    public void Literal_template_beats_a_variable_one()
    {
        Assert.True(TargetAddress.TryMatch("uat/epic/pl/master", Templates, out var literal, out var none));
        Assert.Equal("uat/epic/pl/master", literal);
        Assert.Empty(none);

        Assert.True(TargetAddress.TryMatch("uat/epic/pl/1234", Templates, out var template, out var vars));
        Assert.Equal("uat/epic/{country}/{epic}", template);
        Assert.Equal("pl", vars["country"]);
        Assert.Equal("1234", vars["epic"]);
        Assert.Equal("uat/epic/pl/1234", TargetAddress.Format(template, vars));
    }

    [Theory]
    [InlineData("UAT/logs")]
    [InlineData("uat/logs/")]
    [InlineData("uat/*")]
    [InlineData("uat/epic/{country}/1234")]
    [InlineData("uat/epic/p l/1234")]
    [InlineData("logs")]
    public void Malformed_or_unknown_addresses_do_not_match(string address) =>
        Assert.False(TargetAddress.TryMatch(address, Templates, out _, out _));

    [Theory]
    [InlineData("uat/log")]
    [InlineData("uat/epic/pl")]
    [InlineData("UAT/logs")]
    public void Suggestions_stay_in_the_environment_of_the_caller(string address)
    {
        var suggestions = TargetAddress.Suggest(address, Templates);

        Assert.NotEmpty(suggestions);
        Assert.All(suggestions, suggestion => Assert.StartsWith("uat/", suggestion, StringComparison.Ordinal));
        Assert.DoesNotContain("prod", TargetAddress.UnknownMessage(address, Templates), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("logs")]
    [InlineData("staging/logs")]
    [InlineData("")]
    public void An_unknown_environment_gets_no_suggestions(string address)
    {
        Assert.Empty(TargetAddress.Suggest(address, Templates));
        Assert.DoesNotContain("prod", TargetAddress.UnknownMessage(address, Templates), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("uat/**", "uat/logs", true)]
    [InlineData("uat/**", "uat/epic/pl/1234", true)]
    [InlineData("uat/**", "prod/logs", false)]
    [InlineData("uat/*", "uat/epic/pl/1234", false)]
    [InlineData("uat/epic/pl/*", "uat/epic/pl/1234", true)]
    [InlineData("uat/epic/pl/12*", "uat/epic/pl/1234", true)]
    [InlineData("uat/epic/pl/12*", "uat/epic/pl/2234", false)]
    [InlineData("uat/**/1234", "uat/epic/pl/1234", true)]
    [InlineData("prod/logs", "prod/logs", true)]
    [InlineData("prod/logs", "prod/logs2", false)]
    public void Glob_matches_whole_addresses(string pattern, string address, bool expected) =>
        Assert.Equal(expected, TargetGlob.Parse(pattern).Matches(address));

    [Theory]
    [InlineData("**")]
    [InlineData("*/logs")]
    [InlineData("u*/logs")]
    [InlineData("uat")]
    [InlineData("uat/")]
    [InlineData("uat/a**")]
    [InlineData("uat/{country}")]
    [InlineData(" ")]
    public void Glob_must_start_with_a_literal_environment(string pattern) =>
        Assert.Throws<SqlHarnessSafetyException>(() => TargetGlob.Parse(pattern));

    [Theory]
    [InlineData("uat/epic/pl/*", true)]
    [InlineData("uat/epic/de/*", false)]
    [InlineData("uat/epic/**", true)]
    [InlineData("prod/**", false)]
    public void Overlap_checks_literal_values_against_the_variable_rule(string pattern, bool expected) =>
        Assert.Equal(expected, TargetGlob.Parse(pattern).Overlaps(
            "uat/epic/{country}/{epic}", new Dictionary<string, string> { ["country"] = "pl|ro", ["epic"] = "[0-9]{4}" }));

    [Fact]
    public void A_value_with_a_separator_cannot_reach_a_target()
    {
        var profiles = new Dictionary<string, TargetProfile>
        {
            ["uat/{a}"] = new("s", "d", new Dictionary<string, string> { ["a"] = ".*" }, "integrated"),
        };

        Assert.Throws<SqlHarnessSafetyException>(() =>
            TargetResolver.Resolve(new SqlTargetRequest("uat/{a}", new Dictionary<string, string> { ["a"] = "x/y" }), profiles));
        Assert.Throws<UnknownTargetException>(() =>
            TargetResolver.Resolve(new SqlTargetRequest("uat/x/y", new Dictionary<string, string>()), profiles));
    }
}