using System.Text.Json;
using System.Text.Json.Serialization;
using ManifestFinch.Core.Models;

namespace ManifestFinch.Core.Review;

public enum ReviewRule { NewAdvisory, UnpinnedAction }
public enum PolicyStatus { NoPolicy, InvalidPolicy, Incomplete, Violations, Passed }

public sealed record PolicyException(
    ReviewRule Rule, string ProjectPath, string Subject, string Reason, DateOnly ExpiresOn);

public sealed record RepositoryPolicy(
    int SchemaVersion,
    VulnerabilitySeverity? BlockNewAdvisoriesAt = null,
    bool RequireFullActionShas = false,
    PolicyException[]? Exceptions = null)
{
    public const string FileName = "manifestfinch.policy.json";
    public const int CurrentSchemaVersion = 1;

    public static RepositoryPolicy Parse(Stream stream)
    {
        var options = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
            RespectRequiredConstructorParameters = true,
            RespectNullableAnnotations = true,
            Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false) }
        };
        var policy = JsonSerializer.Deserialize<RepositoryPolicy>(stream, options)
            ?? throw new InvalidDataException("A policy must contain an object.");
        if (policy.SchemaVersion != CurrentSchemaVersion)
            throw new InvalidDataException($"Unsupported policy schema version {policy.SchemaVersion}.");
        if (policy.BlockNewAdvisoriesAt is { } threshold && SeverityRank(threshold) == 0)
            throw new InvalidDataException("The advisory threshold must be low, medium, high, or critical.");
        if (policy.BlockNewAdvisoriesAt is null && !policy.RequireFullActionShas)
            throw new InvalidDataException("Enable at least one policy rule.");

        var seen = new HashSet<(ReviewRule, string, string)>();
        foreach (var exception in policy.Exceptions ?? [])
        {
            if (exception is null || !IsRepositoryPath(exception.ProjectPath) ||
                string.IsNullOrWhiteSpace(exception.Subject) ||
                exception.Subject.IndexOfAny(['*', '?']) >= 0 ||
                string.IsNullOrWhiteSpace(exception.Reason) || exception.ExpiresOn == default)
                throw new InvalidDataException("Each exception needs an exact project path and subject, a reason, and an expiry date.");
            if (!seen.Add((exception.Rule, exception.ProjectPath, exception.Subject.ToUpperInvariant())))
                throw new InvalidDataException("A policy cannot contain duplicate exceptions for the same rule, path, and subject.");
        }

        return policy;
    }

    public static bool IsRepositoryPath(string path) => path == "." ||
        (!string.IsNullOrWhiteSpace(path) && path.IndexOfAny(['\\', ':', '*', '?', '\0']) < 0 &&
        path.Split('/').All(segment => segment is not ("" or "." or "..")));

    internal static int SeverityRank(VulnerabilitySeverity severity) => severity switch
    {
        VulnerabilitySeverity.Low => 1,
        VulnerabilitySeverity.Medium => 2,
        VulnerabilitySeverity.High => 3,
        VulnerabilitySeverity.Critical => 4,
        _ => 0
    };
}

public sealed record PolicyFinding(
    ReviewRule Rule, string ProjectPath, string Subject, string Detail, PolicyException? ActiveException);

public sealed record PolicyEvaluation(
    PolicyStatus Status, string[] CoverageNotes, PolicyFinding[] Findings)
{
    public static PolicyEvaluation Evaluate(
        RepositoryPolicy policy,
        RepositorySnapshot current,
        RepositorySnapshot? baseline,
        RepositoryComparison? comparison,
        DateOnly today)
    {
        var findings = new List<PolicyFinding>();
        var notes = new List<string>();
        var exceptions = (policy.Exceptions ?? []).ToDictionary(
            item => (item.Rule, item.ProjectPath, item.Subject.ToUpperInvariant()));

        void AddFinding(ReviewRule rule, string path, string subject, string detail)
        {
            exceptions.TryGetValue((rule, path, subject.ToUpperInvariant()), out var exception);
            findings.Add(new(rule, path, subject, detail, exception is not null && exception.ExpiresOn >= today ? exception : null));
        }

        if (!current.HasProjectCoverage)
            notes.Add("Current project coverage has gaps.");

        if (policy.RequireFullActionShas)
            foreach (var project in current.Projects)
                foreach (var dependency in project.Dependencies.Where(dependency =>
                             dependency.Ecosystem == Ecosystem.GitHubActions && !dependency.IsShaPinned))
                    AddFinding(ReviewRule.UnpinnedAction, project.Path, dependency.Name,
                        $"Declared ref {dependency.DeclaredVersion} is not a full commit SHA.");

        if (policy.BlockNewAdvisoriesAt is { } threshold)
        {
            if (baseline is null)
                notes.Add("Save a baseline before evaluating new advisories.");
            else if (!baseline.HasAdvisoryCoverage)
                notes.Add("The baseline has incomplete advisory coverage.");

            if (!current.HasAdvisoryCoverage)
                notes.Add("The current scan has incomplete advisory coverage.");

            var newAdvisories = comparison?.Advisories
                .Where(change => change.Kind == AdvisoryChangeKind.New).ToArray() ?? [];
            if (newAdvisories.Any(change => RepositoryPolicy.SeverityRank(change.Advisory.Severity) == 0))
                notes.Add("At least one new advisory has no comparable severity.");

            foreach (var change in newAdvisories.Where(change =>
                         RepositoryPolicy.SeverityRank(change.Advisory.Severity) >= RepositoryPolicy.SeverityRank(threshold)))
                AddFinding(ReviewRule.NewAdvisory, change.ProjectPath, change.Advisory.Id,
                    $"{change.Advisory.Severity} advisory affects {change.Advisory.AffectedPackage} {change.Advisory.AffectedVersion}.");
        }

        var status = findings.Any(finding => finding.ActiveException is null)
            ? PolicyStatus.Violations
            : notes.Count > 0 ? PolicyStatus.Incomplete : PolicyStatus.Passed;
        return new PolicyEvaluation(status, notes.ToArray(), findings.Distinct().ToArray());
    }
}
