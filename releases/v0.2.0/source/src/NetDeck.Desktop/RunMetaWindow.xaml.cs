using System.Windows;

namespace NetDeck.Desktop;

/// <summary>编辑一条诊断记录的标签与备注。</summary>
public partial class RunMetaWindow : Window
{
    /// <summary>标签最多数量，避免标签栏被挤满。</summary>
    public const int MaxTags = 10;

    public RunMetaWindow(IEnumerable<string> tags, string? note)
    {
        InitializeComponent();
        TagInput.Text = string.Join("，", tags);
        NoteInput.Text = note ?? "";
        Loaded += (_, _) =>
        {
            TagInput.Focus();
            TagInput.SelectAll();
        };
    }

    /// <summary>保存后的标签列表（已去重、去空）。</summary>
    public IReadOnlyList<string> Tags { get; private set; } = [];

    /// <summary>保存后的备注；空字符串表示没有备注。</summary>
    public string Note { get; private set; } = "";

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        var tags = TagInput.Text
            .Split([',', '，', '、', ';', '；', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.CurrentCultureIgnoreCase)
            .ToList();
        if (tags.Count > MaxTags)
        {
            TagError.Text = $"标签最多 {MaxTags} 个，请精简后再保存。";
            TagError.Visibility = Visibility.Visible;
            TagInput.Focus();
            return;
        }
        if (tags.Any(t => t.Length > 24))
        {
            TagError.Text = "单个标签最多 24 个字符。";
            TagError.Visibility = Visibility.Visible;
            TagInput.Focus();
            return;
        }

        Tags = tags;
        Note = NoteInput.Text.Trim();
        DialogResult = true;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;
}
