# ManifestFinch

![Image](ManifestFinch.Desktop/Assets/ManifestFinch.png?raw=true)

ManifestFinch, formerly DepScope, is a cross-platform desktop app for Windows, macOS, and Linux that scans local projects for outdated dependencies across multiple ecosystems.
It is built with **.NET 10** and **Avalonia UI**.

ManifestFinch is local-first: project files are read from your machine, source code is not uploaded, and startup update checks are disabled by default. Registry lookups can also be disabled with offline/private mode.

This project started as a personal tool to help me keep my own projects up to date and easier to review. I developed it for my own workflow, with OpenAI assistance used for parts of the implementation, review, and documentation process. I am publishing it because it may also help other developers monitor dependencies, spot outdated packages, and keep projects safer.

![Version](https://img.shields.io/badge/version-1.1.0-blue)
![.NET](https://img.shields.io/badge/.NET-10.0-5C2D91?logo=dotnet)
![Platform](https://img.shields.io/badge/platform-Windows-blue)
![Platform](https://img.shields.io/badge/Linux-FCC624?style=flat&logo=linux&logoColor=black)
![Platform](https://img.shields.io/badge/macOS-000000?style=flat&logo=apple&logoColor=white)

## Status

[![CI](https://github.com/Scippie/manifestfinch/actions/workflows/ci.yml/badge.svg)](https://github.com/Scippie/manifestfinch/actions/workflows/ci.yml)
[![Release](https://github.com/Scippie/manifestfinch/actions/workflows/release.yml/badge.svg)](https://github.com/Scippie/manifestfinch/actions/workflows/release.yml)
[![Latest release](https://img.shields.io/github/v/release/Scippie/manifestfinch)](https://github.com/Scippie/manifestfinch/releases)

## Features

- **Multi-root scanning**
  - Add multiple folders, repositories, solutions, or monorepos.
  - Each scanned root appears as a project group.
  - Select a repository to see dependencies for all of its tracked subprojects, with each row showing its source file.
  - Subprojects show their ecosystem and relative path. A discovered .NET project that fails to parse or open remains visible with the scan reason.
  - Removing a repository or stopping tracking a subproject requires confirmation. Child exclusions survive rescans and restarts.

- **Supported ecosystems**
  - **.NET**: `*.csproj` using NuGet package references.
  - **npm**: `package.json`, with installed versions from `package-lock.json`, `pnpm-lock.yaml`, or Yarn v1 `yarn.lock` when present.
  - **Python**: `requirements.txt`, `requirements/*.txt`, `Pipfile`, `pyproject.toml`, with installed versions from `Pipfile.lock` and `poetry.lock` when present.
  - **Java**: `pom.xml`, `build.gradle`, `build.gradle.kts`, with installed versions from `gradle.lockfile` when present.
  - **PHP**: `composer.json`, with installed versions from `composer.lock` when present.
  - **Go**: `go.mod` selected module versions.
  - **Rust**: `Cargo.toml`, with installed versions from `Cargo.lock` when present.
  - **GitHub Actions**: `.github/workflows/*.yml` and `.github/workflows/*.yaml` `uses:` references, including ref pinning status.

- **Dependency view**
  - Project tree on the left, package table on the right.
  - Compact workspace risk summary with project, package, update, vulnerability, and severity counts.
  - Update-first advisor that highlights the top packages to review.
  - Package columns include `Project`, `Current`, `Latest`, `Pinning`, `Vulnerabilities`, and `Update`. The detail panel shows declared and installed versions.
  - Update types: `None`, `Patch`, `Minor`, `Major`, `Unknown`.
  - Vulnerability status shows the highest known severity and advisory count when a package/version is matched.
  - Selected-package detail panel with package metadata, related security package counts, and structured advisory details.
  - Local per-project accepted-risk rules for selected package updates and advisories.
  - Filters: `All`, `Outdated`, `Major only`, `Minor+Major`.
  - Large project lists and package tables scroll inside the window.

- **Local-first privacy controls**
  - Startup update checks are disabled by default for new settings.
  - Offline/private mode scans local manifests without registry latest-version lookups.
  - Offline/private mode also blocks startup and manual GitHub update checks.
  - NuGet v3 source, npm registry, Go proxy, Python package index, Packagist metadata, Maven search API, crates.io API, and GitHub API URLs can be overridden for private or mirrored registries.

- **Background behavior**
  - Remembers scanned roots and rescans them on startup.
  - Optional auto-rescan every 10 minutes.
  - Timer rescans are skipped while another scan is already running.
  - Optional system tray mode.

- **Notifications**
  - Optional in-window summary notification after scans when the main window is visible.
  - Native OS notifications are intentionally not exposed yet.

- **Report export**
  - Export current scan results to an HTML report.
  - The report includes project/package rows, declared/installed/latest versions, update status, vulnerability status, and advisory details.
  - **Team review** adds repository baselines, shared policy findings, coverage notes, and HTML and JSON exports.

- **Updates**
  - Manual GitHub release check from Settings.
  - Optional auto-download of release archives.
  - Downloaded update archives must pass SHA-256 verification before extraction.
  - Verified updates are installed into a per-user app folder and ManifestFinch restarts automatically.

## Installation

1. Open the [Releases](https://github.com/Scippie/manifestfinch/releases) page.
2. Download the archive for your platform:
   - `ManifestFinch-win-x64.zip`
   - `ManifestFinch-linux-x64.zip`
   - `ManifestFinch-osx-x64.zip`
   - `ManifestFinch-osx-arm64.zip`
3. Optionally verify the archive with its matching checksum file:
   - `ManifestFinch-win-x64.zip.sha256`
   - `ManifestFinch-linux-x64.zip.sha256`
   - `ManifestFinch-osx-x64.zip.sha256`
   - `ManifestFinch-osx-arm64.zip.sha256`
4. Extract the archive and run the executable:
   - Windows: `ManifestFinch.Desktop.exe`
   - macOS: `ManifestFinch.Desktop`
   - Linux: `./ManifestFinch.Desktop`

On Linux or macOS you may need to mark the executable as runnable:

```bash
chmod +x ManifestFinch.Desktop
```

On macOS you may also need to allow the app in System Settings because release artifacts are not notarized yet.

### Upgrading from DepScope 1.0.4

Exit DepScope, including its tray process if enabled. Download the first ManifestFinch release and extract it to a new folder. Launch the renamed executable from there. The DepScope updater expects the old executable name, so this first upgrade uses a manual download.

On first launch, ManifestFinch copies the old settings when its own settings file is missing. Watched folders, custom order, exclusions, theme, and accepted advisories carry over. The original DepScope settings remain available. If autostart is enabled, ManifestFinch updates the existing startup entry to point at the new executable.

## Usage

1. Launch ManifestFinch.
2. Click **Open Folder...** and choose a repository, solution, or monorepo.
3. Add more folders with **Open Folder...**; existing scanned roots are kept.
4. Select a repository in the left tree to inspect dependencies across its subprojects, or select a subproject to narrow the view and see its scan status.
5. Use the filter dropdown to focus on outdated packages.
6. Use **Rescan** to immediately refresh saved roots without waiting for the automatic background rescan.
7. Use **Export HTML** to save the current scan results as a local report.
8. Select a child and click **Stop tracking <name>**, or select its group and click **Remove repository from watchlist**. Confirm the named target. To show excluded children again, select their group and click **Restore subprojects**.
9. Drag the grip beside a folder or subproject to reorder it among its siblings. You can also select a row and press **Alt+Up** or **Alt+Down**. ManifestFinch remembers the order after rescans and restarts.

Typical workflows:

- Scan one repository to quickly see outdated packages, major updates, and known OSV vulnerabilities.
- Add several repositories or monorepo roots and let ManifestFinch remember them across sessions.
- Use **Offline/private mode** when you want local manifest parsing without contacting registries, GitHub, or OSV.
- Configure registry/source URLs when your projects depend on private or mirrored package sources.
- Use GitHub Actions scanning to inspect workflow action refs and see whether newer tags or releases are available.
- Select a vulnerable package and click **Copy summary** to copy its source project, package, installed version, advisory IDs, severities, affected and fixed versions when known, and source links. **Open advisory** opens the same source URL. **Check incomplete** means at least one OSV query failed.
- Use the update-first advisor to prioritize critical/high vulnerabilities, then other vulnerable packages, normal updates, and unresolved checks.
- Accept selected package update or advisory alerts when you intentionally defer or accept that risk for a project; accepted items remain visible and can be restored.
- Export an HTML report when you need to share or archive the current dependency and vulnerability status.

## Team review

Select a repository or one of its subprojects, then click **Team review**. The review covers the whole tracked repository. Click **Save baseline**, then rescan and reopen the review to see added, removed, and changed dependencies plus new and resolved advisories. Baselines are saved per repository in the local ManifestFinch application-data folder. Replacing a baseline requires confirmation.

To share rules with a team, commit a file named `manifestfinch.policy.json` at the repository root. This example flags new high and critical advisories, requires full commit SHA pins for external GitHub Actions and reusable workflows, and records a temporary exception.

```json
{
  "schemaVersion": 1,
  "blockNewAdvisoriesAt": "high",
  "requireFullActionShas": true,
  "exceptions": [
    {
      "rule": "unpinnedAction",
      "projectPath": ".github/workflows/ci.yml",
      "subject": "actions/checkout",
      "reason": "Approved while the workflow pin is reviewed",
      "expiresOn": "2027-01-15"
    }
  ]
}
```

Set `blockNewAdvisoriesAt` to `low`, `medium`, `high`, or `critical`. Omit it to evaluate only SHA pinning. For an advisory exception, use `newAdvisory` as the rule and the report's advisory ID as the subject. Exception paths match the reported project path exactly and use forward slashes. An exception is valid through its expiry date in UTC. Desktop **Accept** actions remain personal preferences and have no effect on the shared policy.

The advisory rule needs a baseline and online advisory coverage. Missing checks, local exclusions, and scan errors can make a result **Incomplete**. When the data cannot establish that an advisory is new or resolved, the comparison marks it as unverified. The SHA pin rule can run offline against the workflow references found by the scanner. Open the full HTML or JSON export to see all findings and exceptions, including expired ones. Reports use repository-relative project paths and are saved where you choose.

## Settings

Use the **Light/Dark** switch in the toolbar to change appearance. ManifestFinch remembers your choice.

The Settings flyout includes:

- Offline/private mode.
- NuGet v3 source URL.
- npm registry URL.
- Go proxy URL.
- Python package index URL.
- Packagist metadata URL.
- Maven search API URL.
- crates.io API URL.
- GitHub API URL.
- Start with system.
- Use system tray / close to tray.
- Auto-rescan.
- Check for updates on start.
- Auto-download updates.
- Manual update check.
- Show notifications after scan.

Settings are stored per user in the operating system application-data folder.
Accepted-risk rules are also stored per user and apply to the matching project path, ecosystem, and package/advisory.

Verified updates are installed per user:

- Windows: `%LocalAppData%\Programs\ManifestFinch`
- macOS/Linux: the user-local application data folder under `ManifestFinch/Programs/ManifestFinch`

Temporary downloaded update files are staged under the user-local `ManifestFinch/Updates` folder. ManifestFinch keeps the latest staging folder and removes older staging folders after a verified download.

## Notes And Limitations

- Latest-version checks use public registries unless offline/private mode is enabled.
- Vulnerability checks use OSV.dev when offline/private mode is disabled and a concrete package version is available.
- Source overrides affect latest-version lookups for NuGet, npm, Go, Python, PHP/Packagist, Java/Maven, Rust/crates.io, and GitHub Actions.
- GitHub Actions workflow scanning detects external `uses:` references and checks GitHub repository tags through the configured GitHub API when latest-version lookups are enabled. Latest tag results are cached in memory for 12 hours per repository and GitHub API source to reduce repeated GitHub calls during rescans.
- GitHub Actions major-floating tags such as `v4` are treated as current until a newer major tag is available.
- For full SHA pins, **Current** shows the verified matching tag plus short SHA, or the short SHA alone when the tag is unresolved. **Pinning** shows **SHA pinned** independently of update status. Lookup uses up to ten pages of repository tags, and the details retain the full SHAs.
- To scan an Azure Function, Vue portal and workflows together, select their common repository root. ManifestFinch reads inline NuGet versions and simple declarations from the nearest `Directory.Packages.props` within that root. Unresolved versionless references are displayed as `(managed)`. A restored `obj/project.assets.json` can supply installed versions.
- GitHub Actions are not queried through OSV package vulnerability checks and show `N/A` in the vulnerability column.
- Source override URLs are stored in plain per-user settings; do not include credentials or tokens in those URLs.
- Private package names and versions may be sent to public registries or OSV.dev when latest-version or vulnerability checks are enabled.
- Version ranges, managed versions, BOMs, path dependencies, and git dependencies are handled conservatively.
- Python latest-version classification prefers `Pipfile.lock` and `poetry.lock` installed versions when present.
- npm latest-version classification prefers `package-lock.json`, `pnpm-lock.yaml`, and Yarn v1 `yarn.lock` installed versions when present.
- PHP latest-version classification prefers `composer.lock` installed versions when present.
- Rust latest-version classification prefers `Cargo.lock` installed versions when present.
- Java Gradle latest-version classification prefers `gradle.lockfile` installed versions when present.
- Go uses selected module versions from `go.mod`; `go.sum` is checksum metadata and is not treated as a direct dependency lockfile.
- In ambiguous cases, ManifestFinch may show `Latest` as empty or `UpdateType` as `Unknown`.
- Rust latest-version support is still basic.
- Native OS notification center integration is intentionally not exposed yet. The dependency-free Windows balloon approach based on notification-area APIs was not reliable enough across normal app, Visual Studio debug, and tray scenarios, and script-based approaches such as PowerShell are avoided for security and enterprise-device policy reasons. A future implementation should use a reliable cross-platform notification provider or platform-specific integration with clear packaging requirements.
- Update download verification currently uses SHA-256 sidecar files, not code signing.

## Development

Prerequisites:

- .NET 10 SDK.
- Git.
- A supported desktop OS: Windows, macOS, or Linux.

Common commands:

```powershell
dotnet restore
dotnet build
dotnet run --project ManifestFinch.Desktop/ManifestFinch.Desktop.csproj
```

Run tests before committing code changes:

```powershell
dotnet test --solution ManifestFinch.sln
```

Project layout:

- `ManifestFinch.Core`: ecosystem handlers, dependency models, scan orchestration.
- `ManifestFinch.Desktop`: Avalonia UI, view models, settings, tray integration, notifications, update checks.
- `.github/workflows/ci.yml`: restore/build validation.
- `.github/workflows/release.yml`: tagged release build for Windows, Linux, and macOS.

## Release Notes For Maintainers

Version numbers are stored in:

- `ManifestFinch.Core/ManifestFinch.Core.csproj`
- `ManifestFinch.Desktop/ManifestFinch.Desktop.csproj`

Release workflow assets use stable names:

- `ManifestFinch-win-x64.zip`
- `ManifestFinch-linux-x64.zip`
- `ManifestFinch-osx-x64.zip`
- `ManifestFinch-osx-arm64.zip`

Each archive must be published with a matching `.sha256` sidecar. The auto-download path requires the checksum to exist and match before extraction.

Auto-install uses an external updater handoff so the running ManifestFinch process can exit before files are replaced.

Tagged release builds run restore, Release build, and tests before publishing platform archives.

GitHub release notes are generated automatically from `CHANGELOG.md`. Before pushing a release tag such as `v1.0.1`, add a matching changelog section:

```markdown
## [1.0.1] - 2026-...
```

The release workflow extracts that section and uses it as the GitHub Release description.

## Contributing

Contributions are welcome.

- Open issues for bugs and feature requests.
- Discuss broad changes before starting a large PR.
- Keep PRs focused and reviewable.
- Preserve cross-platform behavior.
- Avoid adding packages unless the dependency is justified.
- Update README or CHANGELOG when behavior changes.

See [CONTRIBUTING.md](./CONTRIBUTING.md) for contribution guidelines.

## License

ManifestFinch is source-available under a non-commercial license. You may use, modify, and share the software for personal, educational, or internal business purposes, but commercial use requires prior written permission from the author. See [License.txt](./License.txt) for details.
