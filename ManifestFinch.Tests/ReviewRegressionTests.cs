using System.Diagnostics;
using System.Net;
using System.Text.Json;
using ManifestFinch.Core;
using ManifestFinch.Core.Ecosystems;
using ManifestFinch.Core.Models;
using ManifestFinch.Desktop.Services;
using Xunit;

namespace ManifestFinch.Tests;

public sealed class ReviewRegressionTests
{
    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(respond(request));
    }

    private static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(JsonSerializer.Serialize(value))
    };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PartialOsvBatchKeepsKnownFindingsAndShowsIncomplete(bool withAdvisory)
    {
        int batch = 0;
        using var client = new HttpClient(new Handler(request =>
        {
            if (request.Method == HttpMethod.Get) return Json(new { summary = "Example" });
            if (++batch > 1) return new(HttpStatusCode.ServiceUnavailable);
            var results = Enumerable.Range(0, 100).Select(i => new
            {
                vulns = i == 0 && withAdvisory ? new[] { new { id = "GHSA-test" } } : []
            });
            return Json(new { results });
        }));
        var package = new PackageRef { PackageName = "Example", DeclaredVersion = "1.0.0" };
        for (int i = 0; i < 100; i++)
            package.RelatedSecurityPackages.Add(new() { PackageName = $"related-{i}", Version = "1.0.0" });
        await new VulnerabilityService(client).EnrichWithVulnerabilitiesAsync(
            [new ProjectInfo { Packages = { package } }], TestContext.Current.CancellationToken);
        Assert.True(package.VulnerabilityCheckIncomplete);
        Assert.NotEqual(VulnerabilitySeverity.None, package.VulnerabilitySeverity);
        Assert.Equal(withAdvisory ? 1 : 0, package.VulnerabilityCount);
    }

    [Fact]
    public async Task PinnedActionsResolveByCommitAcrossPagesAndReuseLookups()
    {
        var current = new string('a', 40);
        var latest = new string('b', 40);
        var calls = 0;
        using var client = new HttpClient(new Handler(request =>
        {
            calls++;
            Assert.Equal("mirror.example", request.RequestUri!.Host);
            if (request.RequestUri.Query.EndsWith("page=2", StringComparison.Ordinal))
                return Json(new[] { new { name = "v1.2.3", commit = new { sha = current } } });
            var response = Json(Enumerable.Range(0, 100).Select(i => new
            {
                name = i == 0 ? "v2.0.0" : $"preview-{i}", commit = new { sha = latest }
            }));
            response.Headers.Add("Link", "<https://mirror.example/next>; rel=\"next\"");
            return response;
        }));
        var handler = new GitHubActionsEcosystemHandler(client);
        var package = new PackageRef { Ecosystem = Ecosystem.GitHubActions, PackageName = "owner/repo/.github/workflows/ci.yml", DeclaredVersion = current };
        var unknown = new PackageRef { Ecosystem = Ecosystem.GitHubActions, PackageName = "owner/repo", DeclaredVersion = new string('c', 40) };
        var project = new ProjectInfo { Ecosystem = Ecosystem.GitHubActions, Packages = { package, unknown } };
        await handler.EnrichWithLatestVersionsAsync([project], "https://mirror.example/api/v3", TestContext.Current.CancellationToken);
        Assert.Equal(2, calls);
        Assert.Equal(current, package.DeclaredVersion);
        Assert.Contains("v1.2.3", package.InstalledVersion);
        Assert.Equal(VersionUpdateType.Major, package.UpdateType);
        Assert.Equal(latest, package.LatestCommitSha);
        Assert.Equal(VersionUpdateType.Unknown, unknown.UpdateType);
    }

    [Fact]
    public async Task RateLimitedPinLookupPreservesTheShaWithoutGuessingAVersion()
    {
        var requests = 0;
        using var client = new HttpClient(new Handler(_ =>
        {
            requests++;
            return new(HttpStatusCode.TooManyRequests);
        }));
        var handler = new GitHubActionsEcosystemHandler(client);
        var pin = new string('d', 40);
        var package = new PackageRef { Ecosystem = Ecosystem.GitHubActions, PackageName = "owner/action", DeclaredVersion = pin };
        var project = new ProjectInfo { Ecosystem = Ecosystem.GitHubActions, Packages = { package } };
        for (var i = 0; i < 2; i++)
            await handler.EnrichWithLatestVersionsAsync([project], "https://mirror.example/", TestContext.Current.CancellationToken);
        Assert.Equal(1, requests);
        Assert.Equal(pin, package.DeclaredVersion);
        Assert.Null(package.LatestCommitSha);
        Assert.Equal(VersionUpdateType.Unknown, package.UpdateType);
    }

    [Theory]
    [InlineData("https://osv.dev/vulnerability/GHSA-example", true)]
    [InlineData("http://osv.dev/vulnerability/GHSA-example", false)]
    [InlineData("https://osv.dev.example/vulnerability/GHSA-example", false)]
    [InlineData("file:///sample", false)]
    public void AdvisoryLinksValidateDestination(string url, bool allowed)
    {
        Assert.Equal(allowed, new ManifestFinch.Desktop.ViewModels.PackageAdvisoryDetail { Url = url }.CanOpenUrl);
    }

    [Fact]
    public async Task FailedReplacementRestoresOldInstallation()
    {
        var root = Directory.CreateTempSubdirectory("ManifestFinch-update-test-");
        try
        {
            var target = root.CreateSubdirectory("installed");
            var stage = root.CreateSubdirectory("download");
            var marker = Path.Combine(target.FullName, "old-version");
            File.WriteAllText(marker, "working");
            Assert.Throws<InvalidDataException>(() => UpdateService.PrepareReplacement(stage.FullName, target.FullName));
            Assert.True(File.Exists(marker));

            // Moving the live directory makes this nested source unavailable during the second rename.
            var nested = target.CreateSubdirectory("prepared");
            var exe = Path.Combine(nested.FullName, OperatingSystem.IsWindows() ? "ManifestFinch.Desktop.exe" : "ManifestFinch.Desktop");
            File.WriteAllText(exe, "test payload");
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(exe, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            var script = Path.Combine(root.FullName, OperatingSystem.IsWindows() ? "update.cmd" : "update.sh");
            UpdateService.WriteUpdaterScript(script);
            using var process = Process.Start(UpdateService.CreateUpdateProcess(script, nested.FullName, target.FullName, stage.FullName, int.MaxValue))!;
            await process.WaitForExitAsync(TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);
            Assert.NotEqual(0, process.ExitCode);
            Assert.Equal("working", File.ReadAllText(marker));
            Assert.True(Directory.Exists(stage.FullName));
            Assert.False(Directory.Exists(target.FullName + ".previous"));
        }
        finally { root.Delete(recursive: true); }
    }
}
