using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.IO;
using System.IO.Compression;
using System.Diagnostics;
using System.Security.Cryptography;

namespace ManifestFinch.Desktop.Services;

    public sealed class UpdateInfo
    {
        public Version LatestVersion { get; }
        public string? AssetDownloadUrl { get; }
        public string? ChecksumDownloadUrl { get; }
        public string ReleasePageUrl { get; }

        public UpdateInfo(
            Version latestVersion,
            string? assetDownloadUrl,
            string? checksumDownloadUrl,
            string releasePageUrl)
        {
            LatestVersion = latestVersion;
            AssetDownloadUrl = assetDownloadUrl;
            ChecksumDownloadUrl = checksumDownloadUrl;
            ReleasePageUrl = releasePageUrl;
        }
    }

public static class UpdateService
{
    private static readonly HttpClient Http = new HttpClient();
    private const string AppExecutableName = "ManifestFinch.Desktop";

    public static async Task<UpdateInfo?> CheckForUpdateAsync(
        string owner,
        string repo, 
        Version currentVersion,
        CancellationToken ct = default)
    {
        var escapedOwner = Uri.EscapeDataString(owner);
        var escapedRepo = Uri.EscapeDataString(repo);
        var apiUrl = $"https://api.github.com/repos/{escapedOwner}/{escapedRepo}/releases/latest";

        using var req = new HttpRequestMessage(HttpMethod.Get, apiUrl);
        req.Headers.UserAgent.ParseAdd("ManifestFinch-Updater/1.0");

        using var resp = await Http.SendAsync(req, ct);
        resp.EnsureSuccessStatusCode();

        await using var stream = await resp.Content.ReadAsStreamAsync(ct);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);

        var root = doc.RootElement;
        var tag = root.GetProperty("tag_name").GetString() ?? "";
        var versionString = tag.TrimStart('v', 'V');

        if (!Version.TryParse(versionString, out var latestVersion))
            return null;

        if (latestVersion <= currentVersion)
            return null;

        var rid = GetCurrentRid();

        string? assetUrl = null;
        string? assetName = null;
        string? checksumUrl = null;
        if (root.TryGetProperty("assets", out var assetsElem))
        {
            foreach (var asset in assetsElem.EnumerateArray())
            {
                var name = asset.GetProperty("name").GetString() ?? "";
                if (IsUpdateArchiveForRid(name, rid))
                {
                    assetUrl = asset.GetProperty("browser_download_url").GetString();
                    assetName = name;
                    break;
                }
            }

            if (!string.IsNullOrWhiteSpace(assetName))
            {
                foreach (var asset in assetsElem.EnumerateArray())
                {
                    var name = asset.GetProperty("name").GetString() ?? "";
                    if (IsChecksumForAsset(name, assetName))
                    {
                        checksumUrl = asset.GetProperty("browser_download_url").GetString();
                        break;
                    }
                }
            }
        }

        var htmlUrl = root.GetProperty("html_url").GetString() ?? $"https://github.com/{escapedOwner}/{escapedRepo}/releases";

        return new UpdateInfo(latestVersion, assetUrl, checksumUrl, htmlUrl);
    }

    private static bool IsUpdateArchiveForRid(string assetName, string rid)
    {
        return assetName.Contains(rid, StringComparison.OrdinalIgnoreCase) &&
               assetName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) &&
               !assetName.EndsWith(".sha256.zip", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsChecksumForAsset(string checksumName, string assetName)
    {
        return checksumName.Equals(assetName + ".sha256", StringComparison.OrdinalIgnoreCase) ||
               checksumName.Equals(assetName + ".sha256.txt", StringComparison.OrdinalIgnoreCase);
    }

    private static string GetCurrentRid()
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            return "win-x64";

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
            return "linux-x64";

        if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
        {
            // simple heuristic: assume arm64 if ARM, else x64
            return RuntimeInformation.OSArchitecture == Architecture.Arm64
                ? "osx-arm64"
                : "osx-x64";
        }

        return "";
    }
    public static string GetDefaultUpdateFolder(Version latestVersion)
    {
        var baseDir = GetBaseUpdateRoot();
        var target = Path.Combine(baseDir, $"v{latestVersion}");
        Directory.CreateDirectory(target);
        return target;
    }

    public static string GetDefaultInstallFolder()
    {
        var localAppData = GetLocalAppDataRoot();

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            return Path.Combine(localAppData, "Programs", "ManifestFinch");

        return Path.Combine(localAppData, "ManifestFinch", "Programs", "ManifestFinch");
    }

    private static string GetBaseUpdateRoot()
    {
        var localAppData = GetLocalAppDataRoot();
        var dir = Path.Combine(localAppData, "ManifestFinch", "Updates");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static string GetLocalAppDataRoot()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrWhiteSpace(localAppData))
            return localAppData;

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(home))
            return Path.Combine(home, ".local", "share");

        return AppContext.BaseDirectory;
    }

    public static async Task<string?> DownloadAndExtractAsync(
        UpdateInfo info,
        string targetDir,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(info.AssetDownloadUrl) ||
            string.IsNullOrWhiteSpace(info.ChecksumDownloadUrl))
            return null;

        var uri = new Uri(info.AssetDownloadUrl);
        var fileName = Path.GetFileName(uri.LocalPath);
        if (string.IsNullOrEmpty(fileName))
            fileName = "ManifestFinch-update.zip";

        Directory.CreateDirectory(targetDir);
        var zipPath = Path.Combine(targetDir, fileName);

        using (var resp = await Http.GetAsync(info.AssetDownloadUrl, ct))
        {
            resp.EnsureSuccessStatusCode();
            await using var fs = File.Create(zipPath);
            await resp.Content.CopyToAsync(fs, ct);
        }

        var expectedSha256 = await DownloadExpectedSha256Async(info.ChecksumDownloadUrl, ct);
        if (string.IsNullOrWhiteSpace(expectedSha256) ||
            !await HasExpectedSha256Async(zipPath, expectedSha256, ct))
        {
            return null;
        }

        // If it's a zip, extract
        if (zipPath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            ZipFile.ExtractToDirectory(zipPath, targetDir, overwriteFiles: true);
        }

        CleanupOldUpdateFolders(targetDir);

        return targetDir;
    }

    private static async Task<string?> DownloadExpectedSha256Async(string checksumUrl, CancellationToken ct)
    {
        using var resp = await Http.GetAsync(checksumUrl, ct);
        resp.EnsureSuccessStatusCode();

        var text = await resp.Content.ReadAsStringAsync(ct);
        var firstToken = text
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .FirstOrDefault();

        if (firstToken is null || firstToken.Length != 64)
            return null;

        return firstToken.All(Uri.IsHexDigit) ? firstToken : null;
    }

    private static async Task<bool> HasExpectedSha256Async(
        string filePath,
        string expectedSha256,
        CancellationToken ct)
    {
        await using var stream = File.OpenRead(filePath);
        var hashBytes = await SHA256.HashDataAsync(stream, ct);
        var actualSha256 = Convert.ToHexString(hashBytes);

        return actualSha256.Equals(expectedSha256, StringComparison.OrdinalIgnoreCase);
    }

    public static bool InstallAndRestart(string extractedUpdateFolder)
    {
        var sourceDir = GetExtractedPayloadDirectory(extractedUpdateFolder);
        if (sourceDir is null)
            return false;

        var installDir = GetDefaultInstallFolder();
        Directory.CreateDirectory(Path.GetDirectoryName(installDir) ?? installDir);

        var prepared = PrepareReplacement(sourceDir, installDir);
        var script = GetUpdaterScriptPath(OperatingSystem.IsWindows() ? ".cmd" : ".sh");
        WriteUpdaterScript(script);
        using var process = Process.Start(CreateUpdateProcess(script, prepared, installDir, extractedUpdateFolder, Environment.ProcessId));
        return process is not null;
    }

    internal static string PrepareReplacement(string sourceDir, string installDir)
    {
        var prepared = installDir + ".new-" + Guid.NewGuid().ToString("N");
        try
        {
            CopyDirectory(new DirectoryInfo(sourceDir), prepared);
            var executable = new FileInfo(Path.Combine(prepared, GetAppExecutableFileName()));
            if (!executable.Exists || executable.Length == 0) throw new InvalidDataException("Missing or empty update executable.");
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(executable.FullName, File.GetUnixFileMode(executable.FullName) | UnixFileMode.UserExecute);
            return prepared;
        }
        catch
        {
            if (Directory.Exists(prepared)) Directory.Delete(prepared, recursive: true);
            throw;
        }
    }

    private static void CopyDirectory(DirectoryInfo source, string target)
    {
        if (source.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new InvalidDataException("Unexpected directory link in update.");
        Directory.CreateDirectory(target);
        foreach (var item in source.EnumerateFileSystemInfos())
        {
            var dest = Path.Combine(target, item.Name);
            if (item.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new InvalidDataException("Unexpected link in update.");
            if (item is DirectoryInfo directory) CopyDirectory(directory, dest);
            else File.Copy(item.FullName, dest);
        }
    }

    internal static ProcessStartInfo CreateUpdateProcess(string script, string prepared, string installDir, string stagingDir, int pid)
    {
        var psi = new ProcessStartInfo(OperatingSystem.IsWindows() ? "cmd.exe" : "/bin/sh")
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetDirectoryName(script)!
        };
        if (OperatingSystem.IsWindows())
        {
            psi.ArgumentList.Add("/d");
            psi.ArgumentList.Add("/v:off");
            psi.ArgumentList.Add("/c");
        }
        psi.ArgumentList.Add(Path.GetFileName(script));
        psi.Environment["PID"] = pid.ToString(System.Globalization.CultureInfo.InvariantCulture);
        psi.Environment["NEW"] = prepared;
        psi.Environment["TARGET"] = installDir;
        psi.Environment["STAGING"] = stagingDir;
        psi.Environment["EXE"] = GetAppExecutableFileName();
        return psi;
    }

    private static string? GetExtractedPayloadDirectory(string extractedUpdateFolder)
    {
        var rid = GetCurrentRid();
        var ridFolder = Path.Combine(extractedUpdateFolder, rid);
        if (Directory.Exists(ridFolder) && ContainsAppExecutable(ridFolder))
            return ridFolder;

        var singlePayloadFolder = Directory
            .EnumerateDirectories(extractedUpdateFolder)
            .FirstOrDefault(ContainsAppExecutable);

        if (singlePayloadFolder is not null)
            return singlePayloadFolder;

        return ContainsAppExecutable(extractedUpdateFolder)
            ? extractedUpdateFolder
            : null;
    }

    private static bool ContainsAppExecutable(string folder)
    {
        return File.Exists(Path.Combine(folder, GetAppExecutableFileName()));
    }

    private static string GetAppExecutableFileName()
    {
        return RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
            ? AppExecutableName + ".exe"
            : AppExecutableName;
    }

    internal static void WriteUpdaterScript(string path)
    {
        const string windows = """
@echo off
setlocal DisableDelayedExpansion
:wait
tasklist /FI "PID eq %PID%" 2>NUL | find "%PID%" >NUL
if not errorlevel 1 (
    timeout /T 1 /NOBREAK >NUL
    goto wait
)

set "BACKUP=%TARGET%.previous"
mkdir "%TARGET%.lock" 2>NUL || exit /b 1
if exist "%BACKUP%" goto failed
if not exist "%NEW%\%EXE%" goto failed
if exist "%TARGET%" (
    move "%TARGET%" "%BACKUP%" >NUL || goto failed
)
move "%NEW%" "%TARGET%" >NUL || goto rollback
start "" "%TARGET%\%EXE%" || goto launchfailed
if exist "%BACKUP%" rmdir /S /Q "%BACKUP%"
rmdir "%TARGET%.lock"
rmdir /S /Q "%STAGING%"
del "%~f0" & exit /b 0
:launchfailed
move "%TARGET%" "%NEW%" >NUL || goto failed
:rollback
if exist "%BACKUP%" move "%BACKUP%" "%TARGET%" >NUL
:failed
rmdir "%TARGET%.lock"
exit /b 1
""";
        const string unix = """
#!/bin/sh
while kill -0 "$PID" 2>/dev/null; do
    sleep 1
done

BACKUP="$TARGET.previous"
mkdir "$TARGET.lock" || exit 1
trap 'rmdir "$TARGET.lock"' EXIT
[ ! -e "$BACKUP" ] || exit 1
[ -s "$NEW/$EXE" ] && [ -x "$NEW/$EXE" ] || exit 1
if [ -e "$TARGET" ]; then mv "$TARGET" "$BACKUP" || exit 1; fi
if ! mv "$NEW" "$TARGET"; then
    if [ -d "$BACKUP" ]; then mv "$BACKUP" "$TARGET"; fi
    exit 1
fi
nohup "$TARGET/$EXE" >/dev/null 2>&1 &
child=$!
sleep 1
if ! kill -0 "$child" 2>/dev/null; then
    mv "$TARGET" "$NEW" || exit 1
    if [ -d "$BACKUP" ]; then mv "$BACKUP" "$TARGET"; fi
    exit 1
fi
if [ -d "$BACKUP" ]; then rm -rf "$BACKUP"; fi
rm -rf "$STAGING"
rm -- "$0"
""";
        File.WriteAllText(path, OperatingSystem.IsWindows() ? windows.ReplaceLineEndings("\r\n") : unix.ReplaceLineEndings("\n"));
    }

    private static string GetUpdaterScriptPath(string extension)
    {
        var dir = Path.Combine(Path.GetTempPath(), "ManifestFinch", "Updater");
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, $"update-{Guid.NewGuid():N}{extension}");
    }


    private static void CleanupOldUpdateFolders(string keepFolder)
    {
        var updateRoot = GetBaseUpdateRoot();
        var keepFullPath = Path.GetFullPath(keepFolder);
        var updateRootFullPath = Path.GetFullPath(updateRoot);

        if (!keepFullPath.StartsWith(updateRootFullPath, StringComparison.OrdinalIgnoreCase))
            return;

        foreach (var directory in Directory.EnumerateDirectories(updateRootFullPath))
        {
            var directoryFullPath = Path.GetFullPath(directory);
            if (directoryFullPath.Equals(keepFullPath, StringComparison.OrdinalIgnoreCase))
                continue;

            try
            {
                Directory.Delete(directoryFullPath, recursive: true);
            }
            catch
            {
                // Cleanup is best-effort; stale update folders should not block installation.
            }
        }
    }

    public static void OpenFolder(string folderPath)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = folderPath,
                UseShellExecute = true
            };
            Process.Start(psi);
        }
        catch
        {
            // ignore
        }
    }

}

