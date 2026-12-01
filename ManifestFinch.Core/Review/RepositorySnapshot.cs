using System.Text.Json.Serialization;
using ManifestFinch.Core.Models;

namespace ManifestFinch.Core.Review;

public enum AdvisoryCoverage
{
    NotApplicable,
    NotChecked,
    Incomplete,
    Checked
}

public sealed record SnapshotAdvisory(
    string Id, VulnerabilitySeverity Severity, string AffectedPackage, string? AffectedVersion,
    string? FixedVersion, string? Url);

public sealed record SnapshotDependency(
    string Name, Ecosystem Ecosystem, string DeclaredVersion, string? InstalledVersion, string? LatestVersion,
    bool IsShaPinned, AdvisoryCoverage AdvisoryCoverage, SnapshotAdvisory[] Advisories);

public sealed record SnapshotProject(
    string Path, Ecosystem Ecosystem, string? ScanIssue, SnapshotDependency[] Dependencies);

public sealed record RepositorySnapshot(
    int SchemaVersion, string Repository, DateTimeOffset ScannedAtUtc,
    SnapshotProject[] Projects, string[] CoverageGaps)
{
    public const int CurrentSchemaVersion = 1;

    [JsonIgnore]
    public bool HasProjectCoverage =>
        Projects.Length > 0 && CoverageGaps.Length == 0 && Projects.All(project => project.ScanIssue is null);

    [JsonIgnore]
    public bool HasAdvisoryCoverage =>
        HasProjectCoverage && Projects.SelectMany(project => project.Dependencies)
            .All(dependency => dependency.AdvisoryCoverage is AdvisoryCoverage.Checked or AdvisoryCoverage.NotApplicable);

    public static RepositorySnapshot Capture(
        string repository,
        string root,
        DateTimeOffset scannedAtUtc,
        IEnumerable<ProjectInfo> projects,
        IEnumerable<string> coverageGaps)
    {
        var gaps = coverageGaps.ToList();
        var captured = new List<SnapshotProject>();
        foreach (var project in projects)
        {
            var path = string.IsNullOrEmpty(project.Path) ? project.Name : Path.GetRelativePath(root, project.Path);
            path = NormalizePath(path);
            if (!RepositoryPolicy.IsRepositoryPath(path))
            {
                gaps.Add("A discovered project has no portable repository-relative path.");
                continue;
            }

            captured.Add(CaptureProject(path, project));
        }

        return new RepositorySnapshot(
            CurrentSchemaVersion,
            repository,
            scannedAtUtc,
            captured.OrderBy(project => project.Path, StringComparer.Ordinal).ThenBy(project => project.Ecosystem).ToArray(),
            gaps.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray());
    }

    private static SnapshotProject CaptureProject(string path, ProjectInfo project)
    {
        return new SnapshotProject(
            path,
            project.Ecosystem,
            project.ScanIssue,
            project.Packages.Select(CaptureDependency)
                .OrderBy(dependency => dependency.Ecosystem)
                .ThenBy(dependency => dependency.Name, StringComparer.Ordinal)
                .ThenBy(dependency => dependency.DeclaredVersion, StringComparer.Ordinal)
                .ThenBy(dependency => dependency.InstalledVersion, StringComparer.Ordinal).ToArray());
    }

    internal static string NormalizePath(string path) => path.Replace(Path.DirectorySeparatorChar, '/');

    private static SnapshotDependency CaptureDependency(PackageRef package)
    {
        var advisories = package.VulnerabilityAdvisories
            .Where(advisory => !string.IsNullOrWhiteSpace(advisory.Id))
            .Select(advisory => new SnapshotAdvisory(
                advisory.Id, advisory.Severity,
                string.IsNullOrWhiteSpace(advisory.AffectedPackageName) ? package.PackageName : advisory.AffectedPackageName,
                advisory.AffectedVersion, advisory.FixedVersion, advisory.Url))
            .OrderBy(advisory => advisory.Id, StringComparer.Ordinal)
            .ThenBy(advisory => advisory.AffectedPackage, StringComparer.Ordinal)
            .ThenBy(advisory => advisory.AffectedVersion, StringComparer.Ordinal)
            .ToArray();

        var coverage = VulnerabilityService.GetOsvEcosystem(package.Ecosystem) is null
            ? AdvisoryCoverage.NotApplicable
            : package.VulnerabilityCheckIncomplete ||
              package.VulnerabilityCount > 0 && advisories.Length == 0
                ? AdvisoryCoverage.Incomplete
                : package.VulnerabilitySeverity is VulnerabilitySeverity.NotChecked or VulnerabilitySeverity.NotApplicable
                    ? AdvisoryCoverage.NotChecked
                    : !HasComparableVersions(package)
                        ? AdvisoryCoverage.Incomplete
                        : AdvisoryCoverage.Checked;
        return new SnapshotDependency(
            package.PackageName,
            package.Ecosystem,
            package.DeclaredVersion,
            package.Ecosystem == Ecosystem.GitHubActions ? package.ResolvedActionTag : package.InstalledVersion,
            package.LatestVersion,
            package.IsShaPinned,
            coverage,
            advisories);
    }

    private static bool HasComparableVersions(PackageRef package)
    {
        var applicableTransitives = package.RelatedSecurityPackages.Count(related =>
            VulnerabilityService.GetOsvEcosystem(related.Ecosystem) is not null);
        return VulnerabilityService.CreateQuery(package) is not null &&
            (applicableTransitives == 0 || VulnerabilityService.CreateQueries(package).Count() == applicableTransitives + 1);
    }
}
