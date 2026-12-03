using System.Text.RegularExpressions;

namespace Auction.UnitTests;

/// <summary>
/// The parts of the adapted Power of 10 rules that text alone can show (ADR-0007): no goto, no loop without a
/// visible bound in its header, no unsafe code, no dynamic, no conditional compilation, and no warning
/// suppression without a reason beside it.
/// </summary>
public sealed class CodeRulesTests
{
    private static readonly TimeSpan MatchTimeout = TimeSpan.FromSeconds(1);

    [Theory]
    [InlineData("goto", @"\bgoto\b")]
    [InlineData("while (true)", @"\bwhile\s*\(\s*true\s*\)")]
    [InlineData("for (;;)", @"\bfor\s*\(\s*;\s*;\s*\)")]
    [InlineData("unsafe", @"\bunsafe\b")]
    [InlineData("dynamic", @"\bdynamic\b")]
    [InlineData("#if or #define", @"^\s*#\s*(if|define)\b")]
    public void No_source_file_uses_a_forbidden_construct(string construct, string pattern)
    {
        var rule = new Regex(pattern, RegexOptions.Multiline | RegexOptions.CultureInvariant, MatchTimeout);

        var found = SourceScan.SourceFiles()
            .SelectMany(path => Matches(path, rule))
            .ToList();

        Assert.True(found.Count == 0, $"`{construct}` is not allowed (ADR-0007):\n{string.Join('\n', found)}");
    }

    [Fact]
    public void Every_warning_suppression_has_a_justification()
    {
        var suppression = new Regex(@"#pragma\s+warning\s+disable|\[SuppressMessage\(", RegexOptions.CultureInvariant, MatchTimeout);

        var unjustified = new List<string>();
        foreach (var path in SourceScan.SourceFiles())
        {
            var lines = File.ReadAllLines(path);
            for (var i = 0; i < lines.Length; i++)
            {
                var justified = lines[i].Contains("//", StringComparison.Ordinal) || (i > 0 && lines[i - 1].TrimStart().StartsWith("//", StringComparison.Ordinal));
                if (suppression.IsMatch(lines[i]) && !justified)
                {
                    unjustified.Add($"{SourceScan.Relative(path)}:{i + 1}");
                }
            }
        }

        Assert.True(unjustified.Count == 0, $"A suppression needs a `//` reason on its line or the line above:\n{string.Join('\n', unjustified)}");
    }

    [Fact]
    public void The_scan_covers_hand_written_files_that_mention_generated_code()
    {
        var files = SourceScan.SourceFiles();

        Assert.Contains(files, path => path.EndsWith("SourceScan.cs", StringComparison.Ordinal));
        Assert.DoesNotContain(files, path => path.EndsWith("ModelSnapshot.cs", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("// while (true)")]
    [InlineData("/* unsafe */ var x = 1;")]
    [InlineData("var csp = \"style-src 'unsafe-inline'\";")]
    [InlineData("var s = @\"goto \"\"dynamic\"\"\";")]
    [InlineData("var s = \"\"\"\n  while (true)\n  \"\"\";")]
    [InlineData("var c = '\"'; var d = \"unsafe\";")]
    public void Stripping_blanks_comments_and_literals(string code)
    {
        var stripped = SourceScan.StripCommentsAndStrings(code);

        Assert.Equal(code.Length, stripped.Length);
        Assert.DoesNotMatch(@"\b(while|unsafe|goto|dynamic)\b", stripped);
    }

    [Fact]
    public void Stripping_keeps_code_and_line_breaks()
    {
        const string code = "// note\nwhile (true) { var s = \"x\"; }\n";

        var stripped = SourceScan.StripCommentsAndStrings(code);

        Assert.Contains("while (true)", stripped, StringComparison.Ordinal);
        Assert.Equal(code.Split('\n').Length, stripped.Split('\n').Length);
    }

    private static IEnumerable<string> Matches(string path, Regex rule)
    {
        var code = SourceScan.StripCommentsAndStrings(File.ReadAllText(path));
        foreach (Match match in rule.Matches(code))
        {
            var line = 1 + code.AsSpan(0, match.Index).Count('\n');
            yield return $"{SourceScan.Relative(path)}:{line}";
        }
    }
}
