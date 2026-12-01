using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using ManifestFinch.Core.Review;

namespace ManifestFinch.Desktop.Services;

internal sealed record RepositoryReview(
    int SchemaVersion,
    DateOnly EvaluatedOnUtc,
    RepositorySnapshot Current,
    DateTimeOffset? BaselineScannedAtUtc,
    string? BaselineIssue,
    RepositoryComparison? Comparison,
    PolicyEvaluation Policy,
    RepositoryPolicy? PolicyConfiguration);

internal sealed class RepositoryReviewService(string settingsPath)
{
    private const int PolicyFileLimit = 256 * 1024;
    private const int SnapshotFileLimit = 64 * 1024 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false) }
    };

    internal async Task<RepositoryReview> EvaluateAsync(
        string root, RepositorySnapshot current, DateOnly today, CancellationToken ct = default)
    {
        var (baseline, baselineIssue) = await LoadBaselineAsync(BaselinePath(root), ct);
        if (baseline is not null && baseline.ScannedAtUtc > current.ScannedAtUtc)
        {
            baseline = null;
            baselineIssue = "The baseline is newer than this scan. Rescan the repository before comparing.";
        }

        var comparison = baseline is null ? null : RepositoryComparison.Compare(baseline, current);
        var (policy, policyStatus, policyIssue) = await LoadPolicyAsync(Path.Combine(root, RepositoryPolicy.FileName), ct);
        var evaluation = policy is null
            ? new PolicyEvaluation(policyStatus, policyIssue is null ? [] : [policyIssue], [])
            : PolicyEvaluation.Evaluate(policy, current, baseline, comparison, today);
        return new RepositoryReview(1, today, current, baseline?.ScannedAtUtc, baselineIssue,
            comparison, evaluation, policy);
    }

    internal Task SaveBaselineAsync(string root, RepositorySnapshot snapshot, bool overwrite, CancellationToken ct = default) =>
        WriteAtomicAsync(BaselinePath(root), async stream =>
        {
            await JsonSerializer.SerializeAsync(stream, snapshot, JsonOptions, ct);
            if (stream.Length > SnapshotFileLimit)
                throw new InvalidDataException("This snapshot exceeds the local baseline size limit.");
        }, overwrite, ct);

    internal static Task ExportAsync(string path, RepositoryReview review, bool json, CancellationToken ct = default) =>
        WriteAtomicAsync(path, async stream =>
        {
            if (json)
                await JsonSerializer.SerializeAsync(stream, review, JsonOptions, ct);
            else
                await stream.WriteAsync(Encoding.UTF8.GetBytes(RepositoryReviewReport.ToHtml(review)), ct);
        }, overwrite: true, ct);

    private string BaselinePath(string root)
    {
        var normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        if (OperatingSystem.IsWindows())
            normalized = normalized.ToUpperInvariant();
        var name = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)));
        var settingsDirectory = Path.GetDirectoryName(Path.GetFullPath(settingsPath))!;
        return Path.Combine(settingsDirectory, "Baselines", name + ".json");
    }

    private static async Task<(RepositorySnapshot? Snapshot, string? Issue)> LoadBaselineAsync(string path, CancellationToken ct)
    {
        try
        {
            await using var stream = File.OpenRead(path);
            if (stream.Length > SnapshotFileLimit)
                return (null, "The saved baseline exceeds the supported size.");
            var snapshot = await JsonSerializer.DeserializeAsync<RepositorySnapshot>(stream, JsonOptions, ct);
            return IsValidBaseline(snapshot) ? (snapshot, null) : (null, "The saved baseline has an unsupported format.");
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return (null, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return (null, "The saved baseline could not be read.");
        }
    }

    private static bool IsValidBaseline(RepositorySnapshot? snapshot) =>
        snapshot is { SchemaVersion: RepositorySnapshot.CurrentSchemaVersion } &&
        snapshot.ScannedAtUtc != default &&
        snapshot.Projects.All(project => project is not null && RepositoryPolicy.IsRepositoryPath(project.Path) &&
            project.Dependencies.All(dependency => dependency is not null &&
                dependency.Advisories.All(advisory => advisory is not null)));

    private static async Task<(RepositoryPolicy? Policy, PolicyStatus Status, string? Issue)> LoadPolicyAsync(
        string path, CancellationToken ct)
    {
        try
        {
            if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                return (null, PolicyStatus.InvalidPolicy, "The policy must be a regular file in the repository root.");
            await using var source = File.OpenRead(path);
            if (source.Length > PolicyFileLimit)
                return (null, PolicyStatus.InvalidPolicy, "The policy file exceeds 256 KiB.");
            using var buffer = new MemoryStream((int)source.Length);
            await source.CopyToAsync(buffer, ct);
            buffer.Position = 0;
            return (RepositoryPolicy.Parse(buffer), PolicyStatus.Passed, null);
        }
        catch (FileNotFoundException)
        {
            return (null, PolicyStatus.NoPolicy, null);
        }
        catch (JsonException)
        {
            return (null, PolicyStatus.InvalidPolicy, "The policy file contains invalid JSON or an unsupported field value.");
        }
        catch (InvalidDataException ex)
        {
            return (null, PolicyStatus.InvalidPolicy, ex.Message);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (null, PolicyStatus.InvalidPolicy, "The policy file could not be read.");
        }
    }

    private static async Task WriteAtomicAsync(
        string path, Func<FileStream, Task> write, bool overwrite, CancellationToken ct)
    {
        path = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporaryPath = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            await using (var stream = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, useAsync: true))
                await write(stream);
            ct.ThrowIfCancellationRequested();
            File.Move(temporaryPath, path, overwrite);
        }
        finally
        {
            try { File.Delete(temporaryPath); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }
}
