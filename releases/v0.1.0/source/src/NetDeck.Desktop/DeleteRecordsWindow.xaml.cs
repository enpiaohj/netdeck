using System.Windows;

namespace NetDeck.Desktop;

public partial class DeleteRecordsWindow : Wpf.Ui.Controls.FluentWindow
{
    private bool _deleteFiles;

    private DeleteRecordsWindow(int count)
    {
        InitializeComponent();
        Description.Text = $"将删除所选 {count} 条诊断记录。此操作无法撤销。";
        Loaded += (_, _) => CancelButton.Focus();
    }

    internal static bool? ChooseFiles(Window? owner, int count)
    {
        var dialog = new DeleteRecordsWindow(count) { Owner = owner };
        return dialog.ShowDialog() == true ? dialog._deleteFiles : null;
    }

    private void DeleteRecords_Click(object sender, RoutedEventArgs e) => DialogResult = true;

    private void DeleteFiles_Click(object sender, RoutedEventArgs e)
    {
        _deleteFiles = true;
        DialogResult = true;
    }
}
