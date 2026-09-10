using System.Text.RegularExpressions;
using Xunit;

namespace BTCPayServer.Plugins.DepixApp.Tests;

/// <summary>
/// The release job holds write access to this repository and produces the .btcpay
/// that merchants upload by hand into a BTCPay Server, where it runs with the
/// server's data protection keys. An action referenced by a moving tag can be
/// repointed by whoever controls it, so every action is pinned to a commit and the
/// release carries a checksum the merchant can compare before uploading.
/// </summary>
public class WorkflowSupplyChainTests
{
    private static readonly Regex UsesLine =
        new(@"^[ ]*(?:-[ ]+)?uses:[ ]*(?<ref>[^\s#]+)[ ]*(?<comment>#[^\n]*)?$", RegexOptions.Multiline);

    private static readonly Regex CommitPin = new(@"^[^@]+@[0-9a-f]{40}$");

    [Fact]
    public void Every_action_is_pinned_to_a_commit()
    {
        foreach (var workflow in WorkflowFiles())
        {
            var name = Path.GetFileName(workflow);
            var text = File.ReadAllText(workflow);
            var uses = UsesLine.Matches(text);

            // A `uses:` this regex cannot read would be skipped rather than checked, so
            // the count is what makes the test say "every action" instead of "every
            // action I happened to parse".
            Assert.True(
                uses.Count == text.Split("uses:").Length - 1,
                $"{name} has a uses: this test could not parse; every action reference must be checked.");

            foreach (Match use in uses)
            {
                var reference = use.Groups["ref"].Value;
                if (reference.StartsWith("./"))
                    continue;

                Assert.True(
                    CommitPin.IsMatch(reference),
                    $"{name} uses {reference}; pin it to a full commit SHA.");
                Assert.Matches(@"^#[ ]*v\d", use.Groups["comment"].Value);
            }
        }
    }

    [Fact]
    public void Release_publishes_a_checksum_next_to_the_plugin()
    {
        var release = File.ReadAllText(Path.Combine(WorkflowDirectory(), "release.yml"));

        Assert.Matches(@"sha256sum[^\n]*>[ ]*SHA256SUMS", release);
        Assert.Contains("SHA256SUMS", GitHubReleaseStep(release));
    }

    private static string GitHubReleaseStep(string workflow)
    {
        var steps = Regex.Split(workflow, @"(?=^[ ]*-[ ]+name:)", RegexOptions.Multiline);
        var step = Assert.Single(steps, s => s.Contains("softprops/action-gh-release"));

        return step;
    }

    private static IEnumerable<string> WorkflowFiles()
    {
        var directory = WorkflowDirectory();

        return Directory.EnumerateFiles(directory, "*.yml")
            .Concat(Directory.EnumerateFiles(directory, "*.yaml"));
    }

    private static string WorkflowDirectory()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            var workflows = Path.Combine(directory.FullName, ".github", "workflows");
            if (Directory.Exists(workflows))
                return workflows;

            directory = directory.Parent;
        }

        throw new DirectoryNotFoundException("Could not find .github/workflows above the test assembly.");
    }
}
