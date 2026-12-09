using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using NetDeck.Application;
using NetDeck.Desktop.Services;
using NetDeck.Domain;

namespace NetDeck.Desktop;

/// <summary>目标清单管理：名称、标签、说明与目标列表；支持从文本文件导入。</summary>
public partial class TargetListWindow : Wpf.Ui.Controls.FluentWindow
{
    public sealed record ListItem(TargetList? List)
    {
        public string Name => List?.Name ?? "新清单";
        public string Summary => List is null ? "尚未保存" : List.Summary;
        public override string ToString() => Name;
    }

    /// <summary>关闭时最后选中的清单 ID（供调用方使用）。</summary>
    public string? SelectedListId { get; private set; }

    private readonly IReadOnlyList<string> _initialHosts;
    private bool _loading;

    private TargetListWindow(string? selectId, IReadOnlyList<string> initialHosts)
    {
        InitializeComponent();
        _initialHosts = initialHosts;
        Reload(selectId, withNew: initialHosts.Count > 0);
        if (!AppServices.Instance.TargetLists.IsPersistent)
            StatusText.Text = "本地数据库不可用，目标清单仅在本次运行期间有效。";
    }

    /// <summary>以模态方式打开；initialHosts 非空时作为新清单的初始目标。</summary>
    public static string? Show(Window? owner, string? selectId, IReadOnlyList<string>? initialHosts = null)
    {
        var window = new TargetListWindow(selectId, initialHosts ?? []) { Owner = owner };
        window.ShowDialog();
        return window.SelectedListId;
    }

    private ListItem? Current => ListList.SelectedItem as ListItem;

    private void Reload(string? selectId, bool withNew = false)
    {
        _loading = true;
        var items = AppServices.Instance.TargetLists.All.Select(t => new ListItem(t)).ToList();
        if (withNew) items.Add(new ListItem(null));
        ListList.ItemsSource = items;
        ListList.SelectedItem = withNew
            ? items[^1]
            : items.FirstOrDefault(i => i.List?.Id == selectId) ?? items.FirstOrDefault();
        EmptyHint.Visibility = items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        _loading = false;
        LoadEditor();
    }

    private void ListList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        // 切换选中项时丢弃未保存的“新清单”占位
        if (ListList.ItemsSource is List<ListItem> items && items.Any(i => i.List is null) && Current?.List is not null)
        {
            Reload(Current.List.Id);
            return;
        }
        LoadEditor();
    }

    private void LoadEditor()
    {
        var list = Current?.List;
        NameInput.Text = list?.Name ?? "";
        TagsInput.Text = list is null ? "" : TargetListText.FormatTags(list.Tags);
        DescInput.Text = list?.Description ?? "";
        EntriesInput.Text = list is not null
            ? TargetListText.Format(list.Hosts)
            : TargetListText.Format(_initialHosts);
        DeleteButton.IsEnabled = list is not null;
        SelectedListId = list?.Id ?? SelectedListId;
        if (list is null) NameInput.Focus();
        UpdateEntriesState();
    }

    private void UpdateEntriesState()
    {
        var parsed = TargetListText.Parse(EntriesInput.Text);
        if (parsed.Errors.Count > 0)
        {
            EntriesState.Text = $"{parsed.Errors.Count} 行有误：{parsed.Errors[0]}";
            EntriesState.SetResourceReference(TextBlock.ForegroundProperty, "FailInk");
        }
        else
        {
            EntriesState.Text = parsed.Hosts.Count == 0 ? "尚无目标" : $"共 {parsed.Hosts.Count} 个目标";
            EntriesState.SetResourceReference(TextBlock.ForegroundProperty, "TextTertiary");
        }
    }

    private void EntriesInput_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!IsLoaded) return;
        UpdateEntriesState();
    }

    private void TagsInput_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!IsLoaded) return;
        var tags = TargetListText.ParseTags(TagsInput.Text);
        if (tags.Count > 0 && TagsInput.Text.Split([',', '、', ';', '；', ' '], StringSplitOptions.RemoveEmptyEntries).Length > tags.Count)
            StatusText.Text = $"标签最多保留 {TargetListText.MaxTags} 个，每个不超过 {TargetListText.MaxTagLength} 个字符。";
    }

    private void New_Click(object sender, RoutedEventArgs e)
    {
        if (Current?.List is null) return;
        Reload(null, withNew: true);
        StatusText.Text = "填写名称与目标列表后选择“保存”。";
    }

    private async Task SaveAsync(bool asNew)
    {
        var existing = !asNew && Current?.List is { } list ? list.Id : null;
        try
        {
            var saved = await AppServices.Instance.TargetLists.SaveAsync(
                existing, NameInput.Text, DescInput.Text, TagsInput.Text, EntriesInput.Text).ConfigureAwait(true);
            SelectedListId = saved.Id;
            NameInput.Text = saved.Name;
            TagsInput.Text = TargetListText.FormatTags(saved.Tags);
            Reload(saved.Id);
            StatusText.Text = $"已保存清单“{saved.Name}”（{saved.Hosts.Count} 个目标）。";
        }
        catch (InvalidOperationException ex)
        {
            StatusText.Text = ex.Message.Replace('\n', '；');
        }
        catch (Exception ex)
        {
            AppLog.Error("目标清单保存失败", ex);
            StatusText.Text = $"无法保存清单：{ex.Message}";
        }
    }

    private async void Save_Click(object sender, RoutedEventArgs e) =>
        await SaveAsync(asNew: Current?.List is null).ConfigureAwait(true);

    private async void SaveAs_Click(object sender, RoutedEventArgs e) =>
        await SaveAsync(asNew: true).ConfigureAwait(true);

    private async void Delete_Click(object sender, RoutedEventArgs e)
    {
        if (Current?.List is not { } list) return;
        var confirm = System.Windows.MessageBox.Show(this,
            $"确定要删除目标清单“{list.Name}”吗？此操作无法撤销。", "删除目标清单",
            MessageBoxButton.OKCancel, MessageBoxImage.Warning);
        if (confirm != MessageBoxResult.OK) return;
        try
        {
            await AppServices.Instance.TargetLists.DeleteAsync(list.Id).ConfigureAwait(true);
            if (SelectedListId == list.Id) SelectedListId = null;
            Reload(null);
            StatusText.Text = $"已删除“{list.Name}”。";
        }
        catch (Exception ex)
        {
            StatusText.Text = $"无法删除清单：{ex.Message}";
        }
    }

    private void Import_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "导入目标清单",
            Filter = "文本文件|*.txt|全部文件|*.*",
            FileName = "目标清单.txt",
            CheckFileExists = true,
        };
        if (dialog.ShowDialog(this) != true) return;

        var imported = TargetListText.ImportFile(dialog.FileName);
        if (imported.ReadError is not null)
        {
            StatusText.Text = imported.ReadError;
            return;
        }

        var existing = TargetListText.Parse(EntriesInput.Text);
        var merged = new List<string>(existing.Hosts);
        var seen = new HashSet<string>(merged, StringComparer.OrdinalIgnoreCase);
        foreach (var host in imported.Hosts)
            if (seen.Add(host)) merged.Add(host);
        EntriesInput.Text = TargetListText.Format(merged);
        UpdateEntriesState();

        var skipped = imported.Errors.Count
            + imported.Hosts.Count(h => existing.Hosts.Any(e => e.Equals(h, StringComparison.OrdinalIgnoreCase)));
        StatusText.Text = $"已从“{System.IO.Path.GetFileName(dialog.FileName)}”导入 {imported.Hosts.Count} 个目标"
            + (skipped > 0 ? $"，跳过 {skipped} 个重复或无法识别的条目。" : "。");
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
