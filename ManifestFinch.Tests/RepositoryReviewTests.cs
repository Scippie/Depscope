using System.Text;
using System.Text.Json;
using ManifestFinch.Core.Models;
using ManifestFinch.Core.Review;
using ManifestFinch.Desktop.Services;
using Xunit;

namespace ManifestFinch.Tests;

public sealed class RepositoryReviewTests
{
    private static readonly DateOnly Today = new(2026, 12, 1);
    private static readonly DateTimeOffset ScanTime = new(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);
    private const string ApiPath = "src/Api.csproj";
    private const string WorkflowPath = ".github/workflows/ci.yml";
    private static readonly SnapshotAdvisory Finding =
        new("GHSA-example", VulnerabilitySeverity.High, "Example", "1.0.0", "1.1.0", "https://osv.dev/vulnerability/GHSA-example");

    [Fact]
    public void ComparisonTracksVersionsAndDoesNotResolveAdvisoriesWhenChecksAreOffline()
    {
        var baseline = Snapshot(Dependency("Example", "1.0.0", [Finding]), Dependency("Removed", "2.0.0"));
        var current = Snapshot(Dependency("Example", "1.1.0") with { AdvisoryCoverage = AdvisoryCoverage.NotChecked },
            Dependency("Added", "3.0.0"));

        var comparison = RepositoryComparison.Compare(baseline, current);
        Assert.Contains(comparison.Dependencies, change => change is { Package: "Example", Kind: DependencyChangeKind.Changed });
        Assert.Contains(comparison.Dependencies, change => change is { Package: "Removed", Kind: DependencyChangeKind.Removed });
        Assert.Contains(comparison.Dependencies, change => change is { Package: "Added", Kind: DependencyChangeKind.Added });
        Assert.Equal(AdvisoryChangeKind.UnverifiedResolution, Assert.Single(comparison.Advisories).Kind);

        var checkedScan = Snapshot(Dependency("Example", "1.1.0"));
        Assert.Equal(AdvisoryChangeKind.Resolved,
            Assert.Single(RepositoryComparison.Compare(baseline, checkedScan).Advisories).Kind);
    }

    [Fact]
    public void MissingProjectCoverageDoesNotTurnAProjectIntoAConfirmedRemoval()
    {
        var baseline = Snapshot(Dependency("Example", "1.0.0", [Finding]));
        var excluded = baseline with { Projects = [], CoverageGaps = ["Excluded from the watchlist: " + ApiPath] };
        var comparison = RepositoryComparison.Compare(baseline, excluded);

        Assert.Equal(DependencyChangeKind.Unverified, Assert.Single(comparison.Dependencies).Kind);
        Assert.Equal(AdvisoryChangeKind.UnverifiedResolution, Assert.Single(comparison.Advisories).Kind);
    }

    [Fact]
    public void PolicyAppliesExactExceptionsThroughTheirExpiryAndRequiresAdvisoryCoverage()
    {
        var baseline = Snapshot(Dependency("Example", "1.0.0"));
        var current = Snapshot(Dependency("Example", "1.0.0", [Finding])) with
        {
            Projects =
            [
                new(ApiPath, Ecosystem.DotNet, null, [Dependency("Example", "1.0.0", [Finding])]),
                new(WorkflowPath, Ecosystem.GitHubActions, null,
                    [new("actions/checkout", Ecosystem.GitHubActions, "v6", null, null, false, AdvisoryCoverage.NotApplicable, [])])
            ]
        };
        var policy = new RepositoryPolicy(1, VulnerabilitySeverity.High, RequireFullActionShas: true,
            Exceptions:
            [
                new(ReviewRule.NewAdvisory, ApiPath, Finding.Id, "Patch approved for the next sprint", Today),
                new(ReviewRule.UnpinnedAction, WorkflowPath, "actions/checkout", "Waiting on workflow review", Today.AddDays(1))
            ]);
        var diff = RepositoryComparison.Compare(baseline, current);

        var passing = PolicyEvaluation.Evaluate(policy, current, baseline, diff, Today);
        Assert.Equal(PolicyStatus.Passed, passing.Status);
        Assert.Equal(2, passing.Findings.Length);
        Assert.All(passing.Findings, finding => Assert.NotNull(finding.ActiveException));

        var expired = PolicyEvaluation.Evaluate(policy, current, baseline, diff, Today.AddDays(1));
        Assert.Equal(PolicyStatus.Violations, expired.Status);
        Assert.Null(Assert.Single(expired.Findings, finding => finding.Rule == ReviewRule.NewAdvisory).ActiveException);
        Assert.Equal(PolicyStatus.Incomplete, PolicyEvaluation.Evaluate(policy, current, null, null, Today).Status);
    }

    [Theory]
    [InlineData("""{"schemaVersion":2,"requireFullActionShas":true}""")]
    [InlineData("""{"schemaVersion":1,"blockNewAdvisoriesAt":"notChecked"}""")]
    [InlineData("""{"schemaVersion":1,"requireFullActionShas":true,"exceptions":[{"rule":"unpinnedAction","projectPath":"../ci.yml","subject":"actions/checkout","reason":"test","expiresOn":"2026-12-01"}]}""")]
    public void PolicyRejectsUnsupportedSchemaAndUnsafeExceptions(string json)
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(json));
        Assert.Throws<InvalidDataException>(() => RepositoryPolicy.Parse(stream));
    }

    [Fact]
    public async Task TeamReviewPersistsBaselineAndExportsCoverageChangesAndPolicyResults()
    {
        var ct = TestContext.Current.CancellationToken;
        var temp = Directory.CreateTempSubdirectory("ManifestFinch-review-");
        try
        {
            var root = temp.CreateSubdirectory("repo").FullName;
            var settingsPath = Path.Combine(temp.FullName, "settings", "settings.json");
            var service = new RepositoryReviewService(settingsPath);
            await File.WriteAllTextAsync(Path.Combine(root, RepositoryPolicy.FileName), """
                {"schemaVersion":1,"blockNewAdvisoriesAt":"high"}
                """, ct);
            var baseline = Snapshot(Dependency("Example", "1.0.0"));
            await service.SaveBaselineAsync(root, baseline, overwrite: false, ct);

            var current = Snapshot(Dependency("Example", "1.0.1", [Finding])) with
            {
                Repository = "<team>",
                ScannedAtUtc = ScanTime.AddHours(1)
            };
            service = new RepositoryReviewService(settingsPath);
            await Assert.ThrowsAnyAsync<IOException>(() => service.SaveBaselineAsync(root, current, overwrite: false, ct));
            var review = await service.EvaluateAsync(root, current, Today, ct);
            Assert.Equal(ScanTime, review.BaselineScannedAtUtc);
            Assert.Equal(PolicyStatus.Violations, review.Policy.Status);
            Assert.Equal(AdvisoryChangeKind.New, Assert.Single(review.Comparison!.Advisories).Kind);
            Assert.Equal(DependencyChangeKind.Changed, Assert.Single(review.Comparison.Dependencies).Kind);
            Assert.False(Directory.Exists(Path.Combine(root, "Baselines")));
            Assert.Single(Directory.GetFiles(Path.Combine(temp.FullName, "settings", "Baselines"), "*.json"));

            var htmlPath = Path.Combine(temp.FullName, "review.html");
            var jsonPath = Path.Combine(temp.FullName, "review.json");
            await RepositoryReviewService.ExportAsync(htmlPath, review, json: false, ct);
            await RepositoryReviewService.ExportAsync(jsonPath, review, json: true, ct);
            var html = await File.ReadAllTextAsync(htmlPath, ct);
            Assert.Contains("&lt;team&gt;", html);
            Assert.Contains("GHSA-example", html);
            Assert.DoesNotContain(root, html);
            using var json = JsonDocument.Parse(await File.ReadAllTextAsync(jsonPath, ct));
            Assert.Equal(1, json.RootElement.GetProperty("schemaVersion").GetInt32());
            Assert.Equal("violations", json.RootElement.GetProperty("policy").GetProperty("status").GetString());
            Assert.Equal(ApiPath, json.RootElement.GetProperty("current").GetProperty("projects")[0].GetProperty("path").GetString());
            Assert.DoesNotContain(root, json.RootElement.GetRawText());
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    private static SnapshotDependency Dependency(string name, string version, SnapshotAdvisory[]? advisories = null) =>
        new(name, Ecosystem.DotNet, version, version, null, false, AdvisoryCoverage.Checked, advisories ?? []);

    private static RepositorySnapshot Snapshot(params SnapshotDependency[] packages) =>
        new(1, "repo", ScanTime, [new(ApiPath, Ecosystem.DotNet, null, packages)], []);
}
