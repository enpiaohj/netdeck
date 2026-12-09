using System.ComponentModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using NetDeck.Application;
using NetDeck.Desktop.Services;
using NetDeck.Domain;

namespace NetDeck.Desktop;

/// <summary>
/// 端口包管理：内置端口包只读（可复制为自定义端口包）；自定义端口包保存到本地数据库。
/// 编辑方式：直接输入端口，说明由常见端口名称自动识别。
/// </summary>
public partial class PortPackWindow : Wpf.Ui.Controls.FluentWindow
{
    public sealed record PackItem(PortPack? Pack)
    {
        public string Name => Pack?.Name ?? "新端口包";
        public string Summary => Pack is null ? "尚未保存" : $"{Pack.Entries.Count} 个端口" + (Pack.Description.Length > 0 ? $" · {Pack.Description}" : "");
        public Visibility BuiltinVisibility => Pack is { IsBuiltin: true } ? Visibility.Visible : Visibility.Collapsed;
        public override string ToString() => Pack is { IsBuiltin: true } ? $"{Name}（内置）" : Name;
    }

    /// <summary>关闭时最后选中的端口包 ID（供调用方选中）。</summary>
    public string? SelectedPackId { get; private set; }

    private bool _loading;
    private bool _builtin;
    private bool _readyToClose;
    private PackItem? _loaded;
    private string _baseline = "";
    private PortPackParseResult _parsed = new([], []);

    private PortPackWindow(string? selectId)
    {
        InitializeComponent();
        Reload(selectId);
        if (!AppServices.Instance.PortPacks.IsPersistent)
            StatusText.Text = "本地数据库不可用，自定义端口包仅在本次运行期间有效。";
    }

    /// <summary>以模态方式打开；返回关闭时选中的端口包 ID。</summary>
    public static string? Show(Window? owner, string? selectId)
    {
        var window = new PortPackWindow(selectId) { Owner = owner };
        window.ShowDialog();
        return window.SelectedPackId;
    }

    private PackItem? Current => PackList.SelectedItem as PackItem;

    private bool IsDirty => !_builtin && Snapshot() != _baseline;

    private string Snapshot() =>
        $"{NameInput.Text.Trim()}\u0001{DescInput.Text.Trim()}\u0001{PortPackText.Format(_parsed.Entries)}";

    // ---------- 列表与载入 ----------

    private void Reload(string? selectId, bool withNew = false)
    {
        _loading = true;
        var items = AppServices.Instance.PortPacks.All.Select(p => new PackItem(p)).ToList();
        if (withNew) items.Add(new PackItem(null));
        PackList.ItemsSource = items;
        PackList.SelectedItem = withNew
            ? items[^1]
            : items.FirstOrDefault(i => i.Pack?.Id == selectId) ?? items.FirstOrDefault();
        _loading = false;
        LoadEditor(Current);
    }

    private async void PackList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        var target = Current;
        // 有未保存的更改时先询问；取消则回到原选中项
        if (_loaded is not null && IsDirty)
        {
            _loading = true;
            PackList.SelectedItem = _loaded;
            _loading = false;
            if (!await ConfirmLeaveAsync().ConfigureAwait(true)) return;
            var items = PackList.ItemsSource as List<PackItem>;
            target = items?.FirstOrDefault(i => i.Pack is not null && i.Pack.Id == target?.Pack?.Id) ?? target;
            _loading = true;
            PackList.SelectedItem = target;
            _loading = false;
        }
        // 切换选中项时丢弃未保存的“新端口包”占位
        if (PackList.ItemsSource is List<PackItem> all && all.Any(i => i.Pack is null) && target?.Pack is not null)
        {
            Reload(target.Pack.Id);
            return;
        }
        LoadEditor(target);
    }

    private MessageBoxResult AskSaveChanges() =>
        System.Windows.MessageBox.Show(this, $"端口包“{NameInput.Text.Trim()}”有未保存的更改。是否保存？",
            "未保存的更改", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);

    private void LoadEditor(PackItem? item)
    {
        _loading = true;
        _loaded = item;
        var pack = item?.Pack;
        _builtin = pack is { IsBuiltin: true };
        NameInput.Text = pack is null ? "" : _builtin ? $"{pack.Name}（自定义）" : pack.Name;
        DescInput.Text = pack?.Description ?? "";
        PortsInput.Text = pack is null ? "" : PortPackText.FormatCompact(pack.Entries);
        NameInput.IsEnabled = DescInput.IsEnabled = !_builtin;
        PortsInput.IsReadOnly = _builtin;
        CommonButton.IsEnabled = !_builtin;
        ReadOnlyHint.Visibility = _builtin ? Visibility.Visible : Visibility.Collapsed;
        DeleteButton.IsEnabled = pack is { IsBuiltin: false };
        SaveAsButton.IsEnabled = pack is not null;
        SelectedPackId = pack?.Id ?? SelectedPackId;
        _parsed = PortPackText.ParseLoose(PortsInput.Text);
        _baseline = Snapshot();
        _loading = false;
        Refresh();
        if (pack is null) NameInput.Focus();
        StatusText.Text = pack is null ? "填写名称并输入端口后，选择“保存”。" : "";
    }

    // ---------- 校验与预览 ----------

    private void Meta_TextChanged(object sender, TextChangedEventArgs e) => Refresh();

    private void Ports_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_loading) return;
        _parsed = PortPackText.ParseLoose(PortsInput.Text);
        Refresh();
    }

    /// <summary>更新识别结果预览、提示与按钮状态。</summary>
    private void Refresh()
    {
        if (_loading || !IsInitialized) return;

        // 识别预览：每个端口显示协议、端口号与自动识别的名称
        PortChips.Children.Clear();
        foreach (var entry in _parsed.Entries) PortChips.Children.Add(Chip(entry));
        EmptyHint.Visibility = _parsed.Entries.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        var tcp = _parsed.Entries.Count(e => e.Protocol == PortProtocol.Tcp);
        var udp = _parsed.Entries.Count - tcp;
        PreviewLabel.Text = _parsed.Entries.Count == 0 ? "" : $"已识别 {_parsed.Entries.Count} 个端口（TCP {tcp} · UDP {udp}）";

        // 提示：错误优先，其次是重复提示
        var errors = _parsed.Errors;
        if (errors.Count > 0)
        {
            PortsHint.Text = string.Join("；", errors.Take(3)) + (errors.Count > 3 ? $"……共 {errors.Count} 处" : "");
            PortsHint.SetResourceReference(TextBlock.ForegroundProperty, "FailInk");
        }
        else if (_parsed.NoticeList.Count > 0)
        {
            PortsHint.Text = string.Join("；", _parsed.NoticeList.Take(3));
            PortsHint.SetResourceReference(TextBlock.ForegroundProperty, "WarnInk");
        }
        else
        {
            PortsHint.Text = _builtin ? "" : "只写端口号视为 TCP；用逗号、空格或换行分隔，用“-”表示范围；名称会自动识别。";
            PortsHint.SetResourceReference(TextBlock.ForegroundProperty, "TextTertiary");
        }

        // 名称
        var name = NameInput.Text.Trim();
        string? nameProblem = null;
        if (!_builtin)
        {
            if (BuiltinPortPacks.All.Any(b => b.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
                nameProblem = $"“{name}”是内置端口包的名称，请换一个名称。";
            else if (AppServices.Instance.PortPacks.User.Any(p => p.Id != _loaded?.Pack?.Id
                && p.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
                nameProblem = $"已存在同名端口包“{name}”。";
        }
        NameHint.Text = nameProblem ?? "";
        NameHint.Visibility = nameProblem is null ? Visibility.Collapsed : Visibility.Visible;

        SaveButton.IsEnabled = !_builtin && IsDirty;
        if (!_builtin && IsDirty) StatusText.Text = "有未保存的更改。";
        else if (StatusText.Text == "有未保存的更改。") StatusText.Text = "";
    }

    private static Border Chip(PortEntry entry)
    {
        var label = $"{(entry.Protocol == PortProtocol.Udp ? "UDP" : "TCP")} {entry.Port}"
            + (entry.Name.Length > 0 ? $"  {entry.Name}" : "");
        var chip = new Border
        {
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(8, 3, 8, 3),
            Margin = new Thickness(0, 0, 6, 6),
            BorderThickness = new Thickness(1),
        };
        chip.SetResourceReference(Border.BackgroundProperty, "SubtleBackground");
        chip.SetResourceReference(Border.BorderBrushProperty, "BorderLight");
        var text = new TextBlock { FontSize = 12, Text = label, VerticalAlignment = VerticalAlignment.Center };
        text.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        chip.Child = text;
        AutomationProperties.SetName(chip, label);
        return chip;
    }

    // ---------- 常用端口 ----------

    private void Common_Click(object sender, RoutedEventArgs e)
    {
        if (_builtin) return;
        var menu = new ContextMenu { PlacementTarget = CommonButton, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        foreach (var (title, list) in new[] { ("TCP", WellKnownPorts.Tcp), ("UDP", WellKnownPorts.Udp) })
        {
            var group = new MenuItem { Header = title, StaysOpenOnClick = true };
            foreach (var known in list)
            {
                var item = new MenuItem
                {
                    Header = known.Display,
                    IsCheckable = true,
                    StaysOpenOnClick = true,
                    IsChecked = _parsed.Entries.Any(x => x.Protocol == known.Protocol && x.Port == known.Port),
                };
                var captured = known;
                item.Click += (_, _) => ToggleKnown(captured, item.IsChecked);
                group.Items.Add(item);
            }
            menu.Items.Add(group);
        }
        menu.IsOpen = true;
    }

    private void ToggleKnown(WellKnownPort known, bool on)
    {
        var entries = _parsed.Entries.ToList();
        var index = entries.FindIndex(x => x.Protocol == known.Protocol && x.Port == known.Port);
        if (on && index < 0) entries.Add(new PortEntry(known.Protocol, known.Port, known.Name));
        else if (!on && index >= 0) entries.RemoveAt(index);
        PortsInput.Text = PortPackText.FormatCompact(entries);
    }

    // ---------- 新建 / 保存 / 删除 ----------

    /// <summary>离开当前编辑内容前确认：保存、放弃或取消；返回是否可以继续。</summary>
    private async Task<bool> ConfirmLeaveAsync()
    {
        if (_loaded is null || !IsDirty) return true;
        var choice = AskSaveChanges();
        if (choice == MessageBoxResult.Cancel) return false;
        if (choice == MessageBoxResult.No) return true;
        return await SaveCoreAsync(asNew: _loaded.Pack is null).ConfigureAwait(true);
    }

    private async void New_Click(object sender, RoutedEventArgs e)
    {
        if (_loaded?.Pack is null && !IsDirty) return; // 已在新建状态且未输入
        if (!await ConfirmLeaveAsync().ConfigureAwait(true)) return;
        Reload(null, withNew: true);
    }

    /// <summary>保存当前编辑内容；成功返回 true，失败在状态栏给出说明。</summary>
    private async Task<bool> SaveCoreAsync(bool asNew)
    {
        if (_parsed.Errors.Count > 0)
        {
            StatusText.Text = "请先修正无法识别的端口。";
            return false;
        }
        var name = NameInput.Text.Trim();
        // “另存为副本”遇到重名时自动改名，避免多一步手工修改
        if (asNew) name = UniqueName(name);
        var existing = !asNew && _loaded?.Pack is { IsBuiltin: false } p ? p.Id : null;
        try
        {
            var pack = await AppServices.Instance.PortPacks.SaveAsync(
                existing, name, DescInput.Text, _parsed.Entries).ConfigureAwait(true);
            SelectedPackId = pack.Id;
            Reload(pack.Id);
            StatusText.Text = $"已保存端口包“{pack.Name}”（{pack.Entries.Count} 个端口）。";
            return true;
        }
        catch (InvalidOperationException ex)
        {
            StatusText.Text = ex.Message.Replace('\n', '；');
        }
        catch (Exception ex)
        {
            AppLog.Error("端口包保存失败", ex);
            StatusText.Text = $"无法保存端口包：{ex.Message}";
        }
        return false;
    }

    private static string UniqueName(string name)
    {
        var store = AppServices.Instance.PortPacks;
        bool Taken(string n) => store.All.Any(p => p.Name.Equals(n, StringComparison.OrdinalIgnoreCase));
        if (!Taken(name)) return name;
        var candidate = name.Length + 3 > PortPackStore.MaxNameLength ? name[..(PortPackStore.MaxNameLength - 3)] + " 副本" : name + " 副本";
        for (var i = 2; Taken(candidate) && i < 100; i++)
        {
            var suffix = $" 副本{i}";
            candidate = (name.Length + suffix.Length > PortPackStore.MaxNameLength
                ? name[..(PortPackStore.MaxNameLength - suffix.Length)] : name) + suffix;
        }
        return candidate;
    }

    private async void Save_Click(object sender, RoutedEventArgs e) =>
        await SaveCoreAsync(asNew: _loaded?.Pack is null).ConfigureAwait(true);

    // 内置包复制时名称已带“（自定义）”；重名时自动加“副本”
    private async void SaveAs_Click(object sender, RoutedEventArgs e) =>
        await SaveCoreAsync(asNew: true).ConfigureAwait(true);

    private async void Delete_Click(object sender, RoutedEventArgs e)
    {
        if (_loaded?.Pack is not { IsBuiltin: false } pack) return;
        var confirm = System.Windows.MessageBox.Show(this, $"确定要删除自定义端口包“{pack.Name}”吗？此操作无法撤销。", "删除端口包",
            MessageBoxButton.OKCancel, MessageBoxImage.Warning);
        if (confirm != MessageBoxResult.OK) return;
        try
        {
            await AppServices.Instance.PortPacks.DeleteAsync(pack.Id).ConfigureAwait(true);
            if (SelectedPackId == pack.Id) SelectedPackId = null;
            Reload(null);
            StatusText.Text = $"已删除“{pack.Name}”。";
        }
        catch (Exception ex)
        {
            StatusText.Text = $"无法删除端口包：{ex.Message}";
        }
    }

    // ---------- 关闭 ----------

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.S && Keyboard.Modifiers == ModifierKeys.Control && SaveButton.IsEnabled)
        {
            e.Handled = true;
            Save_Click(this, new RoutedEventArgs());
            return;
        }
        base.OnPreviewKeyDown(e);
    }

    protected override async void OnClosing(CancelEventArgs e)
    {
        if (!_readyToClose && _loaded is not null && IsDirty)
        {
            e.Cancel = true;
            if (await ConfirmLeaveAsync().ConfigureAwait(true))
            {
                _readyToClose = true;
                Close();
            }
            return;
        }
        base.OnClosing(e);
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
