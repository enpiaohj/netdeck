using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using NetDeck.Desktop.Services;

namespace NetDeck.Desktop.Pages;

public partial class TestWorkspace : UserControl
{
    private readonly PortTestPage _ports = new();
    private readonly QuickTestPage _protocol;
    private readonly ScenarioPage _scenario;
    private readonly SourceComparePage _sourceCompare = new();

    public TestWorkspace()
    {
        InitializeComponent();
        UiState.Bind(Target, "target");
        PortActions = _ports.DetachHeaderActions();
        PortActions.PreviewKeyDown += Workspace_KeyDown;
        _protocol = new QuickTestPage(Target);
        _scenario = new ScenarioPage(Target);
        PreviewKeyDown += Workspace_KeyDown;
        SelectMode("porttest");
    }

    internal FrameworkElement PortActions { get; }

    /// <summary>切换检查方式。分段按钮在页头（MainWindow），此处只负责内容与目标行的显隐。</summary>
    internal void SelectMode(string key)
    {
        // 从端口测试切走且目标框为空时，把端口页的单个目标带入，减少重复输入
        if (Editor.Content == _ports && Target.Text.Length == 0 && _ports.SingleHost is { } host)
        {
            Target.Text = host;
        }
        TargetBar.Visibility = key is "porttest" or "sourcecompare" ? Visibility.Collapsed : Visibility.Visible;
        Editor.Content = key switch
        {
            "quicktest" => _protocol,
            "scenario" => _scenario,
            "sourcecompare" => _sourceCompare,
            _ => (UserControl)_ports,
        };
    }

    private void Workspace_KeyDown(object sender, KeyEventArgs e)
    {
        if (Keyboard.Modifiers != ModifierKeys.None ||
            (e.Key != Key.F5 && !(e.Key == Key.Enter && Target.IsKeyboardFocusWithin && !Target.IsDropDownOpen))) return;
        e.Handled = true;
        var button = Editor.Content switch
        {
            QuickTestPage => _protocol.StartButton,
            ScenarioPage => _scenario.RunButton,
            SourceComparePage => _sourceCompare.RunButton,
            _ => _ports.RunButton,
        };
        if (button.IsEnabled) button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, button));
    }
}
