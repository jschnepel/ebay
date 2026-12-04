using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace Auction.UnitTests.Deploy;

/// <summary>
/// The delivery files agree (ADR-0006): CI publishes exactly the images the host pulls, the operator console among
/// them, and the release runs the model image built from the Modelfile in this commit.
/// </summary>
public sealed partial class ReleaseFilesTests
{
    [Fact]
    public void Ci_publishes_exactly_the_site_images_the_host_needs_and_the_console_it_pulls_when_it_can()
    {
        var published = Names(PublishMatrix().Match(Read(".github/workflows/ci.yml")).Groups[1].Value, ',');
        var deploy = Read("deploy/deploy.sh");
        var site = Names(DeployImages().Match(deploy).Groups[1].Value, ' ');

        // A console image that isn't there (say, a package still private) must not stop the site deploying.
        Assert.DoesNotContain("ops", site);
        Assert.Contains("auction-ops:sha-", ConsoleImage().Match(deploy).Value, StringComparison.Ordinal);
        Assert.Equal(published.Order(), site.Append("ops").Order());
    }

    [Fact]
    public void The_release_runs_the_model_image_built_from_the_current_Modelfile()
    {
        var tag = "modelfile-" + Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(Path.Combine(SourceScan.RepoRoot(), "deploy", "ollama", "Modelfile"))))[..12];

        Assert.Contains($"auction-ollama:{tag}", Read("deploy/compose.release.yaml"), StringComparison.Ordinal);
    }

    [Fact]
    public void The_release_runs_the_published_console()
    {
        Assert.Matches(@"(?m)^  ops:\s*\n\s*<<: \*release\s*\n\s*image: .*/auction-ops:", Read("deploy/compose.release.yaml"));
    }

    [Fact]
    public void The_release_runs_the_admin_assistant_from_the_published_console_image()
    {
        Assert.Matches(@"(?m)^  assistant:\s*\n\s*<<: \*release\s*\n\s*image: .*/auction-ops:", Read("deploy/compose.release.yaml"));
    }

    [Fact]
    public void A_deploy_starts_the_assistant_only_when_enabled_and_after_the_site_is_live()
    {
        var deploy = Read("deploy/deploy.sh");
        var live = deploy.IndexOf("log \"live: $target\"", StringComparison.Ordinal);
        var assistant = deploy.IndexOf("start_assistant \"$target\"", StringComparison.Ordinal);

        Assert.Contains("ASSISTANT_ENABLED=true", deploy, StringComparison.Ordinal);
        Assert.InRange(assistant, live + 1, int.MaxValue);
    }

    private static string Read(string relative) => File.ReadAllText(Path.Combine(SourceScan.RepoRoot(), relative)).ReplaceLineEndings("\n");

    private static string[] Names(string list, char separator) =>
        list.Split(separator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    [GeneratedRegex(@"image: \[([a-z, ]+)\]")]
    private static partial Regex PublishMatrix();

    [GeneratedRegex(@"for name in ([a-z ]+); do")]
    private static partial Regex DeployImages();

    [GeneratedRegex(@"console_image\(\) \{[^}]*\}")]
    private static partial Regex ConsoleImage();
}
