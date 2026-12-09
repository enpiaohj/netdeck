using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using NetDeck.Application;
using NetDeck.Domain;
using Forms = System.Windows.Forms;

namespace NetDeck.Desktop.Services;

/// <summary>
/// 通知区域图标：关闭或最小化主窗口后，监测继续在后台运行。
/// 左键单击或菜单“打开 NetDeck”恢复窗口；菜单“退出”结束监测并退出程序。
/// </summary>
public sealed class TrayIconService : IDisposable
{
    private Forms.NotifyIcon? _icon;
    private Icon? _ownedIcon;
    private bool _disposed;

    /// <summary>请求恢复主窗口。</summary>
    public event EventHandler? OpenRequested;

    /// <summary>请求停止监测并退出程序。</summary>
    public event EventHandler? ExitRequested;

    public bool IsVisible => _icon?.Visible == true;

    /// <summary>显示图标（已显示时不重复创建）。</summary>
    public void Show(string text)
    {
        if (_disposed) return;
        if (_icon is null)
        {
            try
            {
                _icon = new Forms.NotifyIcon
                {
                    Icon = LoadIcon(),
                    Text = Clip(text),
                    Visible = false,
                    ContextMenuStrip = BuildMenu(),
                };
                _icon.MouseClick += (_, e) =>
                {
                    if (e.Button == Forms.MouseButtons.Left) OpenRequested?.Invoke(this, EventArgs.Empty);
                };
                _icon.DoubleClick += (_, _) => OpenRequested?.Invoke(this, EventArgs.Empty);
            }
            catch (Exception ex) when (ex is InvalidOperationException or ExternalException or ArgumentException)
            {
                AppLog.Warn($"无法创建通知区域图标：{ex.Message}");
                return;
            }
        }
        _icon.Text = Clip(text);
        _icon.Visible = true;
    }

    public void UpdateText(string text)
    {
        if (_icon is null) return;
        try
        {
            _icon.Text = Clip(text);
        }
        catch (Exception ex) when (ex is ArgumentException or ObjectDisposedException)
        {
            AppLog.Warn($"无法更新通知区域提示：{ex.Message}");
        }
    }

    public void Hide()
    {
        if (_icon is null) return;
        _icon.Visible = false;
    }

    /// <summary>首次隐藏到通知区域时提示一次（不重复打扰）。</summary>
    public void NotifyHidden()
    {
        if (_icon is null || !_icon.Visible) return;
        try
        {
            _icon.ShowBalloonTip(4000, "NetDeck 仍在运行",
                "监测继续在后台进行。左键单击通知区域图标可恢复窗口。", Forms.ToolTipIcon.Info);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ExternalException)
        {
            AppLog.Warn($"无法显示通知区域提示：{ex.Message}");
        }
    }

    private Forms.ContextMenuStrip BuildMenu()
    {
        var menu = new Forms.ContextMenuStrip();
        var open = new Forms.ToolStripMenuItem("打开 NetDeck");
        open.Click += (_, _) => OpenRequested?.Invoke(this, EventArgs.Empty);
        var exit = new Forms.ToolStripMenuItem("停止监测并退出");
        exit.Click += (_, _) => ExitRequested?.Invoke(this, EventArgs.Empty);
        menu.Items.Add(open);
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add(exit);
        return menu;
    }

    /// <summary>优先用程序自身的图标，取不到时退回系统图标。</summary>
    private Icon LoadIcon()
    {
        try
        {
            if (Environment.ProcessPath is { } path && Icon.ExtractAssociatedIcon(path) is { } icon)
                return _ownedIcon = icon;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
        {
            AppLog.Warn($"无法读取程序图标，使用系统默认图标：{ex.Message}");
        }
        return SystemIcons.Application;
    }

    private static string Clip(string text) => text.Length <= 60 ? text : text[..60];

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_icon is not null)
        {
            try
            {
                _icon.Visible = false;
                _icon.ContextMenuStrip?.Dispose();
                _icon.Dispose();
            }
            catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
            {
                AppLog.Warn($"无法清理通知区域图标：{ex.Message}");
            }
            _icon = null;
        }
        _ownedIcon?.Dispose();
        _ownedIcon = null;
    }
}
