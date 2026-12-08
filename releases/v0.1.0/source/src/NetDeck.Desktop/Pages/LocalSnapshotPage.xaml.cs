using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using Microsoft.Win32;
using NetDeck.Domain;
using NetDeck.Reporting;
using NetDeck.Windows;

namespace NetDeck.Desktop.Pages;

public partial class LocalSnapshotPage : UserControl
{
    private LocalSnapshot? _snapshot;
    private CancellationTokenSource? _collection;
    private bool _saving;
    private bool _closing;

    public LocalSnapshotPage() => InitializeComponent();

    private async void Collect_Click(object sender, RoutedEventArgs e)
    {
        if (_collection is not null || _saving || _closing) return;
        using var request = new CancellationTokenSource();
        _collection = request;
        UpdateButtons();
        if (_snapshot is null) EmptyTitle.Text = "正在采集本机快照。";
        ShowStatus("正在读取本机系统和网络配置。", visible: _snapshot is not null);
        try
        {
            var snapshot = await LocalSnapshotCollector.CollectAsync(request.Token);
            if (_closing) return;
            _snapshot = snapshot;
            CapturedAt.Text = $"采集时间　{LocalSnapshotText.FormatTime(snapshot.CapturedAt)}";
            EmptyState.Visibility = Visibility.Collapsed;
            SnapshotScroll.Visibility = Visibility.Visible;
            SnapshotScroll.ScrollToTop();
            var partial = RenderSnapshot(snapshot);
            ShowStatus("部分信息未能读取。可保存已采集的内容。", visible: partial, resource: "WarnInk");
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception ex)
        {
            AppLog.Warn($"本机快照采集失败（{ex.GetType().Name}）。");
            EmptyTitle.Text = "尚未采集本机快照。";
            ShowStatus(_snapshot is null ? "无法采集本机快照。请重试。"
                : "无法重新采集本机快照。当前显示上次结果。", resource: "FailInk");
        }
        finally
        {
            _collection = null;
            UpdateButtons();
        }
    }

    private void Privacy_Changed(object sender, RoutedEventArgs e)
    {
        if (_snapshot is { } snapshot) RenderSnapshot(snapshot);
    }

    private void ClearPreview_Click(object sender, RoutedEventArgs e)
    {
        if (!ClearPreviewButton.IsEnabled) return;
        _snapshot = null;
        CapturedAt.Text = "";
        SystemCard.Content = MemoryCard.Content = DiskCard.Content = NetworkCard.Content = null;
        PrivacyNotice.Visibility = SnapshotScroll.Visibility = Visibility.Collapsed;
        EmptyTitle.Text = "尚未采集本机快照。";
        EmptyState.Visibility = Visibility.Visible;
        ShowStatus("已清除快照预览。");
        UpdateButtons();
        CollectButton.Focus();
    }

    private bool RenderSnapshot(LocalSnapshot snapshot)
    {
        var hide = HideIdentifiers.IsChecked == true;
        var sections = LocalSnapshotText.Describe(snapshot, hide);
        SystemCard.Content = sections[0];
        MemoryCard.Content = sections[1];
        DiskCard.Content = sections[2];
        NetworkCard.Content = sections[3];
        PrivacyNotice.Visibility = hide ? Visibility.Collapsed : Visibility.Visible;
        return sections.SelectMany(s => s.Groups).SelectMany(g => g.Fields).Any(f => f.Unavailable);
    }

    private async void Save_Click(object sender, RoutedEventArgs e)
    {
        if (_snapshot is not { } snapshot || _collection is not null || _saving || _closing) return;
        var hide = HideIdentifiers.IsChecked == true;
        var time = snapshot.CapturedAt.ToLocalTime().ToString("yyyy-MM-dd_HHmmss", CultureInfo.InvariantCulture);
        var dialog = new SaveFileDialog
        {
            Title = hide ? "保存已隐藏标识的快照" : "保存本机快照",
            FileName = $"{time}_本机快照.txt",
            Filter = "文本文件 (*.txt)|*.txt",
            DefaultExt = ".txt",
            CheckPathExists = true,
            OverwritePrompt = false,
        };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;

        _saving = true;
        UpdateButtons();
        var path = dialog.FileName;
        try
        {
            await LocalSnapshotText.SaveAsync(snapshot, path, hide);
            ShowStatus($"已保存“{Path.GetFileName(path)}”。");
            SnapshotStatus.ToolTip = path;
        }
        catch (IOException) when (File.Exists(path))
        {
            ShowStatus("同名文件已存在。请选择其他文件名。", resource: "WarnInk");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLog.Warn($"本机快照保存失败（{ex.GetType().Name}）。");
            ShowStatus("无法保存本机快照。请选择可写入的文件夹后重试。", resource: "FailInk");
        }
        finally
        {
            _saving = false;
            UpdateButtons();
        }
    }

    private void ShowStatus(string text, bool visible = true, string resource = "TextSecondary")
    {
        if (_closing) return;
        SnapshotStatus.Text = text;
        SnapshotStatus.ToolTip = null;
        SnapshotStatus.SetResourceReference(TextBlock.ForegroundProperty, resource);
        SnapshotStatus.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        if (visible && UIElementAutomationPeer.FromElement(SnapshotStatus) is { } peer)
            peer.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }

    private void UpdateButtons()
    {
        if (_closing) return;
        var busy = _collection is not null || _saving;
        CollectButton.IsEnabled = !busy;
        CollectButton.Content = _snapshot is null ? "采集快照" : "重新采集";
        CollectProgress.Visibility = _collection is null ? Visibility.Collapsed : Visibility.Visible;
        ClearPreviewButton.IsEnabled = SaveButton.IsEnabled = HideIdentifiers.IsEnabled = !busy && _snapshot is not null;
    }

    internal void Shutdown()
    {
        _closing = true;
        _collection?.Cancel();
    }
}
