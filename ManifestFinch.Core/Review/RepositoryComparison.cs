using ManifestFinch.Core.Models;

namespace ManifestFinch.Core.Review;

public enum DependencyChangeKind { Added, Removed, Changed, Unverified }
public enum AdvisoryChangeKind { New, Resolved, UnverifiedNew, UnverifiedResolution }

public sealed record DependencyVersion(string DeclaredVersion, string? InstalledVersion);
public sealed record DependencyChange(
    DependencyChangeKind Kind, string ProjectPath, Ecosystem Ecosystem, string Package,
    DependencyVersion[] PreviousVersions, DependencyVersion[] CurrentVersions);
public sealed record AdvisoryChange(
    AdvisoryChangeKind Kind, string ProjectPath, Ecosystem Ecosystem, string Package, SnapshotAdvisory Advisory);

public sealed record RepositoryComparison(DependencyChange[] Dependencies, AdvisoryChange[] Advisories)
{
    private sealed record DependencyKey(string Path, Ecosystem ProjectEcosystem, Ecosystem Ecosystem, string Name);
    private sealed record AdvisoryKey(DependencyKey Dependency, string Id, string AffectedPackage);
    private sealed record ProjectCoverage(Dictionary<(string Path, Ecosystem Ecosystem), bool> Projects, bool FullScope)
    {
        internal static ProjectCoverage FromSnapshot(RepositorySnapshot snapshot) => new(
            snapshot.Projects.GroupBy(project => (project.Path, project.Ecosystem))
                .ToDictionary(group => group.Key, group => group.All(project => project.ScanIssue is null)),
            snapshot.HasProjectCoverage);

        internal bool Covers(DependencyKey key) => Projects.GetValueOrDefault((key.Path, key.ProjectEcosystem), FullScope);
    }

    public static RepositoryComparison Compare(RepositorySnapshot baseline, RepositorySnapshot current)
    {
        var before = IndexDependencies(baseline);
        var after = IndexDependencies(current);
        var baselineCoverage = ProjectCoverage.FromSnapshot(baseline);
        var currentCoverage = ProjectCoverage.FromSnapshot(current);
        var dependencies = new List<DependencyChange>();
        foreach (var key in before.Keys.Union(after.Keys)
                     .OrderBy(key => key.Path, StringComparer.Ordinal)
                     .ThenBy(key => key.ProjectEcosystem).ThenBy(key => key.Ecosystem)
                     .ThenBy(key => key.Name, StringComparer.Ordinal))
        {
            before.TryGetValue(key, out var previous);
            after.TryGetValue(key, out var next);
            var oldVersions = GetVersions(previous);
            var newVersions = GetVersions(next);
            if (oldVersions.SequenceEqual(newVersions))
                continue;

            var kind = (previous, next) switch
            {
                (null, _) => baselineCoverage.Covers(key) ? DependencyChangeKind.Added : DependencyChangeKind.Unverified,
                (_, null) => currentCoverage.Covers(key) ? DependencyChangeKind.Removed : DependencyChangeKind.Unverified,
                _ => ClassifyVersionChange(oldVersions, newVersions)
            };
            dependencies.Add(new(kind, key.Path, key.Ecosystem, (next ?? previous!)[0].Name, oldVersions, newVersions));
        }

        var oldAdvisories = IndexAdvisories(before);
        var newAdvisories = IndexAdvisories(after);
        var advisories = new List<AdvisoryChange>();
        foreach (var (key, finding) in newAdvisories)
            if (!oldAdvisories.ContainsKey(key))
                advisories.Add(finding with { Kind = CanCompareAdvisories(baselineCoverage, before, key.Dependency)
                    ? AdvisoryChangeKind.New : AdvisoryChangeKind.UnverifiedNew });

        foreach (var (key, finding) in oldAdvisories)
            if (!newAdvisories.ContainsKey(key))
                advisories.Add(finding with { Kind = CanCompareAdvisories(currentCoverage, after, key.Dependency)
                    ? AdvisoryChangeKind.Resolved : AdvisoryChangeKind.UnverifiedResolution });

        return new RepositoryComparison(dependencies.ToArray(), advisories.ToArray());
    }

    private static Dictionary<DependencyKey, SnapshotDependency[]> IndexDependencies(RepositorySnapshot snapshot) =>
        snapshot.Projects.SelectMany(project => project.Dependencies.Select(dependency =>
                (Key: new DependencyKey(project.Path, project.Ecosystem, dependency.Ecosystem,
                    NormalizePackage(dependency.Ecosystem, dependency.Name)), Dependency: dependency)))
            .GroupBy(item => item.Key)
            .ToDictionary(group => group.Key, group => group.Select(item => item.Dependency).ToArray());

    private static DependencyVersion[] GetVersions(SnapshotDependency[]? dependencies) =>
        dependencies?.Select(dependency => new DependencyVersion(
                dependency.DeclaredVersion,
                // Resolving a workflow tag without changing its declared SHA is not a dependency change.
                dependency.Ecosystem == Ecosystem.GitHubActions ? null : dependency.InstalledVersion))
            .Distinct()
            .OrderBy(version => version.DeclaredVersion, StringComparer.Ordinal)
            .ThenBy(version => version.InstalledVersion, StringComparer.Ordinal)
            .ToArray() ?? [];

    private static DependencyChangeKind ClassifyVersionChange(DependencyVersion[] before, DependencyVersion[] after)
    {
        var sameDeclarations = before.Select(version => version.DeclaredVersion).Distinct()
            .SequenceEqual(after.Select(version => version.DeclaredVersion).Distinct());
        return sameDeclarations && before.Concat(after).Any(version => string.IsNullOrWhiteSpace(version.InstalledVersion))
            ? DependencyChangeKind.Unverified : DependencyChangeKind.Changed;
    }

    private static Dictionary<AdvisoryKey, AdvisoryChange> IndexAdvisories(
        Dictionary<DependencyKey, SnapshotDependency[]> dependencies)
    {
        var result = new Dictionary<AdvisoryKey, AdvisoryChange>();
        foreach (var (key, packages) in dependencies)
            foreach (var package in packages)
                foreach (var advisory in package.Advisories)
                {
                    var advisoryKey = new AdvisoryKey(key, advisory.Id.ToUpperInvariant(),
                        NormalizePackage(key.Ecosystem, advisory.AffectedPackage));
                    var entry = new AdvisoryChange(AdvisoryChangeKind.New, key.Path, key.Ecosystem, package.Name, advisory);
                    if (!result.TryGetValue(advisoryKey, out var existing) ||
                        RepositoryPolicy.SeverityRank(advisory.Severity) > RepositoryPolicy.SeverityRank(existing.Advisory.Severity))
                        result[advisoryKey] = entry;
                }

        return result;
    }

    private static bool CanCompareAdvisories(
        ProjectCoverage coverage, Dictionary<DependencyKey, SnapshotDependency[]> dependencies, DependencyKey key) =>
        coverage.Covers(key) &&
        (!dependencies.TryGetValue(key, out var matches) || matches.All(dependency => dependency.AdvisoryCoverage == AdvisoryCoverage.Checked));

    internal static string NormalizePackage(Ecosystem ecosystem, string name) =>
        ecosystem is Ecosystem.DotNet or Ecosystem.GitHubActions or Ecosystem.Python ? name.ToUpperInvariant() : name;
}
