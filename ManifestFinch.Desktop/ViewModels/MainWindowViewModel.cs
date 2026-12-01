using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using ManifestFinch.Core;
using ManifestFinch.Core.Ecosystems;
using ManifestFinch.Core.Models;
using ManifestFinch.Core.Review;
using ManifestFinch.Desktop.Settings;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Styling;
using ManifestFinch.Desktop.Services;
using System.Reflection;

namespace ManifestFinch.Desktop.ViewModels;

public enum PackageFilter
{
    All,
    Outdated,
    MajorOnly,
    MinorOrMajor
}

public sealed class MainWindowViewModel : INotifyPropertyChanged
{
    private static readonly StringComparer PathComparer =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private readonly InspectionService _inspectionService;
    private readonly Action<bool> _setAutostart;
    private readonly SemaphoreSlim _scanGate = new(1, 1);

    private readonly string _settingsPath;
    private UserSettings _settings = new();

    private ProjectInfo? _selectedProject;
    private PackageRow? _selectedPackageRow;
    private PackageDetail? _selectedPackageDetail;
    private string _statusMessage = "Select a folder to scan...";

    private bool _isScanning;
    public bool IsScanning
    {
        get => _isScanning;
        set
        {
            if (value != _isScanning)
            {
                _isScanning = value;
                OnPropertyChanged(nameof(CanRemoveSelection));
                OnPropertyChanged(nameof(CanReviewRepository));
                OnPropertyChanged();
            }
        }
    }

    private bool _isDarkMode = true;
    private bool _offlineMode;
    private string _nuGetSourceUrl = string.Empty;
    private string _npmRegistryBaseUrl = string.Empty;
    private string _goProxyBaseUrl = string.Empty;
    private string _pythonPackageIndexBaseUrl = string.Empty;
    private string _packagistMetadataBaseUrl = string.Empty;
    private string _mavenSearchBaseUrl = string.Empty;
    private string _cratesApiBaseUrl = string.Empty;
    private string _gitHubApiBaseUrl = string.Empty;
    private bool _startWithSystem;
    private bool _useSystemTray;
    private bool _autoRescan;
    private bool _checkUpdatesOnStart;
    private bool _autoDownloadUpdates;
    private bool _enableNotifications;

    public bool EnableNotifications
    {
        get => _enableNotifications;
        set
        {
            if (value != _enableNotifications)
            {
                _enableNotifications = value;
                OnPropertyChanged();

                _settings.EnableNotifications = value;
                SaveSettings();
            }
        }
    }

    private int _lastOutdatedProjects;
    private int _lastOutdatedPackages;

    public event Action<int, int>? OutdatedSummaryChanged;

    public string AppVersion { get; } =
        Assembly.GetEntryAssembly()?
            .GetName().Version?.ToString(3) ?? "0.0.0";

    public ObservableCollection<ProjectGroup> ProjectGroups { get; } = new();
    public ObservableCollection<ProjectInfo> Projects { get; } = new();
    public ObservableCollection<UpdateRecommendation> UpdateRecommendations { get; } = new();

    public bool CanExportReport => Projects.Any();
    public bool HasUpdateRecommendations => UpdateRecommendations.Any();

    private WorkspaceRiskSummary _riskSummary = WorkspaceRiskSummary.Empty;
    public WorkspaceRiskSummary RiskSummary
    {
        get => _riskSummary;
        private set
        {
            if (!Equals(value, _riskSummary))
            {
                _riskSummary = value;
                OnPropertyChanged();
            }
        }
    }

    public ProjectInfo? SelectedProject
    {
        get => _selectedProject;
        set
        {
            if (!Equals(value, _selectedProject))
            {
                _selectedProject = value;
                if (value is not null || _selectedTreeItem is ProjectInfo) SelectedTreeItem = value;
                SelectedPackage = null;
                OnPropertyChanged();
            }
        }
    }

    public PackageRef? SelectedPackage
    {
        get => SelectedPackageRow?.Package;
        set => SelectedPackageRow = value is null ? null : new PackageRow(SelectedProject, value);
    }

    private ProjectInfo? SelectedPackageProject => SelectedPackageRow?.Project;

    public PackageRow? SelectedPackageRow
    {
        get => _selectedPackageRow;
        set
        {
            if (!Equals(value, _selectedPackageRow))
            {
                _selectedPackageRow = value;
                RefreshSelectedPackageDetail();
                OnPropertyChanged();
                OnPropertyChanged(nameof(SelectedPackage));
                OnPropertyChanged(nameof(HasSelectedVulnerabilityAdvisories));
                OnPropertyChanged(nameof(SelectedVulnerabilityAdvisories));
            }
        }
    }

    public PackageDetail? SelectedPackageDetail
    {
        get => _selectedPackageDetail;
        private set
        {
            if (!Equals(value, _selectedPackageDetail))
            {
                _selectedPackageDetail = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(HasSelectedPackageDetail));
            }
        }
    }

    public bool HasSelectedPackageDetail => SelectedPackageDetail is not null;
    public string? ScanCoverageMessage => SelectedTreeItem switch
    {
        ProjectInfo { ScanIssue: { } issue } => issue,
        ProjectInfo { Ecosystem: Ecosystem.DotNet, Packages.Count: 0 } => "No PackageReference entries found in this project file.",
        ProjectInfo { Packages.Count: 0 } => "No dependencies found in this project.",
        ProjectGroup root => $"{root.Projects.Count} projects · {root.Projects.Sum(project => project.Packages.Count)} dependencies · {root.Projects.Count(project => project.ScanIssue is not null)} scan issues",
        _ => null
    };

    public bool HasSelectedVulnerabilityAdvisories =>
        SelectedPackage?.VulnerabilityAdvisories.Count > 0 ||
        !string.IsNullOrWhiteSpace(SelectedPackage?.VulnerabilityIds);

    public string SelectedVulnerabilityAdvisories =>
        SelectedPackage is null
            ? string.Empty
            : SelectedPackage.VulnerabilityAdvisories.Count > 0
                ? string.Join(Environment.NewLine, SelectedPackage.VulnerabilityAdvisories.Select(a => a.DisplayText))
                : SelectedPackage.VulnerabilityIds ?? string.Empty;

    public bool CanSuppressSelectedPackageUpdate =>
        SelectedPackageProject is not null &&
        SelectedPackage is not null &&
        (SelectedPackage.UpdateType is VersionUpdateType.Patch or VersionUpdateType.Minor or VersionUpdateType.Major) &&
        !SuppressionRules.IsPackageUpdateSuppressed(_settings.SuppressionRules, SelectedPackageProject, SelectedPackage);

    public bool CanClearSelectedPackageUpdateSuppression =>
        SelectedPackageProject is not null &&
        SelectedPackage is not null &&
        SuppressionRules.IsPackageUpdateSuppressed(_settings.SuppressionRules, SelectedPackageProject, SelectedPackage);

    public bool CanSuppressSelectedPackageAdvisories =>
        SelectedPackageProject is not null &&
        SelectedPackage is not null &&
        SuppressionRules.GetAdvisoryIds(SelectedPackage).Any(id =>
            !SuppressionRules.IsAdvisorySuppressed(_settings.SuppressionRules, SelectedPackageProject, SelectedPackage, id));

    public bool CanClearSelectedPackageAdvisorySuppressions =>
        SelectedPackageProject is not null &&
        SelectedPackage is not null &&
        SuppressionRules.GetAdvisoryIds(SelectedPackage).Any(id =>
            SuppressionRules.IsAdvisorySuppressed(_settings.SuppressionRules, SelectedPackageProject, SelectedPackage, id));

    private object? _selectedTreeItem;
    public object? SelectedTreeItem
    {
        get => _selectedTreeItem;
        set
        {
            if (!Equals(value, _selectedTreeItem))
            {
                _selectedTreeItem = value;

                SelectedProject = value as ProjectInfo;
                SelectedPackageRow = null;
                OnPropertyChanged();
                NotifyPackageScopeChanged();
                OnPropertyChanged(nameof(RemoveLabel));
                OnPropertyChanged(nameof(CanRemoveSelection));
                OnPropertyChanged(nameof(CanRestoreSubprojects));
                OnPropertyChanged(nameof(CanReviewRepository));
            }
        }
    }


    public string RemoveLabel => SelectedTreeItem is ProjectInfo child
        ? $"Stop tracking {child.Name}" : "Remove repository from watchlist";
    public bool CanRemoveSelection => !IsScanning && SelectedTreeItem is ProjectGroup or ProjectInfo;
    public bool CanRestoreSubprojects => SelectedTreeItem is ProjectGroup g && _settings.ExcludedProjects.ContainsKey(g.RootPath);
    public bool CanReviewRepository => !IsScanning && SelectedTreeItem is ProjectGroup or ProjectInfo;

    private IEnumerable<PackageRow> PackageRows => SelectedTreeItem switch
    {
        ProjectGroup group => group.Projects.SelectMany(project => project.Packages.Select(package => new PackageRow(project, package))),
        ProjectInfo project => project.Packages.Select(package => new PackageRow(project, package)),
        _ => Enumerable.Empty<PackageRow>()
    };

    public IEnumerable<PackageRef> SelectedPackages => PackageRows.Select(row => row.Package);
    public IEnumerable<PackageRef> FilteredPackages => FilteredPackageRows.Select(row => row.Package);

    public IEnumerable<PackageRow> FilteredPackageRows => SelectedFilter switch
    {
        PackageFilter.Outdated => PackageRows.Where(row => row.Package.UpdateType is VersionUpdateType.Patch or VersionUpdateType.Minor or VersionUpdateType.Major),
        PackageFilter.MajorOnly => PackageRows.Where(row => row.Package.UpdateType == VersionUpdateType.Major),
        PackageFilter.MinorOrMajor => PackageRows.Where(row => row.Package.UpdateType is VersionUpdateType.Minor or VersionUpdateType.Major),
        _ => PackageRows
    };

    private void NotifyPackageScopeChanged()
    {
        OnPropertyChanged(nameof(ScanCoverageMessage));
        OnPropertyChanged(nameof(SelectedPackages));
        OnPropertyChanged(nameof(FilteredPackages));
        OnPropertyChanged(nameof(FilteredPackageRows));
    }

    public PackageFilter[] AvailableFilters { get; } =
        (PackageFilter[])Enum.GetValues(typeof(PackageFilter));

    private PackageFilter _selectedFilter = PackageFilter.All;
    public PackageFilter SelectedFilter
    {
        get => _selectedFilter;
        set
        {
            if (value != _selectedFilter)
            {
                _selectedFilter = value;
                SelectedPackage = null;
                OnPropertyChanged();
                NotifyPackageScopeChanged();
            }
        }
    }

    public async Task RescanSavedRootsAsync(CancellationToken ct = default)
    {
        await _scanGate.WaitAsync(ct);
        IsScanning = true;
        StatusMessage = "Rescanning saved roots...";
        try
        {
            ProjectGroups.Clear();
            Projects.Clear();
            RefreshWorkspaceRiskSummary();
            SelectedTreeItem = null;
            SelectedPackage = null;
            NotifyPackageScopeChanged();

            foreach (var root in _settings.RecentRoots.ToList())
            {
                var group = await BuildProjectGroupAsync(
                    root,
                    ct,
                    includeLatestVersions: !OfflineMode,
                    retryUnresolvedLatestVersions: false);
                if (group is not null)
                {
                    ProjectGroups.Add(group);
                    RebuildFlatProjects();

                    if (SelectedTreeItem is null)
                        SelectedProject = group.Projects.FirstOrDefault() ?? Projects.FirstOrDefault();

                    StatusMessage = $"Loaded {ProjectGroups.Count} root(s), {Projects.Count} project(s).";
                    NotifyPackageScopeChanged();
                }
            }

            if (!Projects.Any())
            {
                SelectedProject = null;
                SelectedPackage = null;
                StatusMessage = "No saved projects found. Select a folder to scan.";
            }
            else
            {
                StatusMessage = $"Loaded {_settings.RecentRoots.Count} saved root(s), {Projects.Count} project(s).";
            }

            UpdateOutdatedSummaryAndNotify(force: true);

            NotifyPackageScopeChanged();
        }
        finally
        {
            IsScanning = false;
            _scanGate.Release();
        }
    }

    public async Task RescanSavedRootsInBackgroundAsync(bool manual = false, CancellationToken ct = default)
    {
        await _scanGate.WaitAsync(ct);
        IsScanning = true;
        StatusMessage = manual ? "Rescanning saved roots..." : "Auto-rescanning saved roots...";
        try
        {
            var nextGroups = new List<ProjectGroup>();

            foreach (var root in _settings.RecentRoots.ToList())
            {
                var group = await BuildProjectGroupAsync(
                    root,
                    ct,
                    includeLatestVersions: !OfflineMode,
                    retryUnresolvedLatestVersions: true);
                if (group is not null)
                    nextGroups.Add(group);
            }

            var selectedProjectPath = SelectedProject?.Path;
            var selectedRootPath = (SelectedTreeItem as ProjectGroup)?.RootPath;
            ProjectGroups.Clear();
            foreach (var group in nextGroups)
                ProjectGroups.Add(group);

            RebuildFlatProjects();

            if (Projects.Any())
            {
                if (ProjectGroups.FirstOrDefault(g => g.RootPath == selectedRootPath) is { } selectedRoot)
                    SelectedTreeItem = selectedRoot;
                else
                    SelectedProject = Projects.FirstOrDefault(p => p.Path == selectedProjectPath) ?? Projects.First();
                StatusMessage = manual
                    ? $"Rescan complete. Loaded {ProjectGroups.Count} root(s), {Projects.Count} project(s)."
                    : $"Auto-rescan complete. Loaded {ProjectGroups.Count} root(s), {Projects.Count} project(s).";
            }
            else
            {
                SelectedProject = null;
                SelectedPackage = null;
                StatusMessage = manual
                    ? "Rescan complete. No saved projects found."
                    : "Auto-rescan complete. No saved projects found.";
            }

            UpdateOutdatedSummaryAndNotify(force: manual);
            NotifyPackageScopeChanged();
        }
        finally
        {
            IsScanning = false;
            _scanGate.Release();
        }
    }


    public string StatusMessage
    {
        get => _statusMessage;
        set
        {
            if (value != _statusMessage)
            {
                _statusMessage = value;
                OnPropertyChanged();
            }
        }
    }

    public MainWindowViewModel()
        : this(settingsPath: null, inspectionService: null, setAutostart: null)
    {
    }

    internal MainWindowViewModel(
        string? settingsPath,
        InspectionService? inspectionService,
        Action<bool>? setAutostart)
    {
        _inspectionService = inspectionService ?? CreateDefaultInspectionService();
        _setAutostart = setAutostart ?? AutostartService.SetAutostart;

        _settingsPath = settingsPath ?? GetSettingsPath("ManifestFinch");
        var legacyPath = settingsPath is null ? GetSettingsPath("DepScope") : null;
        if (legacyPath is not null)
            MigrateLegacySettings(_settingsPath, legacyPath);
        LoadSettings(legacyPath);

        _isDarkMode = _settings.DarkMode;
        _offlineMode = _settings.OfflineMode;
        _nuGetSourceUrl = _settings.NuGetSourceUrl ?? string.Empty;
        _npmRegistryBaseUrl = _settings.NpmRegistryBaseUrl ?? string.Empty;
        _goProxyBaseUrl = _settings.GoProxyBaseUrl ?? string.Empty;
        _pythonPackageIndexBaseUrl = _settings.PythonPackageIndexBaseUrl ?? string.Empty;
        _packagistMetadataBaseUrl = _settings.PackagistMetadataBaseUrl ?? string.Empty;
        _mavenSearchBaseUrl = _settings.MavenSearchBaseUrl ?? string.Empty;
        _cratesApiBaseUrl = _settings.CratesApiBaseUrl ?? string.Empty;
        _gitHubApiBaseUrl = _settings.GitHubApiBaseUrl ?? string.Empty;
        _startWithSystem = _settings.StartWithSystem;
        _useSystemTray = _settings.UseSystemTray;
        _autoRescan = _settings.AutoRescan;
        _checkUpdatesOnStart = _settings.CheckUpdatesOnStart;
        _autoDownloadUpdates = _settings.AutoDownloadUpdates;
        _enableNotifications = _settings.EnableNotifications;
        var app = Application.Current;
        if (app is not null)
            app.RequestedThemeVariant = _isDarkMode ? ThemeVariant.Dark : ThemeVariant.Light;

        _setAutostart(_startWithSystem);
    }

    private static InspectionService CreateDefaultInspectionService()
    {
        var handlers = new IEcosystemHandler[]
        {
            new DotNetEcosystemHandler(),
            new NpmEcosystemHandler(),
            new PythonEcosystemHandler(),
            new JavaEcosystemHandler(),
            new PhpEcosystemHandler(),
            new GoEcosystemHandler(),
            new RustEcosystemHandler(),
            new GitHubActionsEcosystemHandler()
        };
        return new InspectionService(handlers);
    }

    private static string GetSettingsPath(string appName) =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), appName, "settings.json");

    internal static void MigrateLegacySettings(string settingsPath, string legacySettingsPath)
    {
        if (File.Exists(settingsPath) || !File.Exists(legacySettingsPath))
            return;

        var stagingPath = $"{settingsPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(settingsPath)!);
            File.Copy(legacySettingsPath, stagingPath);
            File.Move(stagingPath, settingsPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // LoadSettings can still read the old file when copying it fails.
        }
        finally
        {
            try { File.Delete(stagingPath); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    private void LoadSettings(string? legacyPath)
    {
        try
        {
            var source = File.Exists(_settingsPath) ? _settingsPath : legacyPath;
            if (source is not null && File.Exists(source))
            {
                var json = File.ReadAllText(source);
                _settings = JsonSerializer.Deserialize<UserSettings>(json) ?? new UserSettings();
                _settings.RecentRoots ??= new();
                _settings.SubprojectOrder = new(_settings.SubprojectOrder ?? new(), PathComparer);
                _settings.SuppressionRules ??= new List<SuppressionRule>();
                _settings.ExcludedProjects = new(_settings.ExcludedProjects ?? new(), OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            }
            else
            {
                _settings = new UserSettings();
            }
        }
        catch
        {
            _settings = new UserSettings();
        }
    }

    private bool SaveSettings()
    {
        var temporaryPath = $"{_settingsPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            var settingsDir = Path.GetDirectoryName(_settingsPath);
            if (!string.IsNullOrWhiteSpace(settingsDir))
                Directory.CreateDirectory(settingsDir);

            var json = JsonSerializer.Serialize(_settings, new JsonSerializerOptions
            {
                WriteIndented = true
            });
            File.WriteAllText(temporaryPath, json);
            File.Move(temporaryPath, _settingsPath, overwrite: true);
            return true;
        }
        catch
        {
            try { File.Delete(temporaryPath); }
            catch { /* Leave existing settings in place if staging fails. */ }
            return false;
        }
    }

    public bool IsDarkMode
    {
        get => _isDarkMode;
        set
        {
            if (value != _isDarkMode)
            {
                _isDarkMode = value;
                OnPropertyChanged();

                _settings.DarkMode = value;
                SaveSettings();

                var app = Application.Current;
                if (app is not null)
                {
                    app.RequestedThemeVariant = value ? ThemeVariant.Dark : ThemeVariant.Light;
                }
            }
        }
    }

    public bool OfflineMode
    {
        get => _offlineMode;
        set
        {
            if (value != _offlineMode)
            {
                _offlineMode = value;
                OnPropertyChanged();

                _settings.OfflineMode = value;
                SaveSettings();
            }
        }
    }

    public string NuGetSourceUrl
    {
        get => _nuGetSourceUrl;
        set
        {
            var normalizedValue = value ?? string.Empty;
            if (normalizedValue != _nuGetSourceUrl)
            {
                _nuGetSourceUrl = normalizedValue;
                OnPropertyChanged();

                _settings.NuGetSourceUrl = normalizedValue;
                SaveSettings();
            }
        }
    }

    public string NpmRegistryBaseUrl
    {
        get => _npmRegistryBaseUrl;
        set
        {
            var normalizedValue = value ?? string.Empty;
            if (normalizedValue != _npmRegistryBaseUrl)
            {
                _npmRegistryBaseUrl = normalizedValue;
                OnPropertyChanged();

                _settings.NpmRegistryBaseUrl = normalizedValue;
                SaveSettings();
            }
        }
    }

    public string GoProxyBaseUrl
    {
        get => _goProxyBaseUrl;
        set
        {
            var normalizedValue = value ?? string.Empty;
            if (normalizedValue != _goProxyBaseUrl)
            {
                _goProxyBaseUrl = normalizedValue;
                OnPropertyChanged();

                _settings.GoProxyBaseUrl = normalizedValue;
                SaveSettings();
            }
        }
    }

    public string PythonPackageIndexBaseUrl
    {
        get => _pythonPackageIndexBaseUrl;
        set
        {
            var normalizedValue = value ?? string.Empty;
            if (normalizedValue != _pythonPackageIndexBaseUrl)
            {
                _pythonPackageIndexBaseUrl = normalizedValue;
                OnPropertyChanged();

                _settings.PythonPackageIndexBaseUrl = normalizedValue;
                SaveSettings();
            }
        }
    }

    public string PackagistMetadataBaseUrl
    {
        get => _packagistMetadataBaseUrl;
        set
        {
            var normalizedValue = value ?? string.Empty;
            if (normalizedValue != _packagistMetadataBaseUrl)
            {
                _packagistMetadataBaseUrl = normalizedValue;
                OnPropertyChanged();

                _settings.PackagistMetadataBaseUrl = normalizedValue;
                SaveSettings();
            }
        }
    }

    public string MavenSearchBaseUrl
    {
        get => _mavenSearchBaseUrl;
        set
        {
            var normalizedValue = value ?? string.Empty;
            if (normalizedValue != _mavenSearchBaseUrl)
            {
                _mavenSearchBaseUrl = normalizedValue;
                OnPropertyChanged();

                _settings.MavenSearchBaseUrl = normalizedValue;
                SaveSettings();
            }
        }
    }

    public string CratesApiBaseUrl
    {
        get => _cratesApiBaseUrl;
        set
        {
            var normalizedValue = value ?? string.Empty;
            if (normalizedValue != _cratesApiBaseUrl)
            {
                _cratesApiBaseUrl = normalizedValue;
                OnPropertyChanged();

                _settings.CratesApiBaseUrl = normalizedValue;
                SaveSettings();
            }
        }
    }

    public string GitHubApiBaseUrl
    {
        get => _gitHubApiBaseUrl;
        set
        {
            var normalizedValue = value ?? string.Empty;
            if (normalizedValue != _gitHubApiBaseUrl)
            {
                _gitHubApiBaseUrl = normalizedValue;
                OnPropertyChanged();

                _settings.GitHubApiBaseUrl = normalizedValue;
                SaveSettings();
            }
        }
    }

    private RegistrySourceOptions CreateRegistrySourceOptions()
    {
        return new RegistrySourceOptions
        {
            NuGetSourceUrl = NuGetSourceUrl,
            NpmRegistryBaseUrl = NpmRegistryBaseUrl,
            GoProxyBaseUrl = GoProxyBaseUrl,
            PythonPackageIndexBaseUrl = PythonPackageIndexBaseUrl,
            PackagistMetadataBaseUrl = PackagistMetadataBaseUrl,
            MavenSearchBaseUrl = MavenSearchBaseUrl,
            CratesApiBaseUrl = CratesApiBaseUrl,
            GitHubApiBaseUrl = GitHubApiBaseUrl
        };
    }

    public bool StartWithSystem
    {
        get => _startWithSystem;
        set
        {
            if (value != _startWithSystem)
            {
                _startWithSystem = value;
                OnPropertyChanged();

                _settings.StartWithSystem = value;
                SaveSettings();

                _setAutostart(value);
            }
        }
    }

    public bool UseSystemTray
    {
        get => _useSystemTray;
        set
        {
            if (value != _useSystemTray)
            {
                _useSystemTray = value;
                OnPropertyChanged();

                _settings.UseSystemTray = value;
                SaveSettings();
                // TrayIcon will be enabled/disabled from MainWindow code-behind
            }
        }
    }

    public bool AutoRescan
    {
        get => _autoRescan;
        set
        {
            if (value != _autoRescan)
            {
                _autoRescan = value;
                OnPropertyChanged();

                _settings.AutoRescan = value;
                SaveSettings();
                // Timer start/stop is handled in MainWindow
            }
        }
    }

    public bool CheckUpdatesOnStart
    {
        get => _checkUpdatesOnStart;
        set
        {
            if (value != _checkUpdatesOnStart)
            {
                _checkUpdatesOnStart = value;
                OnPropertyChanged();
                _settings.CheckUpdatesOnStart = value;
                SaveSettings();
            }
        }
    }

    public bool AutoDownloadUpdates
    {
        get => _autoDownloadUpdates;
        set
        {
            if (value != _autoDownloadUpdates)
            {
                _autoDownloadUpdates = value;
                OnPropertyChanged();

                _settings.AutoDownloadUpdates = value;
                SaveSettings();
            }
        }
    }



    public async Task ScanFolderAsync(string folderPath, bool append = false, CancellationToken ct = default)
    {
        await _scanGate.WaitAsync(ct);
        IsScanning = true;
        StatusMessage = $"Scanning {folderPath}...";
        try
        {
            var savedIndex = _settings.RecentRoots.FindIndex(root => PathComparer.Equals(root, folderPath));
            if (savedIndex >= 0)
                folderPath = _settings.RecentRoots[savedIndex];

            var nextGroup = await BuildProjectGroupAsync(
                folderPath,
                ct,
                includeLatestVersions: !OfflineMode,
                retryUnresolvedLatestVersions: false);

            if (!append)
            {
                ProjectGroups.Clear();
                Projects.Clear();
                RefreshWorkspaceRiskSummary();
                SelectedTreeItem = null;
                SelectedPackage = null;
                NotifyPackageScopeChanged();
                _settings.RecentRoots.Clear();
                savedIndex = -1;
            }

            var selectedRoot = SelectedTreeItem as ProjectGroup;
            if (ProjectGroups.FirstOrDefault(g => PathComparer.Equals(g.RootPath, folderPath)) is { } existing)
                ProjectGroups.Remove(existing);

            if (nextGroup is not null)
            {
                var index = savedIndex < 0
                    ? ProjectGroups.Count
                    : ProjectGroups.Count(group => _settings.RecentRoots.IndexOf(group.RootPath) < savedIndex);
                ProjectGroups.Insert(index, nextGroup);
            }

            RebuildFlatProjects();

            if (!string.IsNullOrWhiteSpace(folderPath) && savedIndex < 0)
            {
                _settings.RecentRoots.Add(folderPath);
                SaveSettings();
            }

            if (Projects.Any())
            {
                if (nextGroup is not null && selectedRoot is not null && PathComparer.Equals(selectedRoot.RootPath, nextGroup.RootPath))
                    SelectedTreeItem = nextGroup;
                else if (selectedRoot is not null && ProjectGroups.Contains(selectedRoot))
                    SelectedTreeItem = selectedRoot;
                else if (SelectedProject is null || !Projects.Contains(SelectedProject))
                    SelectedProject = nextGroup?.Projects.FirstOrDefault() ?? Projects.First();

                var groupName = nextGroup?.Name ?? GetRootDisplayName(folderPath);
                var groupProjectCount = nextGroup?.Projects.Count ?? 0;
                StatusMessage = $"Found {groupProjectCount} projects under {groupName}. Total projects: {Projects.Count}.";
            }
            else
            {
                StatusMessage = "No supported projects found in this folder.";
            }

            UpdateOutdatedSummaryAndNotify(force: true);

            NotifyPackageScopeChanged();
        }
        finally
        {
            IsScanning = false;
            _scanGate.Release();
        }
    }

    public async Task RetryUnresolvedLatestVersionsInBackgroundAsync(CancellationToken ct = default)
    {
        if (OfflineMode || !Projects.Any())
            return;

        await _scanGate.WaitAsync(ct);
        IsScanning = true;
        StatusMessage = "Rechecking unresolved latest versions...";
        try
        {
            var didRetry = await _inspectionService.RetryUnresolvedLatestVersionsAsync(
                Projects.ToList(),
                CreateRegistrySourceOptions(),
                ct);

            if (!didRetry)
            {
                StatusMessage = $"Loaded {ProjectGroups.Count} root(s), {Projects.Count} project(s).";
                return;
            }

            UpdateOutdatedSummaryAndNotify();
            RefreshWorkspaceRiskSummary();
            RefreshSelectedPackageDetail();
            OnPropertyChanged(nameof(ProjectGroups));
            OnPropertyChanged(nameof(Projects));
            NotifyPackageScopeChanged();
            StatusMessage = $"Latest-version recheck complete. Loaded {ProjectGroups.Count} root(s), {Projects.Count} project(s).";
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            StatusMessage = $"Loaded {ProjectGroups.Count} root(s), {Projects.Count} project(s).";
        }
        finally
        {
            IsScanning = false;
            _scanGate.Release();
        }
    }

    public async Task ExportHtmlReportAsync(string filePath, CancellationToken ct = default)
    {
        if (!CanExportReport)
        {
            StatusMessage = "No scan results to export.";
            return;
        }

        StatusMessage = "Exporting HTML report...";
        await HtmlReportService.WriteReportAsync(ProjectGroups, filePath, ct);
        StatusMessage = $"Exported HTML report to {Path.GetFileName(filePath)}.";
    }

    internal (string Root, RepositorySnapshot Snapshot, RepositoryReviewService Service)? CaptureSelectedRepositoryReview()
    {
        if (!CanReviewRepository)
            return null;

        var group = SelectedTreeItem is ProjectInfo child ? FindParent(child) : SelectedTreeItem as ProjectGroup;
        if (group is null || !ProjectGroups.Contains(group))
            return null;

        var gaps = group.DiscoveryIssues.Select(path => $"Could not enumerate {path}.");
        if (_settings.ExcludedProjects.TryGetValue(group.RootPath, out var excluded))
            gaps = gaps.Concat(excluded.Select(path =>
            {
                var normalized = path.Replace(Path.DirectorySeparatorChar, '/');
                return RepositoryPolicy.IsRepositoryPath(normalized)
                    ? $"Excluded from the watchlist: {normalized}." : "A locally excluded path is outside the review scope.";
            }));

        var snapshot = RepositorySnapshot.Capture(group.Name, group.RootPath, group.ScannedAtUtc, group.Projects, gaps);
        return (group.RootPath, snapshot, new RepositoryReviewService(_settingsPath));
    }

    public void SuppressSelectedPackageUpdate()
    {
        if (SelectedPackageProject is not { } project ||
            SelectedPackage is null ||
            !CanSuppressSelectedPackageUpdate)
        {
            return;
        }

        _settings.SuppressionRules.Add(CreatePackageUpdateSuppression(project, SelectedPackage));
        SaveSettings();
        RefreshSuppressionDerivedState();
        StatusMessage = $"Accepted update for {SelectedPackage.PackageName}.";
    }

    public void ClearSelectedPackageUpdateSuppression()
    {
        if (SelectedPackageProject is not { } project || SelectedPackage is null)
            return;

        var removed = _settings.SuppressionRules.RemoveAll(rule =>
            rule.Type == SuppressionRuleType.PackageUpdate &&
            string.Equals(rule.ProjectPath, project.Path, StringComparison.OrdinalIgnoreCase) &&
            rule.Ecosystem == SelectedPackage.Ecosystem &&
            string.Equals(rule.PackageName, SelectedPackage.PackageName, StringComparison.OrdinalIgnoreCase));

        if (removed == 0)
            return;

        SaveSettings();
        RefreshSuppressionDerivedState();
        StatusMessage = $"Restored update alert for {SelectedPackage.PackageName}.";
    }

    public void SuppressSelectedPackageAdvisories()
    {
        if (SelectedPackageProject is not { } project || SelectedPackage is null)
            return;

        var advisoryIds = SuppressionRules.GetAdvisoryIds(SelectedPackage)
            .Where(id => !SuppressionRules.IsAdvisorySuppressed(
                _settings.SuppressionRules,
                project,
                SelectedPackage,
                id))
            .ToList();

        if (advisoryIds.Count == 0)
            return;

        foreach (var advisoryId in advisoryIds)
            _settings.SuppressionRules.Add(CreateAdvisorySuppression(project, SelectedPackage, advisoryId));

        SaveSettings();
        RefreshSuppressionDerivedState();
        StatusMessage = $"Accepted {advisoryIds.Count} advisory alert(s) for {SelectedPackage.PackageName}.";
    }

    public void ClearSelectedPackageAdvisorySuppressions()
    {
        if (SelectedPackageProject is not { } project || SelectedPackage is null)
            return;

        var advisoryIds = SuppressionRules.GetAdvisoryIds(SelectedPackage);
        var removed = _settings.SuppressionRules.RemoveAll(rule =>
            rule.Type == SuppressionRuleType.Advisory &&
            string.Equals(rule.ProjectPath, project.Path, StringComparison.OrdinalIgnoreCase) &&
            rule.Ecosystem == SelectedPackage.Ecosystem &&
            string.Equals(rule.PackageName, SelectedPackage.PackageName, StringComparison.OrdinalIgnoreCase) &&
            advisoryIds.Contains(rule.AdvisoryId, StringComparer.OrdinalIgnoreCase));

        if (removed == 0)
            return;

        SaveSettings();
        RefreshSuppressionDerivedState();
        StatusMessage = $"Restored advisory alerts for {SelectedPackage.PackageName}.";
    }

    private async Task<ProjectGroup?> BuildProjectGroupAsync(
        string root,
        CancellationToken ct,
        bool includeLatestVersions,
        bool retryUnresolvedLatestVersions)
    {
        if (!Directory.Exists(root))
            return null;

        var group = new ProjectGroup(GetRootDisplayName(root), root);

        var discoveryIssues = new HashSet<string>(StringComparer.Ordinal);
        var projects = await _inspectionService.InspectRootAsync(
            root,
            ct,
            includeLatestVersions: includeLatestVersions,
            registrySourceOptions: CreateRegistrySourceOptions(),
            retryUnresolvedLatestVersions: retryUnresolvedLatestVersions,
            includeProject: p => !_settings.ExcludedProjects.TryGetValue(root, out var excluded) ||
                !excluded.Contains(Path.GetRelativePath(root, p.Path), OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal),
            reportDiscoveryIssue: path => discoveryIssues.Add(path.Replace(Path.DirectorySeparatorChar, '/')));

        group.ScannedAtUtc = DateTimeOffset.UtcNow;
        group.DiscoveryIssues = discoveryIssues.ToArray();

        var ranks = new Dictionary<string, int>(PathComparer);
        if (_settings.SubprojectOrder.TryGetValue(root, out var savedOrder) && savedOrder is not null)
            for (var index = 0; index < savedOrder.Count; index++)
                if (savedOrder[index] is { } key)
                    ranks.TryAdd(key, index);

        IEnumerable<ProjectInfo> visibleProjects = projects;
        if (ranks.Count > 0)
            visibleProjects = visibleProjects.OrderBy(project => ranks.GetValueOrDefault(SubprojectKey(root, project), int.MaxValue));

        foreach (var project in visibleProjects)
            group.Projects.Add(project);

        return group.Projects.Any() || group.DiscoveryIssues.Length > 0 || _settings.ExcludedProjects.ContainsKey(root) ? group : null;
    }

    private static string GetRootDisplayName(string root)
    {
        var trimmed = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var groupName = Path.GetFileName(trimmed);
        return string.IsNullOrEmpty(groupName) ? root : groupName;
    }

    private static string SubprojectKey(string root, ProjectInfo project) =>
        $"{project.Ecosystem}:{Path.GetRelativePath(root, project.Path)}";

    private ProjectGroup? FindParent(ProjectInfo project) =>
        ProjectGroups.FirstOrDefault(group => group.Projects.Contains(project));

    internal bool CanReorderProject(object? source, object? target)
    {
        if (IsScanning || ReferenceEquals(source, target))
            return false;

        return (source, target) switch
        {
            (ProjectGroup root, ProjectGroup other) => ProjectGroups.Contains(root) && ProjectGroups.Contains(other),
            (ProjectInfo project, ProjectInfo other) => FindParent(project)?.Projects.Contains(other) == true,
            _ => false
        };
    }

    internal bool ReorderProject(object source, object target, bool after)
    {
        if (!CanReorderProject(source, target))
            return false;

        var selected = SelectedTreeItem;
        var selectedPackage = SelectedPackageRow;
        bool moved;
        if (source is ProjectGroup root && target is ProjectGroup otherRoot)
        {
            var visibleSourceIndex = ProjectGroups.IndexOf(root);
            var destinationIndex = DropIndex(visibleSourceIndex, ProjectGroups.IndexOf(otherRoot), after);
            if (visibleSourceIndex == destinationIndex)
                return false;

            var order = new List<string>(_settings.RecentRoots);
            var sourceIndex = order.FindIndex(path => PathComparer.Equals(path, root.RootPath));
            var targetIndex = order.FindIndex(path => PathComparer.Equals(path, otherRoot.RootPath));
            if (sourceIndex < 0 || targetIndex < 0)
                return false;

            var oldOrder = _settings.RecentRoots;
            MoveRelative(order, sourceIndex, targetIndex, after);
            _settings.RecentRoots = order;
            moved = SaveSettings();
            if (moved)
                ProjectGroups.Move(visibleSourceIndex, destinationIndex);
            else
                _settings.RecentRoots = oldOrder;
        }
        else if (source is ProjectInfo project && target is ProjectInfo other && FindParent(project) is { } parent)
        {
            var sourceIndex = parent.Projects.IndexOf(project);
            var targetIndex = parent.Projects.IndexOf(other);
            var destinationIndex = DropIndex(sourceIndex, targetIndex, after);
            if (sourceIndex == destinationIndex)
                return false;

            var order = parent.Projects.Select(item => SubprojectKey(parent.RootPath, item)).ToList();
            MoveRelative(order, sourceIndex, targetIndex, after);
            _settings.SubprojectOrder.TryGetValue(parent.RootPath, out var oldOrder);
            if (oldOrder is not null)
                order.AddRange(oldOrder.Except(order, PathComparer).ToArray());
            _settings.SubprojectOrder[parent.RootPath] = order;
            moved = SaveSettings();
            if (moved)
                parent.Projects.Move(sourceIndex, destinationIndex);
            else if (oldOrder is not null)
                _settings.SubprojectOrder[parent.RootPath] = oldOrder;
            else
                _settings.SubprojectOrder.Remove(parent.RootPath);
        }
        else
        {
            return false;
        }

        if (moved)
        {
            RebuildFlatProjects();
            SelectedTreeItem = selected;
            NotifyPackageScopeChanged();
            SelectedPackageRow = selectedPackage;
        }
        StatusMessage = moved ? "Project order saved." : "Unable to save project order.";
        return moved;
    }

    internal bool MoveSelectedProject(int direction)
    {
        if (direction is not (-1 or 1))
            return false;

        var selected = SelectedTreeItem;
        object? target = selected switch
        {
            ProjectGroup root => ProjectGroups.ElementAtOrDefault(ProjectGroups.IndexOf(root) + direction),
            ProjectInfo child when FindParent(child) is { } parent =>
                parent.Projects.ElementAtOrDefault(parent.Projects.IndexOf(child) + direction),
            _ => null
        };
        return selected is not null && target is not null && ReorderProject(selected, target, direction > 0);
    }

    private static int DropIndex(int source, int target, bool after) =>
        target + (after ? 1 : 0) - (source < target ? 1 : 0);

    private static void MoveRelative(List<string> order, int source, int target, bool after)
    {
        var item = order[source];
        order.RemoveAt(source);
        order.Insert(DropIndex(source, target, after), item);
    }

    public Task RemoveSelectedProjectAsync()
    {
        if (!CanRemoveSelection) return Task.CompletedTask;
        if (SelectedTreeItem is ProjectGroup group && ProjectGroups.Contains(group))
        {
            ProjectGroups.Remove(group);
            _settings.RecentRoots.Remove(group.RootPath);
            _settings.ExcludedProjects.Remove(group.RootPath);
            _settings.SubprojectOrder.Remove(group.RootPath);
            StatusMessage = $"Stopped tracking {group.Name}.";
        }
        else if (SelectedTreeItem is ProjectInfo child &&
            ProjectGroups.FirstOrDefault(g => g.Projects.Contains(child)) is { } parent)
        {
            if (!_settings.ExcludedProjects.TryGetValue(parent.RootPath, out var excluded))
                _settings.ExcludedProjects[parent.RootPath] = excluded = new();
            excluded.Add(Path.GetRelativePath(parent.RootPath, child.Path));
            parent.Projects.Remove(child);
            StatusMessage = $"Stopped tracking {child.Name}.";
        }
        else return Task.CompletedTask;
        RebuildFlatProjects();
        SelectedTreeItem = null;
        SaveSettings();
        return Task.CompletedTask;
    }

    public async Task RestoreSubprojectsAsync()
    {
        if (IsScanning || SelectedTreeItem is not ProjectGroup group || !_settings.ExcludedProjects.Remove(group.RootPath)) return;
        SaveSettings();
        OnPropertyChanged(nameof(CanRestoreSubprojects));
        await RescanSavedRootsAsync();
    }


    private void RebuildFlatProjects()
    {
        Projects.Clear();
        foreach (var p in ProjectGroups.SelectMany(g => g.Projects))
            Projects.Add(p);

        RefreshWorkspaceRiskSummary();
    }

    private void RefreshWorkspaceRiskSummary()
    {
        RiskSummary = WorkspaceRiskSummary.FromProjects(Projects);
        RefreshUpdateRecommendations();
        OnPropertyChanged(nameof(CanExportReport));
    }

    private void RefreshUpdateRecommendations()
    {
        UpdateRecommendations.Clear();
        foreach (var recommendation in UpdateRecommendation.FromProjects(Projects, _settings.SuppressionRules))
            UpdateRecommendations.Add(recommendation);

        OnPropertyChanged(nameof(HasUpdateRecommendations));
    }

    private void RefreshSelectedPackageDetail()
    {
        SelectedPackageDetail = PackageDetail.FromPackage(
            SelectedPackageProject,
            SelectedPackage,
            _settings.SuppressionRules);
        OnPropertyChanged(nameof(CanSuppressSelectedPackageUpdate));
        OnPropertyChanged(nameof(CanClearSelectedPackageUpdateSuppression));
        OnPropertyChanged(nameof(CanSuppressSelectedPackageAdvisories));
        OnPropertyChanged(nameof(CanClearSelectedPackageAdvisorySuppressions));
    }

    private void RefreshSuppressionDerivedState()
    {
        RefreshSelectedPackageDetail();
        RefreshUpdateRecommendations();
    }

    private static SuppressionRule CreatePackageUpdateSuppression(
        ProjectInfo project,
        PackageRef package)
    {
        return new SuppressionRule
        {
            Type = SuppressionRuleType.PackageUpdate,
            ProjectPath = project.Path,
            Ecosystem = package.Ecosystem,
            PackageName = package.PackageName,
            Reason = "Accepted package update",
            CreatedAt = DateTimeOffset.Now
        };
    }

    private static SuppressionRule CreateAdvisorySuppression(
        ProjectInfo project,
        PackageRef package,
        string advisoryId)
    {
        return new SuppressionRule
        {
            Type = SuppressionRuleType.Advisory,
            ProjectPath = project.Path,
            Ecosystem = package.Ecosystem,
            PackageName = package.PackageName,
            AdvisoryId = advisoryId,
            Reason = "Accepted advisory",
            CreatedAt = DateTimeOffset.Now
        };
    }

    private void UpdateOutdatedSummaryAndNotify(bool force = false)
    {
        if (!EnableNotifications)
            return;

        var allProjects = ProjectGroups
            .SelectMany(g => g.Projects)
            .ToList();

        if (!allProjects.Any())
            return;

        // Count projects that have at least one outdated package
        int projectsWithOutdated = allProjects
            .Count(p => p.Packages.Any(pkg =>
                pkg.UpdateType != VersionUpdateType.None &&
                pkg.UpdateType != VersionUpdateType.Unknown &&
                !string.IsNullOrWhiteSpace(pkg.LatestVersion)));

        // Count total outdated packages
        int totalOutdated = allProjects
            .SelectMany(p => p.Packages)
            .Count(pkg =>
                pkg.UpdateType != VersionUpdateType.None &&
                pkg.UpdateType != VersionUpdateType.Unknown &&
                !string.IsNullOrWhiteSpace(pkg.LatestVersion));

        // Don't spam if nothing changed
        if (!force &&
            projectsWithOutdated == _lastOutdatedProjects &&
            totalOutdated == _lastOutdatedPackages)
        {
            return;
        }

        _lastOutdatedProjects = projectsWithOutdated;
        _lastOutdatedPackages = totalOutdated;

        OutdatedSummaryChanged?.Invoke(projectsWithOutdated, totalOutdated);
    }



    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
