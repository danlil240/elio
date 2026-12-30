using System.Text;
using System.Text.RegularExpressions;
using Elio.UI.Terminal;
using Elio.Terminal;

namespace Elio.Tests;

public sealed class HighlightSchemeTests
{
    private static HighlightScheme Parse(string json) => HighlightSchemes.Parse("Web API.json", Encoding.UTF8.GetBytes(json));

    [Fact]
    public void TheNameIsOptionalAndOnlyAMissingListUsesTheRulesInSettings()
    {
        HighlightScheme inherited = Parse("""{"name":"  Service logs  "}""");
        Assert.Equal("Service logs", inherited.Name);
        Assert.Equal("Web API.json", inherited.FileName);
        Assert.Null(inherited.Rules);

        HighlightScheme empty = Parse("""{"rules":[]}""");
        Assert.Equal("Web API", empty.Name);
        Assert.Empty(empty.Rules!);
    }

    [Fact]
    public void KeywordsAreLiteralAndRulesStayInFileOrder()
    {
        var rules = Parse("""
            {
              "rules": [
                { "keyword": "api[1].", "color": "#000000" },
                { "regex": "\\bHTTP 5\\d\\d\\b", "color": "#aBcDeF", "caseSensitive": true }
              ]
            }
            """).Rules!;
        Assert.Equal(0u, rules[0].Color);
        Assert.Matches(rules[0].Pattern, "API[1].");
        Assert.DoesNotMatch(rules[0].Pattern, "api1x");
        Assert.Equal(0xABCDEFu, rules[1].Color);
        Assert.Matches(rules[1].Pattern, "HTTP 503");
        Assert.DoesNotMatch(rules[1].Pattern, "http 503");
        Assert.All(rules, rule =>
        {
            Assert.True(rule.Pattern.Options.HasFlag(RegexOptions.NonBacktracking));
            Assert.NotEqual(Regex.InfiniteMatchTimeout, rule.Pattern.MatchTimeout);
        });
    }

    [Theory]
    [InlineData("""{"regex":"(","color":"#000000"}""")]
    [InlineData("""{"regex":"(?=x)","color":"#000000"}""")]
    [InlineData("""{"regex":"x","keyword":"x","color":"#000000"}""")]
    [InlineData("""{"keyword":"x","color":"#12345"}""")]
    [InlineData("""{"keyword":" ","color":"#000000"}""")]
    [InlineData("""{"keyword":"x","color":"#000000","caseSensitive":1}""")]
    [InlineData("""{"keyword":"x","color":"#000000","caseSensitiv":true}""")]
    public void ABadRuleRejectsTheFileAndGivesItsPosition(string rule)
    {
        string json = """{"rules":[{"keyword":"ok","color":"#112233"},""" + rule + "]}";
        InvalidDataException problem = Assert.Throws<InvalidDataException>(() => Parse(json));
        Assert.Contains("2", problem.Message);
    }

    [Fact]
    public void SchemeColorsResolveBeforeThemeColors()
    {
        var scheme = Parse("""{"success":"#62E5CC","rules":[{"keyword":"201","color":"success"}]}""");
        Assert.Equal(0x62E5CCu, Assert.Single(scheme.Resolve(TerminalTheme.Default)!).Color);
        Assert.Throws<InvalidDataException>(() => Parse("""{"error":"invalid","rules":[]}"""));
    }

    [Fact]
    public void OnlyNamedColorsFollowTheTheme()
    {
        var scheme = Parse("""
            { "rules": [
              { "keyword":"one", "color":"red" },
              { "keyword":"two", "color":"brightYellow" },
              { "keyword":"three", "color":"#F7768E" }
            ] }
            """);
        var dark = scheme.Resolve(TerminalTheme.Default)!;
        var light = scheme.Resolve(TerminalTheme.Named("Elio Light"))!;
        Assert.Same(dark[0].Pattern, light[0].Pattern);
        Assert.Equal(0xF7768Eu, dark[0].Color);
        Assert.Equal(0xCF222Eu, light[0].Color);
        Assert.Equal(0x633C01u, light[1].Color);
        Assert.Equal(dark[2].Color, light[2].Color);
        var sameRed = TerminalTheme.Default with { Background = dark[0].Color };
        Assert.Equal(sameRed.Foreground, scheme.Resolve(sameRed)![0].Color);
        Assert.Equal(dark[2].Color, scheme.Resolve(sameRed)![2].Color);
        Assert.Throws<InvalidDataException>(() => Parse("""{"rules":[{"keyword":"x","color":"unknown"}]}"""));
    }

    [Fact]
    public void MalformedOrOversizedFilesAreRejected()
    {
        Assert.Throws<InvalidDataException>(() => Parse("""{"rules":null}"""));
        Assert.Throws<InvalidDataException>(() => Parse("""{"rules":[],"rules":[]}"""));
        Assert.Throws<InvalidDataException>(() => Parse("""{"name":"example","ruls":[]}"""));
        Assert.Throws<InvalidDataException>(() => Parse("""{"name":"a\nb"}"""));
        string longPattern = new('x', 513);
        Assert.Throws<InvalidDataException>(() => Parse($$"""{"rules":[{"keyword":"{{longPattern}}","color":"#123456"}]}"""));
        string rule = """{"keyword":"x","color":"#123456"}""";
        Assert.Throws<InvalidDataException>(() => Parse("""{"rules":[""" + string.Join(',', Enumerable.Repeat(rule, 129)) + "]}"));
        Assert.Throws<InvalidDataException>(() => Parse("""{"rules":[]}""" + new string(' ', HighlightSchemes.MaxBytes)));
    }

    [Theory]
    [InlineData("../escape.json")]
    [InlineData(@"..\escape.json")]
    [InlineData("a:b.json")]
    [InlineData(".json")]
    [InlineData("file.json.bak")]
    public void AChoiceMustBeAFileInTheSchemesFolder(string name) =>
        Assert.Throws<InvalidDataException>(() => HighlightSchemes.CheckName(name));

    [Fact]
    public void ListingAndReloadingPickUpFilesEditedOutsideElio()
    {
        DirectoryInfo folder = Directory.CreateTempSubdirectory("elio-highlights-");
        try
        {
            string path = Path.Combine(folder.FullName, "Web API.json");
            File.WriteAllText(path, """{"name":"First"}""", Encoding.UTF8);
            File.WriteAllText(path + ".bak", "");
            File.WriteAllText(Path.Combine(folder.FullName, "build.JSON"), "");
            Assert.Equal(new[] { "build.JSON", "Web API.json" }, HighlightSchemes.Files(folder.FullName));
            Assert.Equal("First", HighlightSchemes.Read(folder.FullName, "Web API.json").Name);
            File.WriteAllText(path, """{"name":"Second"}""");
            Assert.Equal("Second", HighlightSchemes.Read(folder.FullName, "Web API.json").Name);
        }
        finally { folder.Delete(recursive: true); }
    }
}
