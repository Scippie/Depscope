using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text;
using ManifestFinch.Core.Review;

namespace ManifestFinch.Desktop.Services;

internal static class RepositoryReviewReport
{
    internal static string Summary(RepositoryReview review)
    {
        var current = review.Current;
        var packageCount = current.Projects.Sum(project => project.Dependencies.Length);
        var changed = review.Comparison;
        var findings = review.Policy.Findings;
        var summary = new StringBuilder();
        summary.AppendLine($"Scan {current.ScannedAtUtc.ToLocalTime():g} · {current.Projects.Length} projects · {packageCount} dependencies");
        summary.AppendLine(review.BaselineIssue ?? (review.BaselineScannedAtUtc is { } baseline
            ? $"Baseline {baseline.ToLocalTime():g}"
            : "No baseline saved"));
        summary.AppendLine($"Policy · {PolicyLabel(review.Policy.Status)}");
        if (review.PolicyConfiguration is { } configuration)
        {
            if (configuration.BlockNewAdvisoriesAt is { } threshold)
                summary.AppendLine($"Flag new advisories at {threshold} severity and above");
            if (configuration.RequireFullActionShas)
                summary.AppendLine("Require full SHA pins for external workflows and actions");
        }
        if (changed is not null)
            summary.AppendLine($"{changed.Dependencies.Length} dependency changes · {changed.Advisories.Length} advisory changes");
        if (findings.Length > 0)
            summary.AppendLine($"{findings.Count(finding => finding.ActiveException is null)} policy violations · {findings.Count(finding => finding.ActiveException is not null)} excepted findings");
        return summary.ToString().TrimEnd();
    }

    internal static string Details(RepositoryReview review)
    {
        var details = new StringBuilder();
        AppendPreview(details, "Coverage", CoverageNotes(review));
        AppendPreview(details, "Policy findings", review.Policy.Findings.Select(finding =>
            $"{finding.ProjectPath} · {finding.Subject} · {finding.Detail} {FindingOutcome(finding)}"));
        AppendPreview(details, "Dependency changes", (review.Comparison?.Dependencies ?? []).Select(change =>
            $"{change.Kind} · {change.ProjectPath} · {change.Package} · {FormatVersions(change.PreviousVersions)} → {FormatVersions(change.CurrentVersions)}"));
        AppendPreview(details, "Advisory changes", (review.Comparison?.Advisories ?? []).Select(change =>
            $"{AdvisoryLabel(change.Kind)} · {change.ProjectPath} · {change.Advisory.Id} · {change.Advisory.Severity}"));
        AppendPreview(details, "Policy exceptions", (review.PolicyConfiguration?.Exceptions ?? []).Select(exception =>
            $"{exception.ProjectPath} · {exception.Subject} · {ExceptionStatus(exception, review.EvaluatedOnUtc)} through {exception.ExpiresOn:yyyy-MM-dd} · {exception.Reason}"));
        return details.ToString().TrimEnd();
    }

    internal static string ToHtml(RepositoryReview review)
    {
        var html = new StringBuilder("""
            <!doctype html>
            <html lang="en">
            <meta charset="utf-8">
            <meta name="viewport" content="width=device-width, initial-scale=1">
            <title>ManifestFinch Repository Review</title>
            <style>
            :root { color-scheme: light dark; font-family: system-ui, sans-serif; }
            body { max-width: 76rem; margin: 2rem auto; padding: 0 1rem; line-height: 1.45; }
            h2 { margin-top: 2rem; }
            .scroll { overflow-x: auto; }
            table { width: 100%; border-collapse: collapse; }
            th, td { padding: .5rem; border-bottom: 1px solid GrayText; text-align: left; vertical-align: top; overflow-wrap: anywhere; }
            </style>
            <main>
            """);
        html.AppendLine($"<h1>{Encode(review.Current.Repository)} · Repository review</h1>");
        html.AppendLine($"<p>{Encode(Summary(review)).Replace(Environment.NewLine, "<br>", StringComparison.Ordinal)}</p>");
        html.AppendLine($"<p>Policy date {review.EvaluatedOnUtc:yyyy-MM-dd} UTC. Project paths are relative to the repository.</p>");
        var coverage = CoverageNotes(review).ToArray();
        if (coverage.Length > 0)
        {
            html.AppendLine("<h2>Coverage notes</h2><ul>");
            foreach (var note in coverage)
                html.AppendLine($"<li>{Encode(note)}</li>");
            html.AppendLine("</ul>");
        }

        AppendTable(html, "Scanned projects", ["Project", "Ecosystem", "Dependencies", "Advisory checks", "Scan issue"],
            review.Current.Projects.Select(project => new[] { project.Path, project.Ecosystem.ToString(),
                project.Dependencies.Length.ToString(), FormatCoverage(project), project.ScanIssue ?? "—" }));
        AppendTable(html, "Policy findings", ["Rule", "Project", "Subject", "Detail", "Outcome"],
            review.Policy.Findings.Select(finding => new[] { RuleLabel(finding.Rule), finding.ProjectPath, finding.Subject,
                finding.Detail, FindingOutcome(finding) }));
        AppendTable(html, "Dependency changes", ["Change", "Project", "Ecosystem", "Package", "Baseline", "Current"],
            (review.Comparison?.Dependencies ?? []).Select(change => new[] { change.Kind.ToString(), change.ProjectPath,
                change.Ecosystem.ToString(), change.Package, FormatVersions(change.PreviousVersions), FormatVersions(change.CurrentVersions) }));
        AppendTable(html, "Advisory changes", ["Change", "Project", "Advisory", "Severity", "Affected", "Fixed version", "Source"],
            (review.Comparison?.Advisories ?? []).Select(change => new[] { AdvisoryLabel(change.Kind), change.ProjectPath,
                change.Advisory.Id, change.Advisory.Severity.ToString(), $"{change.Advisory.AffectedPackage} {change.Advisory.AffectedVersion}",
                change.Advisory.FixedVersion ?? "—", change.Advisory.Url ?? "—" }));
        AppendTable(html, "Policy exceptions", ["Rule", "Project", "Subject", "Reason", "Expires (UTC)", "Status"],
            (review.PolicyConfiguration?.Exceptions ?? []).Select(exception => new[] { RuleLabel(exception.Rule), exception.ProjectPath, exception.Subject,
                exception.Reason, $"{exception.ExpiresOn:yyyy-MM-dd}", ExceptionStatus(exception, review.EvaluatedOnUtc) }));
        html.AppendLine("</main></html>");
        return html.ToString();
    }

    private static IEnumerable<string> CoverageNotes(RepositoryReview review)
    {
        foreach (var note in review.Policy.CoverageNotes.Concat(review.Current.CoverageGaps))
            yield return note;
        if (review.Current.Projects.Length == 0)
            yield return "No supported projects were scanned.";
        foreach (var project in review.Current.Projects)
        {
            if (project.ScanIssue is not null)
                yield return $"{project.Path} · {project.ScanIssue}";
            if (project.Dependencies.Any(dependency => dependency.AdvisoryCoverage is AdvisoryCoverage.Incomplete or AdvisoryCoverage.NotChecked))
                yield return $"{project.Path} · {FormatCoverage(project)}";
        }
    }

    private static string FormatCoverage(SnapshotProject project)
    {
        var applicable = project.Dependencies.Count(dependency => dependency.AdvisoryCoverage != AdvisoryCoverage.NotApplicable);
        if (applicable == 0)
            return "Not applicable";
        var checkedCount = project.Dependencies.Count(dependency => dependency.AdvisoryCoverage == AdvisoryCoverage.Checked);
        return $"{checkedCount} of {applicable} applicable dependencies checked";
    }

    private static void AppendPreview(StringBuilder output, string title, IEnumerable<string> items)
    {
        const int limit = 12;
        var rows = items.Take(limit + 1).ToArray();
        if (rows.Length == 0)
            return;
        output.AppendLine(title);
        foreach (var row in rows.Take(limit))
            output.AppendLine($"• {row}");
        if (rows.Length > limit)
            output.AppendLine("See the export for the remaining entries.");
        output.AppendLine();
    }

    private static void AppendTable(StringBuilder html, string title, string[] headings, IEnumerable<string[]> rows)
    {
        using var enumerator = rows.GetEnumerator();
        if (!enumerator.MoveNext())
            return;
        html.AppendLine($"<h2>{Encode(title)}</h2><div class=\"scroll\"><table><thead><tr>");
        foreach (var heading in headings)
            html.Append($"<th scope=\"col\">{Encode(heading)}</th>");
        html.AppendLine("</tr></thead><tbody>");
        do
        {
            html.Append("<tr>");
            foreach (var cell in enumerator.Current)
                html.Append($"<td>{Encode(cell)}</td>");
            html.AppendLine("</tr>");
        } while (enumerator.MoveNext());
        html.AppendLine("</tbody></table></div>");
    }

    private static string FormatVersions(DependencyVersion[] versions) =>
        versions.Length == 0 ? "—" : string.Join(", ", versions.Select(version =>
            version.InstalledVersion is { } installed && installed != version.DeclaredVersion
                ? $"{version.DeclaredVersion} (installed {installed})" : version.DeclaredVersion));

    private static string FindingOutcome(PolicyFinding finding) => finding.ActiveException is { } exception
        ? $"Exception through {exception.ExpiresOn:yyyy-MM-dd} · {exception.Reason}"
        : "Violation";

    private static string ExceptionStatus(PolicyException exception, DateOnly today) =>
        exception.ExpiresOn >= today ? "Active" : "Expired";

    private static string PolicyLabel(PolicyStatus status) => status switch
    {
        PolicyStatus.NoPolicy => $"No {RepositoryPolicy.FileName} found",
        PolicyStatus.InvalidPolicy => "Invalid policy",
        PolicyStatus.Incomplete => "Incomplete",
        PolicyStatus.Violations => "Violations found",
        _ => "Passed"
    };

    private static string AdvisoryLabel(AdvisoryChangeKind kind) => kind switch
    {
        AdvisoryChangeKind.UnverifiedNew => "Unverified new finding",
        AdvisoryChangeKind.UnverifiedResolution => "Unverified resolution",
        _ => kind.ToString()
    };

    private static string RuleLabel(ReviewRule rule) =>
        rule == ReviewRule.NewAdvisory ? "New advisory" : "Unpinned action";

    private static string Encode(string value) => WebUtility.HtmlEncode(value);
}
