using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using DepScope.Core;
using DepScope.Core.Ecosystems;
using DepScope.Core.Models;
using DepScope.Desktop.Settings;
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
using DepScope.Desktop.Services;
using System.Reflection;

namespace DepScope.Desktop.ViewModels;

public enum PackageFilter
{
    All,
    Outdated,
    MajorOnly,
    MinorOrMajor
}

public sealed class MainWindowViewModel : INotifyPropertyChanged
{
    private readonly InspectionService _inspectionService;
    private readonly Action<bool> _setAutostart;
    private readonly SemaphoreSlim _scanGate = new(1, 1);

    private readonly string _settingsPath;
    private UserSettings _settings = new();

    private ProjectInfo? _selectedProject;
    private PackageRef? _selectedPackage;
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
                OnPropertyChanged(nameof(SelectedPackages));
                OnPropertyChanged(nameof(ShowEmptyDotNetProject));
                OnPropertyChanged(nameof(FilteredPackages));
            }
        }
    }

    public PackageRef? SelectedPackage
    {
        get => _selectedPackage;
        set
        {
            if (!Equals(value, _selectedPackage))
            {
                _selectedPackage = value;
                RefreshSelectedPackageDetail();
                OnPropertyChanged();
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
    public bool ShowEmptyDotNetProject => SelectedProject is { Ecosystem: Ecosystem.DotNet, Packages.Count: 0 };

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
        SelectedProject is not null &&
        SelectedPackage is not null &&
        (SelectedPackage.UpdateType is VersionUpdateType.Patch or VersionUpdateType.Minor or VersionUpdateType.Major) &&
        !SuppressionRules.IsPackageUpdateSuppressed(_settings.SuppressionRules, SelectedProject, SelectedPackage);

    public bool CanClearSelectedPackageUpdateSuppression =>
        SelectedProject is not null &&
        SelectedPackage is not null &&
        SuppressionRules.IsPackageUpdateSuppressed(_settings.SuppressionRules, SelectedProject, SelectedPackage);

    public bool CanSuppressSelectedPackageAdvisories =>
        SelectedProject is not null &&
        SelectedPackage is not null &&
        SuppressionRules.GetAdvisoryIds(SelectedPackage).Any(id =>
            !SuppressionRules.IsAdvisorySuppressed(_settings.SuppressionRules, SelectedProject, SelectedPackage, id));

    public bool CanClearSelectedPackageAdvisorySuppressions =>
        SelectedProject is not null &&
        SelectedPackage is not null &&
        SuppressionRules.GetAdvisoryIds(SelectedPackage).Any(id =>
            SuppressionRules.IsAdvisorySuppressed(_settings.SuppressionRules, SelectedProject, SelectedPackage, id));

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
                OnPropertyChanged();
                OnPropertyChanged(nameof(RemoveLabel));
                OnPropertyChanged(nameof(CanRemoveSelection));
                OnPropertyChanged(nameof(CanRestoreSubprojects));
            }
        }
    }


    public string RemoveLabel => SelectedTreeItem is ProjectGroup ? "Remove root" : "Remove subproject";
    public bool CanRemoveSelection => !IsScanning && SelectedTreeItem is ProjectGroup or ProjectInfo;
    public bool CanRestoreSubprojects => SelectedTreeItem is ProjectGroup g && _settings.ExcludedProjects.ContainsKey(g.RootPath);

    public IEnumerable<PackageRef> SelectedPackages =>
    SelectedProject?.Packages ?? Enumerable.Empty<PackageRef>();


    public IEnumerable<PackageRef> FilteredPackages
    {
        get
        {
            var baseList = SelectedProject?.Packages ?? Enumerable.Empty<PackageRef>();

            return SelectedFilter switch
            {
                PackageFilter.All =>
                    baseList,

                PackageFilter.Outdated =>
                    baseList.Where(p => p.UpdateType is VersionUpdateType.Patch or VersionUpdateType.Minor or VersionUpdateType.Major),

                PackageFilter.MajorOnly =>
                    baseList.Where(p => p.UpdateType == VersionUpdateType.Major),

                PackageFilter.MinorOrMajor =>
                    baseList.Where(p => p.UpdateType == VersionUpdateType.Minor ||
                                        p.UpdateType == VersionUpdateType.Major),

                _ => baseList
            };
        }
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
                OnPropertyChanged(nameof(FilteredPackages));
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
            SelectedProject = null;
            SelectedPackage = null;
            OnPropertyChanged(nameof(FilteredPackages));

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

                    if (SelectedProject is null)
                        SelectedProject = group.Projects.FirstOrDefault() ?? Projects.FirstOrDefault();

                    StatusMessage = $"Loaded {ProjectGroups.Count} root(s), {Projects.Count} project(s).";
                    OnPropertyChanged(nameof(FilteredPackages));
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

            OnPropertyChanged(nameof(FilteredPackages));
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
            OnPropertyChanged(nameof(FilteredPackages));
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

        _settingsPath = settingsPath ?? GetSettingsPath();
        LoadSettings();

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

    private static string GetSettingsPath()
    {
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var dir = Path.Combine(appData, "DepScope");
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, "settings.json");
    }

    private void LoadSettings()
    {
        try
        {
            if (File.Exists(_settingsPath))
            {
                var json = File.ReadAllText(_settingsPath);
                _settings = JsonSerializer.Deserialize<UserSettings>(json) ?? new UserSettings();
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

    private void SaveSettings()
    {
        try
        {
            var settingsDir = Path.GetDirectoryName(_settingsPath);
            if (!string.IsNullOrWhiteSpace(settingsDir))
                Directory.CreateDirectory(settingsDir);

            var json = JsonSerializer.Serialize(_settings, new JsonSerializerOptions
            {
                WriteIndented = true
            });
            File.WriteAllText(_settingsPath, json);
        }
        catch
        {
            // ignore write errors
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
                SelectedProject = null;
                SelectedPackage = null;
                OnPropertyChanged(nameof(FilteredPackages));
                _settings.RecentRoots.Clear();
            }

            var group = ProjectGroups.FirstOrDefault(g =>
                string.Equals(g.RootPath, folderPath, StringComparison.OrdinalIgnoreCase));

            if (group is not null)
            {
                ProjectGroups.Remove(group);
                group = null;
            }

            if (nextGroup is not null)
            {
                ProjectGroups.Add(nextGroup);
                group = nextGroup;
            }

            RebuildFlatProjects();

            if (!string.IsNullOrWhiteSpace(folderPath) &&
                !_settings.RecentRoots.Contains(folderPath, StringComparer.OrdinalIgnoreCase))
            {
                _settings.RecentRoots.Add(folderPath);
                SaveSettings();
            }

            if (Projects.Any())
            {
                if (SelectedProject is null || !Projects.Contains(SelectedProject))
                    SelectedProject = group?.Projects.FirstOrDefault() ?? Projects.First();

                var groupName = group?.Name ?? GetRootDisplayName(folderPath);
                var groupProjectCount = group?.Projects.Count ?? 0;
                StatusMessage = $"Found {groupProjectCount} projects under {groupName}. Total projects: {Projects.Count}.";
            }
            else
            {
                StatusMessage = "No supported projects found in this folder.";
            }

            UpdateOutdatedSummaryAndNotify(force: true);

            OnPropertyChanged(nameof(FilteredPackages));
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
            OnPropertyChanged(nameof(FilteredPackages));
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

    public void SuppressSelectedPackageUpdate()
    {
        if (SelectedProject is null ||
            SelectedPackage is null ||
            !CanSuppressSelectedPackageUpdate)
        {
            return;
        }

        _settings.SuppressionRules.Add(CreatePackageUpdateSuppression(SelectedProject, SelectedPackage));
        SaveSettings();
        RefreshSuppressionDerivedState();
        StatusMessage = $"Accepted update for {SelectedPackage.PackageName}.";
    }

    public void ClearSelectedPackageUpdateSuppression()
    {
        if (SelectedProject is null || SelectedPackage is null)
            return;

        var removed = _settings.SuppressionRules.RemoveAll(rule =>
            rule.Type == SuppressionRuleType.PackageUpdate &&
            string.Equals(rule.ProjectPath, SelectedProject.Path, StringComparison.OrdinalIgnoreCase) &&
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
        if (SelectedProject is null || SelectedPackage is null)
            return;

        var advisoryIds = SuppressionRules.GetAdvisoryIds(SelectedPackage)
            .Where(id => !SuppressionRules.IsAdvisorySuppressed(
                _settings.SuppressionRules,
                SelectedProject,
                SelectedPackage,
                id))
            .ToList();

        if (advisoryIds.Count == 0)
            return;

        foreach (var advisoryId in advisoryIds)
            _settings.SuppressionRules.Add(CreateAdvisorySuppression(SelectedProject, SelectedPackage, advisoryId));

        SaveSettings();
        RefreshSuppressionDerivedState();
        StatusMessage = $"Accepted {advisoryIds.Count} advisory alert(s) for {SelectedPackage.PackageName}.";
    }

    public void ClearSelectedPackageAdvisorySuppressions()
    {
        if (SelectedProject is null || SelectedPackage is null)
            return;

        var advisoryIds = SuppressionRules.GetAdvisoryIds(SelectedPackage);
        var removed = _settings.SuppressionRules.RemoveAll(rule =>
            rule.Type == SuppressionRuleType.Advisory &&
            string.Equals(rule.ProjectPath, SelectedProject.Path, StringComparison.OrdinalIgnoreCase) &&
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

        var projects = await _inspectionService.InspectRootAsync(
            root,
            ct,
            includeLatestVersions: includeLatestVersions,
            registrySourceOptions: CreateRegistrySourceOptions(),
            retryUnresolvedLatestVersions: retryUnresolvedLatestVersions,
            includeProject: p => !_settings.ExcludedProjects.TryGetValue(root, out var excluded) ||
                !excluded.Contains(Path.GetRelativePath(root, p.Path), OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal));

        foreach (var proj in projects)
        {
            if (proj.Ecosystem == Ecosystem.DotNet || proj.Packages.Count > 0)
                group.Projects.Add(proj);
        }

        return group.Projects.Any() || _settings.ExcludedProjects.ContainsKey(root) ? group : null;
    }

    private static string GetRootDisplayName(string root)
    {
        var trimmed = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var groupName = Path.GetFileName(trimmed);
        return string.IsNullOrEmpty(groupName) ? root : groupName;
    }



    public Task RemoveSelectedProjectAsync()
    {
        if (!CanRemoveSelection) return Task.CompletedTask;
        if (SelectedTreeItem is ProjectGroup group && ProjectGroups.Contains(group))
        {
            ProjectGroups.Remove(group);
            _settings.RecentRoots.Remove(group.RootPath);
            _settings.ExcludedProjects.Remove(group.RootPath);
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
            SelectedProject,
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
