using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using NetDeck.Domain;
using NetDeck.Persistence;

namespace NetDeck.Desktop.Services;

/// <summary>
/// 界面偏好持久化：上次选择的源网卡、各输入框的最近输入，存入 SQLite（app_settings / recent_inputs）。
/// 内存缓存 + 异步写穿：界面调用是同步的，数据库写入在后台完成；数据库不可用时只保留本次运行内的记录。
/// 只保存主机名/IP/域名等非敏感输入。旧版 ui-state.json 会在首次启动时一次性导入。
/// </summary>
public static class UiState
{
    private const int MaxRecent = 15;
    private const string SourceKey = "ui.source-adapter";

    private static readonly object Gate = new();
    private static readonly string LegacyFile = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NetDeck", "ui-state.json");

    private static Dictionary<string, ObservableCollection<string>>? _recent;
    private static string? _sourceAdapterName;

    private static DiagnosisRepository? Repository =>
        AppServices.Instance is { PersistenceReady: true, Repository: { } repo } ? repo : null;

    private sealed class LegacyState
    {
        public string? SourceAdapter { get; set; }

        public Dictionary<string, List<string>> Recent { get; set; } = [];
    }

    /// <summary>上次选择的源网卡名（下次启动时优先恢复）。</summary>
    public static string? SourceAdapterName
    {
        get
        {
            EnsureLoaded();
            return _sourceAdapterName;
        }
        set
        {
            EnsureLoaded();
            if (_sourceAdapterName == value) return;
            _sourceAdapterName = value;
            Persist(repo => repo.SetSettingAsync(SourceKey, value ?? ""), "源网卡选择");
        }
    }

    /// <summary>读取界面偏好（如上次选择的端口包）。未保存返回 null。</summary>
    public static string? GetPreference(string key)
    {
        var repo = Repository;
        if (repo is null) return _memoryPreferences.GetValueOrDefault(key);
        try
        {
            var value = repo.GetSettingAsync("pref." + key).GetAwaiter().GetResult();
            return string.IsNullOrEmpty(value) ? null : value;
        }
        catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or InvalidOperationException)
        {
            AppLog.Warn($"界面偏好读取失败（已忽略）：{ex.Message}");
            return _memoryPreferences.GetValueOrDefault(key);
        }
    }

    public static void SetPreference(string key, string? value)
    {
        _memoryPreferences[key] = value ?? "";
        Persist(repo => repo.SetSettingAsync("pref." + key, value ?? ""), "界面偏好");
    }

    private static readonly Dictionary<string, string> _memoryPreferences = [];

    /// <summary>取某类输入的最近记录（最新在前）。同一 key 的所有输入框共享同一份列表。</summary>
    public static ObservableCollection<string> Recent(string key)
    {
        EnsureLoaded();
        lock (Gate)
        {
            if (!_recent!.TryGetValue(key, out var list))
                _recent[key] = list = [];
            return list;
        }
    }

    /// <summary>把下拉框的最近记录绑定到 key 对应的列表，并允许逐条删除。</summary>
    public static void Bind(ComboBox combo, string key)
    {
        combo.ItemsSource = Recent(key);
        AttachRecentTemplate(combo, key);
    }

    // ---- 最近输入下拉：每条记录带删除按钮 ----

    /// <summary>下拉框对应的最近输入类别（附加属性，供项模板判断与删除）。</summary>
    public static readonly DependencyProperty RecentKeyProperty =
        DependencyProperty.RegisterAttached("RecentKey", typeof(string), typeof(UiState),
            new PropertyMetadata(null));

    public static string? GetRecentKey(DependencyObject element) => (string?)element.GetValue(RecentKeyProperty);

    public static void SetRecentKey(DependencyObject element, string? value) =>
        element.SetValue(RecentKeyProperty, value);

    /// <summary>逐条删除最近记录的按钮命令；参数为列表项容器。</summary>
    public static ICommand RemoveRecentCommand { get; } = new RemoveRecentCommandImpl();

    /// <summary>
    /// 附加到下拉项内的删除按钮：按下时立即执行命令，并阻止 ComboBoxItem 因这次点击被选中，
    /// 避免删除动作把输入框内容改成被删的那一条。
    /// </summary>
    public static readonly DependencyProperty RemoveOnPressProperty =
        DependencyProperty.RegisterAttached("RemoveOnPress", typeof(bool), typeof(UiState),
            new PropertyMetadata(false, OnRemoveOnPressChanged));

    private static void OnRemoveOnPressChanged(DependencyObject element, DependencyPropertyChangedEventArgs e)
    {
        if (element is not Button button || e.NewValue is not true) return;
        button.PreviewMouseLeftButtonDown += (_, args) =>
        {
            args.Handled = true;
            if (button.Command is { } command && command.CanExecute(button.CommandParameter))
                command.Execute(button.CommandParameter);
        };
    }

    private static readonly Lazy<DataTemplate> RecentItemTemplate = new(BuildRecentItemTemplate);

    /// <summary>为下拉框设置“文本 + 删除”项模板；列表项来源可以混合系统默认值与最近输入。</summary>
    public static void AttachRecentTemplate(ComboBox combo, string key)
    {
        SetRecentKey(combo, key);
        combo.ItemTemplate = RecentItemTemplate.Value;
        if (combo.GetValue(RecentTemplateAttachedProperty) is true) return;
        combo.SetValue(RecentTemplateAttachedProperty, true);
        // 容器生成后再打上类别标记：项模板据此判断是否显示删除按钮（不依赖容器与下拉的父子关系时机）
        combo.ItemContainerGenerator.StatusChanged += (_, _) => StampRecentContainers(combo);
        combo.Loaded += (_, _) => StampRecentContainers(combo);
        StampRecentContainers(combo);
    }

    private static readonly DependencyProperty RecentTemplateAttachedProperty =
        DependencyProperty.RegisterAttached("RecentTemplateAttached", typeof(bool), typeof(UiState),
            new PropertyMetadata(false));

    private static void StampRecentContainers(ComboBox combo)
    {
        if (GetRecentKey(combo) is not { } key) return;
        foreach (var item in combo.Items)
        {
            if (combo.ItemContainerGenerator.ContainerFromItem(item) is not ComboBoxItem container) continue;
            container.Tag = key;
            container.SetValue(RecentOwnerProperty, combo);
        }
    }

    /// <summary>最近输入项所属的下拉框（仅设置在生成的列表项容器上）。</summary>
    private static readonly DependencyProperty RecentOwnerProperty =
        DependencyProperty.RegisterAttached("RecentOwner", typeof(ComboBox), typeof(UiState),
            new PropertyMetadata(null));

    /// <summary>无边框、透明背景的纯图标按钮模板（下拉项内的删除按钮）。</summary>
    private static ControlTemplate PlainIconButtonTemplate()
    {
        var border = new FrameworkElementFactory(typeof(Border));
        border.SetValue(Border.BackgroundProperty, Brushes.Transparent);
        border.SetValue(Border.CornerRadiusProperty, new CornerRadius(4));
        var presenter = new FrameworkElementFactory(typeof(ContentPresenter));
        presenter.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        presenter.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        border.AppendChild(presenter);
        return new ControlTemplate(typeof(Button)) { VisualTree = border };
    }

    private static DataTemplate BuildRecentItemTemplate()
    {
        var panel = new FrameworkElementFactory(typeof(DockPanel));

        var close = new FrameworkElementFactory(typeof(TextBlock));
        close.SetValue(TextBlock.TextProperty, "");
        close.SetValue(TextBlock.FontFamilyProperty, new FontFamily("Segoe MDL2 Assets, Segoe Fluent Icons"));
        close.SetValue(TextBlock.FontSizeProperty, 9.0);
        close.SetValue(TextBlock.ForegroundProperty, new SolidColorBrush(Color.FromRgb(0x6B, 0x72, 0x80)));
        close.SetValue(TextBlock.VerticalAlignmentProperty, VerticalAlignment.Center);
        close.SetValue(TextBlock.HorizontalAlignmentProperty, HorizontalAlignment.Center);

        var button = new FrameworkElementFactory(typeof(Button));
        button.SetValue(FrameworkElement.WidthProperty, 18.0);
        button.SetValue(FrameworkElement.HeightProperty, 18.0);
        button.SetValue(Control.TemplateProperty, PlainIconButtonTemplate());
        button.SetValue(FrameworkElement.CursorProperty, Cursors.Hand);
        button.SetValue(FrameworkElement.FocusableProperty, false);
        button.SetValue(FrameworkElement.ToolTipProperty, "从最近记录中删除");
        button.SetValue(Control.IsTabStopProperty, false);
        button.AppendChild(close);
        button.SetValue(DockPanel.DockProperty, Dock.Right);
        button.SetValue(FrameworkElement.MarginProperty, new Thickness(6, 0, 0, 0));
        button.SetValue(Button.CommandProperty, RemoveRecentCommand);
        button.SetValue(RemoveOnPressProperty, true);
        var item = new RelativeSource(RelativeSourceMode.FindAncestor, typeof(ComboBoxItem), 1);
        button.SetBinding(ButtonBase.CommandParameterProperty, new Binding { RelativeSource = item });
        var visibility = new MultiBinding { Converter = RecentItemVisibilityConverter.Instance };
        visibility.Bindings.Add(new Binding());
        visibility.Bindings.Add(new Binding("Tag") { RelativeSource = item });
        button.SetBinding(UIElement.VisibilityProperty, visibility);
        panel.AppendChild(button);

        var text = new FrameworkElementFactory(typeof(TextBlock));
        text.SetBinding(TextBlock.TextProperty, new Binding());
        text.SetValue(TextBlock.VerticalAlignmentProperty, VerticalAlignment.Center);
        text.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis);
        panel.AppendChild(text);

        return new DataTemplate { VisualTree = panel };
    }

    /// <summary>从最近记录中删除一条（仅本工具保存的最近输入；系统默认值不显示删除按钮）。</summary>
    private static void RemoveRecentItem(ComboBoxItem? item)
    {
        if (item?.Content is not string value) return;
        if (item.Tag is not string key) return;
        var combo = item.GetValue(RecentOwnerProperty) as ComboBox
            ?? ItemsControl.ItemsControlFromItemContainer(item) as ComboBox;
        var list = Recent(key);
        if (!list.Contains(value)) return;

        var text = combo?.Text;
        list.Remove(value);
        // 删除动作不应改写用户正在输入的文本
        if (combo is not null && text is not null && combo.Text != text) combo.Text = text;
        Persist(repo => repo.DeleteRecentAsync(key, value), "最近输入删除");
    }

    private sealed class RemoveRecentCommandImpl : ICommand
    {
        public event EventHandler? CanExecuteChanged { add { } remove { } }

        public bool CanExecute(object? parameter) => parameter is ComboBoxItem;

        public void Execute(object? parameter) => RemoveRecentItem(parameter as ComboBoxItem);
    }

    /// <summary>仅当列表项属于该下拉的最近输入时显示删除按钮（系统默认值如网卡 DNS 不显示）。</summary>
    private sealed class RecentItemVisibilityConverter : IMultiValueConverter
    {
        public static readonly RecentItemVisibilityConverter Instance = new();

        public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
        {
            if (values is not [string text, string key]) return Visibility.Collapsed;
            return Recent(key).Contains(text) ? Visibility.Visible : Visibility.Collapsed;
        }

        public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
            throw new NotSupportedException();
    }

    /// <summary>记住下拉框当前文本（去重、置顶、限长），并保持输入框文本不变。</summary>
    public static void Remember(ComboBox combo, string key)
    {
        var text = combo.Text?.Trim();
        if (string.IsNullOrEmpty(text)) return;

        var list = Recent(key);
        var index = list.IndexOf(text);
        if (index != 0)
        {
            if (index > 0) list.Move(index, 0);
            else list.Insert(0, text);
            while (list.Count > MaxRecent) list.RemoveAt(list.Count - 1);
            var usedUtc = DateTimeOffset.UtcNow; // 调用时刻定序，避免后台写入顺序影响“最近”排序
            Persist(repo => repo.AddRecentAsync(key, text, MaxRecent, default, usedUtc), "最近输入");
        }

        // 列表变动可能让编辑框清空选中项/文本，这里恢复
        if (combo.Text != text) combo.Text = text;
    }

    /// <summary>清除全部最近输入（设置页“清除历史输入”）。</summary>
    public static void ClearRecent()
    {
        EnsureLoaded();
        lock (Gate)
        {
            foreach (var list in _recent!.Values) list.Clear();
        }
        Persist(repo => repo.ClearRecentAsync(), "清除最近输入");
    }

    private static void EnsureLoaded()
    {
        lock (Gate)
        {
            if (_recent is not null) return;
            _recent = [];
            var repo = Repository;
            if (repo is null) return;

            try
            {
                MigrateLegacyFile(repo);

                var source = repo.GetSettingAsync(SourceKey).GetAwaiter().GetResult();
                _sourceAdapterName = string.IsNullOrEmpty(source) ? null : source;

                foreach (var kind in KnownKinds)
                {
                    var values = repo.ListRecentAsync(kind, MaxRecent).GetAwaiter().GetResult();
                    _recent[kind] = new ObservableCollection<string>(values);
                }
            }
            catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or InvalidOperationException)
            {
                AppLog.Warn($"界面偏好读取失败（已忽略）：{ex.Message}");
            }
        }
    }

    /// <summary>各输入框使用的类别（启动时预载）。</summary>
    private static readonly string[] KnownKinds = ["target", "domain", "ip", "hostport", "server", "dns"];

    /// <summary>旧版 JSON 偏好一次性导入数据库后改名保留（.migrated），不删除用户文件。</summary>
    private static void MigrateLegacyFile(DiagnosisRepository repo)
    {
        if (!File.Exists(LegacyFile)) return;
        try
        {
            var legacy = JsonSerializer.Deserialize<LegacyState>(File.ReadAllText(LegacyFile));
            if (legacy is not null)
            {
                if (!string.IsNullOrEmpty(legacy.SourceAdapter))
                    repo.SetSettingAsync(SourceKey, legacy.SourceAdapter).GetAwaiter().GetResult();
                var baseTime = DateTimeOffset.UtcNow;
                foreach (var (kind, values) in legacy.Recent)
                {
                    // 旧列表最新在前：从最旧开始写入，保持先后顺序
                    for (var i = values.Count - 1; i >= 0; i--)
                    {
                        repo.AddRecentAsync(kind, values[i], MaxRecent, default,
                            baseTime.AddMilliseconds(-i)).GetAwaiter().GetResult();
                    }
                }
            }
            File.Move(LegacyFile, LegacyFile + ".migrated", overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException
                                       or Microsoft.Data.Sqlite.SqliteException)
        {
            AppLog.Warn($"旧版界面偏好导入失败（已忽略）：{ex.Message}");
        }
    }

    /// <summary>后台写库：失败只记日志，不打断界面。</summary>
    private static void Persist(Func<DiagnosisRepository, Task> write, string what)
    {
        var repo = Repository;
        if (repo is null) return;
        _ = Task.Run(async () =>
        {
            try
            {
                await write(repo).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                AppLog.Warn($"{what}保存失败（本次运行内仍有效）：{ex.Message}");
            }
        });
    }
}
