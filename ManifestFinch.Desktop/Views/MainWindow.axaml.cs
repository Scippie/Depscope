using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Notifications;
using Avalonia.Controls.Platform;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ManifestFinch.Core.Models;
using ManifestFinch.Desktop.Services;
using ManifestFinch.Desktop.ViewModels;
using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using System.Linq;



namespace ManifestFinch.Desktop.Views;

public partial class MainWindow : Window
{
    private readonly MainWindowViewModel _vm;
    private readonly DispatcherTimer _autoRescanTimer;
    private WindowNotificationManager? _notificationManager;
    private bool _isInstallingUpdate;
    private object? _draggedProject;
    private Border? _dropRow;
    private bool _dropAfter;

    public MainWindow()
    {
        InitializeComponent();

        _vm = new MainWindowViewModel();
        DataContext = _vm;
        ProjectTree.AddHandler(KeyDownEvent, OnProjectTreeKeyDown, RoutingStrategies.Tunnel);

        this.Opened += (_, __) =>
        {
            _notificationManager = new WindowNotificationManager(this)
            {
                Position = NotificationPosition.BottomRight,
                MaxItems = 3
            };
        };

        // listen to VM summary event
        _vm.OutdatedSummaryChanged += OnOutdatedSummaryChanged;

        _autoRescanTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMinutes(10)
        };
        _autoRescanTimer.Tick += async (_, __) =>
        {
            if (_vm.IsScanning)
                return;

            await _vm.RescanSavedRootsInBackgroundAsync();
        };


#if DEBUG
        this.AttachDevTools();
#endif
        // Handle tray setting changes
        _vm.PropertyChanged += VmOnPropertyChanged;

        // on loaded, rescan and enable tray if needed
        this.Loaded += async (_, __) =>
        {
            await _vm.RescanSavedRootsAsync();
            _ = _vm.RetryUnresolvedLatestVersionsInBackgroundAsync();

            if (_vm.UseSystemTray)
                TrayService.Enable(this);

            if (_vm.AutoRescan)
                _autoRescanTimer.Start();

            if (!_vm.OfflineMode && _vm.CheckUpdatesOnStart)
                await CheckForUpdatesAsync(fromStartup: true);
        };

    }
    private void VmOnPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainWindowViewModel.UseSystemTray))
        {
            if (_vm.UseSystemTray)
                TrayService.Enable(this);
            else
                TrayService.Disable();
        }
        else if (e.PropertyName == nameof(MainWindowViewModel.AutoRescan))
        {
            if (_vm.AutoRescan)
                _autoRescanTimer.Start();
            else
                _autoRescanTimer.Stop();
        }
    }


    private async void OnOpenFolderClick(object? sender, RoutedEventArgs e)
    {
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "Select a root folder to scan",
            AllowMultiple = false
        });

        var folder = folders.FirstOrDefault();
        if (folder is null)
            return;

        var path = folder.TryGetLocalPath();
        if (!string.IsNullOrWhiteSpace(path))
        {
            await _vm.ScanFolderAsync(path, append: true, CancellationToken.None);
            _ = _vm.RetryUnresolvedLatestVersionsInBackgroundAsync();
        }
    }

    private async void OnRescanClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (_vm.IsScanning)
            return;

        await _vm.RescanSavedRootsInBackgroundAsync(manual: true);
    }

    private async void OnExportHtmlClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (!_vm.CanExportReport)
        {
            _vm.StatusMessage = "No scan results to export.";
            return;
        }

        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Export HTML report",
            SuggestedFileName = $"manifestfinch-report-{DateTime.Now:yyyyMMdd-HHmm}.html",
            FileTypeChoices = new[]
            {
                new FilePickerFileType("HTML report")
                {
                    Patterns = new[] { "*.html" },
                    MimeTypes = new[] { "text/html" }
                }
            }
        });

        if (file is null)
            return;

        var path = file.TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(path))
        {
            _vm.StatusMessage = "Export failed: select a local file path.";
            return;
        }

        try
        {
            await _vm.ExportHtmlReportAsync(path, CancellationToken.None);
        }
        catch (Exception ex)
        {
            _vm.StatusMessage = $"Export failed: {ex.Message}";
        }
    }

    private void OnSettingsButtonClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (sender is Button btn)
        {
            FlyoutBase.ShowAttachedFlyout(btn);
        }
    }

    private async void OnTeamReviewClick(object? sender, RoutedEventArgs e)
    {
        if (_vm.CaptureSelectedRepositoryReview() is { } review)
            await new RepositoryReviewWindow(review.Root, review.Snapshot, review.Service).ShowDialog(this);
    }

    private void PackagesGrid_DoubleTapped(object? sender, TappedEventArgs e)
    {
        if (e.Source is not Control control)
            return;

        if (control.DataContext is not PackageRow { Package: var pkg })
            return;

        var url = GetPackageUrl(pkg);
        if (url is null)
            return;

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = url,
                UseShellExecute = true
            };
            Process.Start(psi);
        }
        catch
        {
            // ignore browser launch errors
        }
    }

    private static string? GetPackageUrl(PackageRef pkg)
    {
        return pkg.Ecosystem switch
        {
            Ecosystem.DotNet => $"https://www.nuget.org/packages/{pkg.PackageName}",
            Ecosystem.Npm => $"https://www.npmjs.com/package/{Uri.EscapeDataString(pkg.PackageName)}",
            Ecosystem.GitHubActions => GetGitHubActionsUrl(pkg.PackageName),
            _ => null
        };
    }

    private static string? GetGitHubActionsUrl(string packageName)
    {
        var parts = packageName.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2)
            return null;

        return $"https://github.com/{parts[0]}/{parts[1]}/releases";
    }

    private async void OnRemoveProjectClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (!_vm.CanRemoveSelection)
            return;

        var selected = _vm.SelectedTreeItem;
        var target = selected switch
        {
            ProjectGroup root => $"Remove {root.Name} and its {root.Projects.Count} subprojects from the watchlist?",
            ProjectInfo child => $"Stop tracking {child.Name} ({child.RootRelativePath})?",
            _ => null
        };
        if (target is null)
            return;

        var dialog = new Window
        {
            Title = _vm.RemoveLabel,
            Width = 460,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        var cancel = new Button { Content = "Cancel", IsCancel = true, IsDefault = true };
        var remove = new Button { Content = _vm.RemoveLabel };
        cancel.Click += (_, _) => dialog.Close(false);
        remove.Click += (_, _) => dialog.Close(true);
        dialog.Content = new StackPanel
        {
            Margin = new Thickness(18),
            Spacing = 12,
            Children =
            {
                new TextBlock { Text = target, TextWrapping = Avalonia.Media.TextWrapping.Wrap },
                new TextBlock { Text = "This only changes the watchlist." },
                new WrapPanel { Children = { cancel, remove } }
            }
        };
        if (!await dialog.ShowDialog<bool>(this) || !ReferenceEquals(selected, _vm.SelectedTreeItem))
            return;

        await _vm.RemoveSelectedProjectAsync();
    }

    private void OnReorderPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_vm.IsScanning || e.Pointer.Type != PointerType.Mouse ||
            sender is not Border { DataContext: ProjectGroup or ProjectInfo } grip ||
            !e.GetCurrentPoint(grip).Properties.IsLeftButtonPressed)
            return;

        _draggedProject = grip.DataContext;
        e.Pointer.Capture(grip);
        e.Handled = true;
    }

    private void OnReorderMoved(object? sender, PointerEventArgs e)
    {
        if (_draggedProject is null || e.Pointer.Type != PointerType.Mouse)
            return;

        UpdateDropRow(e);
        e.Handled = true;
    }

    private void OnReorderReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_draggedProject is not { } source || e.Pointer.Type != PointerType.Mouse ||
            e.InitialPressMouseButton != MouseButton.Left)
            return;

        UpdateDropRow(e);
        var target = _dropRow?.DataContext;
        var after = _dropAfter;
        _draggedProject = null;
        ClearDropRow();
        e.Pointer.Capture(null);
        e.Handled = true;

        if (target is not null)
            _vm.ReorderProject(source, target, after);
    }

    private void OnReorderCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        _draggedProject = null;
        ClearDropRow();
    }

    private void UpdateDropRow(PointerEventArgs e)
    {
        var row = ProjectTree.GetVisualAt(e.GetPosition(ProjectTree))?
            .GetSelfAndVisualAncestors()
            .OfType<Border>()
            .FirstOrDefault(border => border.Classes.Contains("projectOrderRow"));

        if (row is null || !_vm.CanReorderProject(_draggedProject, row.DataContext))
        {
            ClearDropRow();
            return;
        }

        var after = e.GetPosition(row).Y >= row.Bounds.Height / 2;
        if (ReferenceEquals(row, _dropRow) && after == _dropAfter)
            return;

        ClearDropRow();
        _dropRow = row;
        _dropAfter = after;
        row.Classes.Add(after ? "dropAfter" : "dropBefore");
    }

    private void ClearDropRow()
    {
        if (_dropRow is null)
            return;

        _dropRow.Classes.Remove(_dropAfter ? "dropAfter" : "dropBefore");
        _dropRow = null;
    }

    private void OnProjectTreeKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.KeyModifiers == KeyModifiers.Alt && e.Key is Key.Up or Key.Down)
        {
            if (_vm.MoveSelectedProject(e.Key == Key.Up ? -1 : 1) && _vm.SelectedTreeItem is { } selected)
                Dispatcher.UIThread.Post(() =>
                {
                    if (ReferenceEquals(selected, _vm.SelectedTreeItem) &&
                        ProjectTree.TreeContainerFromItem(selected) is { } row)
                    {
                        row.Focus();
                        row.BringIntoView();
                    }
                }, DispatcherPriority.Loaded);

            e.Handled = true;
        }
    }

    private async void OnRestoreSubprojectsClick(object? sender, RoutedEventArgs e)
    {
        try { await _vm.RestoreSubprojectsAsync(); }
        catch (Exception ex) { _vm.StatusMessage = $"Rescan failed: {ex.Message}"; }
    }

    private async void OnCopyRecap(object? sender, RoutedEventArgs e)
    {
        try
        {
            if (Clipboard is null) { _vm.StatusMessage = "Clipboard unavailable."; return; }
            if (_vm.SelectedPackageDetail is not { HasAdvisories: true } detail) return;
            await Clipboard.SetTextAsync(detail.AdvisorySummary);
            _vm.StatusMessage = "Copied advisory summary.";
        }
        catch (Exception) { _vm.StatusMessage = "Unable to copy advisory summary."; }
    }

    private void OnOpenAdvisory(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: PackageAdvisoryDetail { CanOpenUrl: true } detail }) return;
        try { Process.Start(new ProcessStartInfo(detail.Url) { UseShellExecute = true }); }
        catch (Exception) { _vm.StatusMessage = "Unable to open advisory in the browser."; }
    }

    private void OnSuppressPackageUpdateClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        _vm.SuppressSelectedPackageUpdate();
    }

    private void OnClearPackageUpdateSuppressionClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        _vm.ClearSelectedPackageUpdateSuppression();
    }

    private void OnSuppressPackageAdvisoriesClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        _vm.SuppressSelectedPackageAdvisories();
    }

    private void OnClearPackageAdvisorySuppressionsClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        _vm.ClearSelectedPackageAdvisorySuppressions();
    }

    private async void OnCheckUpdatesClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (_vm.OfflineMode)
        {
            _vm.StatusMessage = "Offline/private mode is enabled. Disable it to check for updates.";
            return;
        }

        await CheckForUpdatesAsync(fromStartup: false);
    }


    private async Task CheckForUpdatesAsync(bool fromStartup)
    {
        try
        {
            if (!Version.TryParse(_vm.AppVersion, out var currentVersion))
                currentVersion = new Version(0, 0, 0);

            const string owner = "Scippie";
            const string repo = "manifestfinch";

            _vm.StatusMessage = "Checking for updates...";

            var info = await UpdateService.CheckForUpdateAsync(owner, repo, currentVersion, CancellationToken.None);

            if (info is null)
            {
                if (!fromStartup)
                    _vm.StatusMessage = $"You are using the latest version ({currentVersion}).";
                else
                    _vm.StatusMessage = $"ManifestFinch is up to date ({currentVersion}).";

                return;
            }

            // New version available
            _vm.StatusMessage = $"New version {info.LatestVersion} is available.";

            if (_vm.AutoDownloadUpdates && info.AssetDownloadUrl is not null)
            {
                var targetDir = UpdateService.GetDefaultUpdateFolder(info.LatestVersion);

                _vm.StatusMessage = $"Downloading update {info.LatestVersion}...";
                var folder = await UpdateService.DownloadAndExtractAsync(info, targetDir, CancellationToken.None);

                if (folder is not null)
                {
                    _vm.StatusMessage = $"Installing update {info.LatestVersion}...";

                    if (UpdateService.InstallAndRestart(folder))
                    {
                        _isInstallingUpdate = true;
                        TrayService.Disable();
                        _vm.StatusMessage = $"Installing update {info.LatestVersion}. ManifestFinch will restart.";
                        await Task.Delay(500);

                        if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
                            desktop.Shutdown();
                        else
                            Close();
                    }
                    else
                    {
                        _vm.StatusMessage = "Update downloaded, but automatic installation could not start.";
                        UpdateService.OpenFolder(folder);
                    }
                }
                else
                {
                    _vm.StatusMessage = "Download failed; opening release page.";
                    OpenUpdate(info); // fallback to browser
                }
            }
            else
            {
                // Manual path: just open release / asset in browser
                OpenUpdate(info);
            }
        }
        catch (Exception ex)
        {
            _vm.StatusMessage = $"Update check failed: {ex.Message}";
        }
    }

    private static void OpenUpdate(UpdateInfo info)
    {
        var url = info.AssetDownloadUrl ?? info.ReleasePageUrl;

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = url,
                UseShellExecute = true
            };
            Process.Start(psi);
        }
        catch
        {
            // ignore failure; user can manually go to GitHub if needed
        }
    }

    private void OnOutdatedSummaryChanged(int projects, int packages)
    {
        var msg = packages > 0
            ? $"{projects} project(s) with {packages} outdated package(s)."
            : "Scan complete. No outdated packages found.";
        var canShowWindowNotification = IsVisible && WindowState != WindowState.Minimized;

        if (_vm.EnableNotifications && canShowWindowNotification && _notificationManager is not null)
        {
            _notificationManager.Show(
                new Notification(
                    "ManifestFinch",
                    msg,
                    NotificationType.Information,
                    expiration: TimeSpan.FromSeconds(6))
            );
        }

    }


    protected override void OnClosing(WindowClosingEventArgs e)
    {
        if (_isInstallingUpdate)
        {
            base.OnClosing(e);
            return;
        }

        // Close to tray when enabled
        if (_vm.UseSystemTray)
        {
            e.Cancel = true;
            this.Hide();
            return;
        }

        base.OnClosing(e);
    }

}
