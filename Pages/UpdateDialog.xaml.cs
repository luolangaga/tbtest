using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using TubaWinUi3.Models;
using TubaWinUi3.Services;

namespace TubaWinUi3.Pages;

public sealed partial class UpdateDialog : ContentDialog
{
    private UpdateInfo? _updateInfo;
    private UpdateAsset? _selectedAsset;
    private UpdatePlan? _plan;
    private string? _selectedProxyUrl;
    private CancellationTokenSource? _cts;
    private bool _isDownloading;

    public bool SkipThisVersion { get; private set; }

    public UpdateDialog()
    {
        InitializeComponent();
        XamlRoot = App.MainWindow?.Content?.XamlRoot;
    }

    public async Task ShowUpdateAsync(UpdateInfo updateInfo)
    {
        _updateInfo = updateInfo;
        _plan = updateInfo.Plan;

        NewVersionText.Text = updateInfo.Version;
        PublishDateText.Text = updateInfo.PublishedAt.LocalDateTime.ToString("yyyy-MM-dd HH:mm");

        var body = updateInfo.Body ?? "暂无更新说明";
        MarkdownTextService.RenderToRichTextBlock(ChangelogText, body);

        _selectedAsset = UpdateService.FindBestAsset(updateInfo.Assets);
        AddDiffSummary(_plan);

        if (_plan is null && _selectedAsset is null)
        {
            ErrorInfoBar.Message = $"未找到适用于 {UpdateService.CurrentArchitecture} 架构的更新文件";
            ErrorInfoBar.IsOpen = true;
            IsPrimaryButtonEnabled = false;
        }

        await ShowAsync();
    }

    private void AddDiffSummary(UpdatePlan? plan)
    {
        var parent = Content as Grid;
        if (parent is null) return;

        var card = new Border
        {
            Padding = new Thickness(14),
            Background = (Brush)Application.Current.Resources["CardBackgroundFillColorDefaultBrush"],
            BorderBrush = (Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"],
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            MaxHeight = 210
        };

        if (parent.RowDefinitions.Count < 6)
            parent.RowDefinitions.Insert(2, new RowDefinition { Height = GridLength.Auto });

        foreach (var child in parent.Children)
        {
            if (child is FrameworkElement element && Grid.GetRow(element) >= 2)
                Grid.SetRow(element, Grid.GetRow(element) + 1);
        }

        var stack = new StackPanel { Spacing = 8 };
        stack.Children.Add(new TextBlock
        {
            Text = plan is null ? "更新方式: 全量包兜底" : "更新差异",
            FontSize = 14,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
        });

        if (plan is null)
        {
            stack.Children.Add(new TextBlock
            {
                Text = "当前发布没有可用的增量清单，将下载完整安装包或压缩包。",
                TextWrapping = TextWrapping.Wrap,
                Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"]
            });
        }
        else
        {
            var added = plan.Changes.Count(c => c.Kind == UpdateFileChangeKind.Added);
            var modified = plan.Changes.Count(c => c.Kind == UpdateFileChangeKind.Modified);
            var unchanged = plan.Changes.Count(c => c.Kind == UpdateFileChangeKind.Unchanged);
            var deleted = plan.Deletes.Count;

            stack.Children.Add(new TextBlock
            {
                Text = $"新增 {added} 个，替换 {modified} 个，删除 {deleted} 个，已是最新 {unchanged} 个；需下载 {UpdateService.FormatSize(plan.DownloadBytes)}",
                TextWrapping = TextWrapping.Wrap,
                Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"]
            });

            var list = new ListView
            {
                MaxHeight = 130,
                SelectionMode = ListViewSelectionMode.None
            };

            foreach (var change in plan.Changes.Where(c => c.RequiresDownload).Take(80))
                list.Items.Add($"{GetChangeLabel(change.Kind)}  {change.Path}  ({UpdateService.FormatSize(change.Size)})");

            foreach (var delete in plan.Deletes.Take(Math.Max(0, 80 - list.Items.Count)))
                list.Items.Add($"删除  {delete.Path}");

            if (plan.ChangedFileCount > list.Items.Count)
                list.Items.Add($"还有 {plan.ChangedFileCount - list.Items.Count} 个文件未展开显示");

            stack.Children.Add(list);
        }

        card.Child = stack;
        Grid.SetRow(card, 2);
        parent.Children.Add(card);
    }

    private static string GetChangeLabel(UpdateFileChangeKind kind)
    {
        return kind switch
        {
            UpdateFileChangeKind.Added => "新增",
            UpdateFileChangeKind.Modified => "替换",
            _ => "跳过"
        };
    }

    private async void OnPrimaryButtonClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        if (_isDownloading) return;

        var deferral = args.GetDeferral();
        args.Cancel = true;

        try
        {
            await StartUpdateProcess();
        }
        finally
        {
            deferral.Complete();
        }
    }

    private void OnSecondaryButtonClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        _cts?.Cancel();
    }

    private void OnCloseButtonClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        _cts?.Cancel();
        SkipThisVersion = true;
    }

    private async Task StartUpdateProcess()
    {
        if (_updateInfo is null) return;

        _cts = new CancellationTokenSource();
        _isDownloading = true;
        IsPrimaryButtonEnabled = false;
        IsSecondaryButtonEnabled = false;

        try
        {
            ProxySection.Visibility = Visibility.Visible;
            ProxyTestRing.Visibility = Visibility.Visible;
            ProxyStatusText.Text = "正在测试下载源连接速度...";

            var probeUrl = _plan?.DownloadChanges.FirstOrDefault()?.DownloadUrl ?? _selectedAsset?.BrowserDownloadUrl ?? _updateInfo.HtmlUrl;
            var proxyProgress = new Progress<ProxySpeedResult>(result =>
            {
                DispatcherQueue.TryEnqueue(() => UpdateProxyList(result));
            });

            var proxyResults = await UpdateService.TestProxySpeedsAsync(probeUrl, proxyProgress, _cts.Token);
            ProxyTestRing.Visibility = Visibility.Collapsed;

            if (proxyResults.Count > 0)
            {
                _selectedProxyUrl = proxyResults[0].BaseUrl;
                ProxyStatusText.Text = proxyResults[0].BaseUrl.StartsWith("https://hub.tubawinui3", StringComparison.OrdinalIgnoreCase)
                    ? $"已选择 Hub 镜像 ({proxyResults[0].LatencyMs:F0}ms)"
                    : $"已选择最快代理: {proxyResults[0].Name} ({proxyResults[0].LatencyMs:F0}ms)";
            }
            else
            {
                _selectedProxyUrl = null;
                ProxyStatusText.Text = "下载源均不可用，将尝试直连下载";
            }

            DownloadSection.Visibility = Visibility.Visible;

            var downloadProgress = new Progress<DownloadProgress>(p =>
            {
                DispatcherQueue.TryEnqueue(() => UpdateDownloadProgress(p));
            });

            UpdateDownloadResult result;
            if (_plan is not null && _plan.HasIncrementalPayload)
            {
                result = await UpdateService.DownloadIncrementalUpdateAsync(_plan, _selectedProxyUrl, downloadProgress, _cts.Token);
            }
            else if (_plan is not null && _plan.ChangedFileCount > 0 && _plan.DownloadBytes == 0)
            {
                result = await UpdateService.DownloadIncrementalUpdateAsync(_plan, _selectedProxyUrl, downloadProgress, _cts.Token);
            }
            else
            {
                if (_selectedAsset is null)
                    throw new InvalidOperationException("没有可用的更新包。");

                result = await UpdateService.DownloadUpdateAsync(_selectedAsset, _selectedProxyUrl, downloadProgress, _cts.Token);
            }

            Hide();
            await ShowDownloadCompleteDialog(result);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            ErrorInfoBar.Message = ex.Message;
            ErrorInfoBar.IsOpen = true;
            IsPrimaryButtonEnabled = true;
            IsSecondaryButtonEnabled = true;
        }
        finally
        {
            _isDownloading = false;
        }
    }

    private void UpdateProxyList(ProxySpeedResult result)
    {
        var children = ProxyListPanel.Children;
        var existing = children.OfType<Border>().FirstOrDefault(b =>
            b.Tag is string tag && tag == result.Name);

        var icon = new FontIcon
        {
            Glyph = result.IsAvailable ? "\uE73E" : "\uE711",
            FontSize = 14,
            Foreground = new SolidColorBrush(result.IsAvailable ? Microsoft.UI.Colors.Green : Microsoft.UI.Colors.Red)
        };

        var content = new Grid { ColumnSpacing = 12, Tag = result.Name };
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        Grid.SetColumn(icon, 0);
        content.Children.Add(icon);

        var nameBlock = new TextBlock
        {
            Text = result.Name,
            FontSize = 13,
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(nameBlock, 1);
        content.Children.Add(nameBlock);

        var latencyBlock = new TextBlock
        {
            Text = result.IsAvailable ? $"{result.LatencyMs:F0}ms" : "超时",
            FontSize = 12,
            Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(latencyBlock, 2);
        content.Children.Add(latencyBlock);

        var border = new Border
        {
            Padding = new Thickness(8, 6, 8, 6),
            Background = (Brush)Application.Current.Resources["SubtleFillColorSecondaryBrush"],
            CornerRadius = new CornerRadius(6),
            Child = content,
            Tag = result.Name
        };

        if (existing is not null)
        {
            var idx = children.IndexOf(existing);
            children.RemoveAt(idx);
            children.Insert(idx, border);
        }
        else
        {
            children.Add(border);
        }
    }

    private void UpdateDownloadProgress(DownloadProgress p)
    {
        DownloadProgressBar.Value = p.Percentage;
        DownloadPercentText.Text = $"{p.Percentage:F1}%";
        DownloadSpeedText.Text = UpdateService.FormatSpeed(p.SpeedMbps);
        DownloadSizeText.Text = $"{UpdateService.FormatSize(p.BytesReceived)} / {UpdateService.FormatSize(p.TotalBytes)}";
        DownloadTimeText.Text = UpdateService.FormatTime(p.EstimatedRemaining);
    }

    private async Task ShowDownloadCompleteDialog(UpdateDownloadResult result)
    {
        var isScript = result.Mode == UpdateMode.Incremental;
        var isExe = result.Path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);

        var dialog = new ContentDialog
        {
            Title = isScript ? "准备应用增量更新" : "下载完成",
            XamlRoot = XamlRoot,
            PrimaryButtonText = isScript ? "重启并替换" : (isExe ? "立即安装" : "打开文件夹"),
            SecondaryButtonText = "稍后处理",
            RequestedTheme = ThemeService.CurrentElementTheme
        };

        dialog.Content = new TextBlock
        {
            Text = isScript
                ? $"已下载并校验 {result.ChangedFiles} 个变更。点击后将关闭程序，替换文件并自动重启。"
                : $"更新包已保存到:\n{result.Path}",
            TextWrapping = TextWrapping.Wrap
        };

        var dialogResult = await dialog.ShowAsync();
        if (dialogResult != ContentDialogResult.Primary)
            return;

        try
        {
            if (isScript)
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = "powershell.exe",
                    Arguments = $"-NoProfile -ExecutionPolicy Bypass -File \"{result.Path}\"",
                    UseShellExecute = true,
                    Verb = "runas"
                });
                Application.Current.Exit();
            }
            else if (isExe)
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = result.Path,
                    UseShellExecute = true
                });
                Application.Current.Exit();
            }
            else
            {
                var folder = Path.GetDirectoryName(result.Path)!;
                System.Diagnostics.Process.Start("explorer.exe", folder);
            }
        }
        catch
        {
        }
    }
}
