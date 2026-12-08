using System.Windows;

namespace NetDeck.Desktop;

/// <summary>保存常用任务：填写名称并确认内容（目标、测试类型）。</summary>
public partial class SaveTaskWindow : Window
{
    public SaveTaskWindow(string kindLabel, string suggestedName, string content)
    {
        InitializeComponent();
        NameInput.Text = suggestedName;
        SummaryText.Text = $"{kindLabel}｜{content}";
        Loaded += (_, _) =>
        {
            NameInput.Focus();
            NameInput.SelectAll();
        };
    }

    /// <summary>用户填写的任务名称。</summary>
    public string TaskName => NameInput.Text.Trim();

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        if (TaskName.Length == 0)
        {
            NameError.Text = "请填写常用任务名称。";
            NameError.Visibility = Visibility.Visible;
            NameInput.Focus();
            return;
        }
        DialogResult = true;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;
}
