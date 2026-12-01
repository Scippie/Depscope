using System;
using System.IO;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using ManifestFinch.Core.Review;
using ManifestFinch.Desktop.Services;

namespace ManifestFinch.Desktop.Views;

internal sealed class RepositoryReviewWindow : Window
{
    private readonly string _root;
    private readonly RepositorySnapshot _snapshot;
    private readonly RepositoryReviewService _service;
    private readonly TextBlock _summary = new() { TextWrapping = TextWrapping.Wrap, LineHeight = 24 };
    private readonly SelectableTextBlock _details = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap, FontSize = 12 };
    private readonly Button _baseline = new();
    private readonly Button _exportHtml = new() { Content = "Export HTML" };
    private readonly Button _exportJson = new() { Content = "Export JSON" };
    private readonly Button _close = new() { Content = "Close", IsCancel = true };
    private RepositoryReview? _review;
    private bool _busy;

    internal RepositoryReviewWindow(string root, RepositorySnapshot snapshot, RepositoryReviewService service)
    {
        _root = root;
        _snapshot = snapshot;
        _service = service;
        Title = $"Team review · {snapshot.Repository}";
        Width = 850;
        Height = 620;
        MinWidth = 460;
        MinHeight = 365;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        FontFamily = new FontFamily("fonts:Inter#Inter");

        var header = new StackPanel
        {
            Spacing = 10,
            Margin = new Thickness(0, 0, 0, 14),
            Children =
            {
                new TextBlock { Text = snapshot.Repository, FontSize = 24, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap },
                _summary,
                new Separator()
            }
        };
        var actions = new WrapPanel();
        foreach (var button in new[] { _baseline, _exportHtml, _exportJson, _close })
        {
            button.Margin = new Thickness(0, 0, 8, 6);
            actions.Children.Add(button);
        }
        var footer = new StackPanel
        {
            Spacing = 8,
            Margin = new Thickness(0, 14, 0, 0),
            Children = { new Separator(), _status, actions }
        };
        DockPanel.SetDock(header, Dock.Top);
        DockPanel.SetDock(footer, Dock.Bottom);
        Content = new DockPanel
        {
            Margin = new Thickness(20),
            Children =
            {
                header,
                footer,
                new ScrollViewer { Content = _details, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled }
            }
        };

        _baseline.Click += async (_, _) => await SaveBaselineAsync();
        _exportHtml.Click += async (_, _) => await ExportAsync(json: false);
        _exportJson.Click += async (_, _) => await ExportAsync(json: true);
        _close.Click += (_, _) => Close();
        Closing += (_, args) => args.Cancel = _busy;
        UpdateButtons();
        Opened += async (_, _) => await RunAsync(async () =>
        {
            _summary.Text = "Loading repository review…";
            await RefreshAsync();
        });
    }

    private async Task RefreshAsync()
    {
        _review = await _service.EvaluateAsync(_root, _snapshot, DateOnly.FromDateTime(DateTime.UtcNow));
        _summary.Text = RepositoryReviewReport.Summary(_review);
        _details.Text = RepositoryReviewReport.Details(_review);
    }

    private Task SaveBaselineAsync() => RunAsync(async () =>
    {
        if (_review is not { } review || _snapshot.Projects.Length == 0)
            return;

        var replace = review.BaselineScannedAtUtc is not null || review.BaselineIssue is not null;
        if (replace && !await ConfirmReplacementAsync())
            return;

        await _service.SaveBaselineAsync(_root, _snapshot, overwrite: replace);
        await RefreshAsync();
        _status.Text = "Baseline saved. Rescan the repository to compare later results.";
    });

    private Task ExportAsync(bool json) => RunAsync(async () =>
    {
        if (_review is not { } review)
            return;

        var extension = json ? "json" : "html";
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = $"Export team review as {extension.ToUpperInvariant()}",
            SuggestedFileName = $"manifestfinch-review-{_snapshot.ScannedAtUtc:yyyyMMdd-HHmm}.{extension}",
            DefaultExtension = extension,
            FileTypeChoices = [new FilePickerFileType(extension.ToUpperInvariant()) { Patterns = [$"*.{extension}"] }]
        });
        if (file is null)
            return;
        if (file.TryGetLocalPath() is not { } path)
        {
            _status.Text = "Select a local file to export the review.";
            return;
        }

        await RepositoryReviewService.ExportAsync(path, review, json);
        _status.Text = $"Exported {Path.GetFileName(path)}.";
    });

    private Task<bool> ConfirmReplacementAsync()
    {
        var dialog = new Window
        {
            Title = "Replace baseline",
            Width = 420,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            FontFamily = FontFamily
        };
        var cancel = new Button { Content = "Cancel", IsCancel = true, IsDefault = true, Margin = new Thickness(0, 0, 8, 0) };
        var replace = new Button { Content = "Replace baseline" };
        cancel.Click += (_, _) => dialog.Close(false);
        replace.Click += (_, _) => dialog.Close(true);
        dialog.Content = new StackPanel
        {
            Margin = new Thickness(18),
            Spacing = 12,
            Children =
            {
                new TextBlock
                {
                    Text = $"Replace the saved baseline for {_snapshot.Repository} with the scan from {_snapshot.ScannedAtUtc.ToLocalTime():g}?",
                    TextWrapping = TextWrapping.Wrap
                },
                new WrapPanel { Children = { cancel, replace } }
            }
        };
        return dialog.ShowDialog<bool>(this);
    }

    private async Task RunAsync(Func<Task> action)
    {
        if (_busy)
            return;
        _busy = true;
        _status.Text = string.Empty;
        UpdateButtons();
        try
        {
            await action();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or InvalidDataException)
        {
            _status.Text = $"Unable to complete the review action. {ex.Message}";
        }
        finally
        {
            _busy = false;
            UpdateButtons();
        }
    }

    private void UpdateButtons()
    {
        _baseline.Content = _review is { BaselineScannedAtUtc: not null } or { BaselineIssue: not null }
            ? "Replace baseline" : "Save baseline";
        _baseline.IsEnabled = !_busy && _review is not null && _snapshot.Projects.Length > 0;
        _exportHtml.IsEnabled = _exportJson.IsEnabled = !_busy && _review is not null;
        _close.IsEnabled = !_busy;
    }
}
