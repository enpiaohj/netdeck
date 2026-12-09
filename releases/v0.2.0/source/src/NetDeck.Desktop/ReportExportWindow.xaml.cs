using System.Windows;

namespace NetDeck.Desktop;

public partial class ReportExportWindow : Wpf.Ui.Controls.FluentWindow
{
    private ReportExportWindow()
    {
        InitializeComponent();
        Loaded += (_, _) => IncludeSnapshot.Focus();
    }

    internal static bool? ChooseSnapshot(Window? owner)
    {
        var dialog = new ReportExportWindow { Owner = owner };
        return dialog.ShowDialog() == true ? dialog.IncludeSnapshot.IsChecked == true : null;
    }

    private void Export_Click(object sender, RoutedEventArgs e) => DialogResult = true;
}
