using System.Windows;
using NetDeck.Domain;
using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;

namespace NetDeck.Desktop.Services;

/// <summary>主题偏好：浅色、深色、跟随系统。</summary>
public enum ThemePreference
{
    System,
    Light,
    Dark,
}

/// <summary>
/// 主题切换：同时切换 WPF-UI 控件主题与本程序的语义色板（Themes/Tokens.*.xaml）。
/// 色板一律以 DynamicResource 引用，替换合并字典即可全局生效，不重建页面。
/// </summary>
public static class ThemeService
{
    private const string PreferenceKey = "ui.theme";
    private const int TokenDictionaryIndex = 2; // App.xaml 合并字典顺序：WPF-UI 主题、WPF-UI 控件、语义色板

    private static Window? _window;
    private static Window? _watched;

    public static ThemePreference Preference { get; private set; } = ThemePreference.System;

    /// <summary>当前实际生效的主题是否为深色。</summary>
    public static bool IsDark => ApplicationThemeManager.GetAppTheme() == ApplicationTheme.Dark;

    public static event EventHandler? Changed;

    /// <summary>窗口创建后调用：读取保存的偏好并应用。</summary>
    public static void Initialize(Window window)
    {
        _window = window;
        window.SourceInitialized += (_, _) => ApplyTitleBar(window);
        // WPF-UI 在加载与激活后才隐藏标题栏文字，需在其之后再次恢复
        window.Loaded += (_, _) => ApplyTitleBar(window);
        window.ContentRendered += (_, _) => ApplyTitleBar(window);
        window.Activated += (_, _) => ApplyTitleBar(window);
        ApplicationThemeManager.Changed += (theme, _) => ApplyTokens(theme == ApplicationTheme.Dark);
        Preference = Enum.TryParse<ThemePreference>(UiState.GetPreference(PreferenceKey), out var saved)
            ? saved
            : ThemePreference.System;
        Apply(Preference, persist: false);
    }

    public static void Set(ThemePreference preference) => Apply(preference, persist: true);

    /// <summary>在浅色与深色之间切换（不再跟随系统）。</summary>
    public static void Toggle() => Set(IsDark ? ThemePreference.Light : ThemePreference.Dark);

    private static void Apply(ThemePreference preference, bool persist)
    {
        Preference = preference;
        if (persist) UiState.SetPreference(PreferenceKey, preference.ToString());

        if (_watched is not null)
        {
            try
            {
                SystemThemeWatcher.UnWatch(_watched);
            }
            catch (InvalidOperationException ex)
            {
                // 窗口尚未加载时 WPF-UI 不允许取消监听；此时仅记录，主题仍按新偏好应用
                AppLog.Warn($"取消跟随系统主题失败：{ex.Message}");
            }
            _watched = null;
        }
        var backdrop = BackdropFor(_window);
        switch (preference)
        {
            case ThemePreference.Light:
                ApplicationThemeManager.Apply(ApplicationTheme.Light, backdrop);
                break;
            case ThemePreference.Dark:
                ApplicationThemeManager.Apply(ApplicationTheme.Dark, backdrop);
                break;
            default:
                ApplicationThemeManager.ApplySystemTheme();
                if (_window is not null)
                {
                    SystemThemeWatcher.Watch(_window, backdrop);
                    _watched = _window;
                }
                break;
        }
        // ApplicationThemeManager.Changed 在主题未变化时不触发：此处再同步一次色板
        ApplyTokens(IsDark);
        ApplyTitleBar(_window);
        // 偏好变化（如“跟随系统”改为同色的“浅色”）也要通知界面更新选项
        Changed?.Invoke(null, EventArgs.Empty);
    }

    /// <summary>支持 Mica 的系统用 Mica；否则（Windows 10、Windows Server 2022 等）用纯色背景。</summary>
    public static WindowBackdropType BackdropFor(Window? window) => WindowBackdropType.None;

    /// <summary>
    /// 让系统标题栏跟随应用主题（与 ADVerify 相同的做法：使用系统原生标题栏）。
    /// 属性 20 自 Windows 10 2004 起可用，更早版本用 19；系统不支持时保持系统标题栏，不视为错误。
    /// </summary>
    public static void ApplyTitleBar(Window? window)
    {
        if (window is null) return;
        var handle = new System.Windows.Interop.WindowInteropHelper(window).Handle;
        if (handle == IntPtr.Zero) return; // 窗口句柄尚未创建：Loaded 时会再次应用
        RestoreCaption(handle);
        window.Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.ContextIdle,
            new Action(() => RestoreCaption(handle)));
        var dark = IsDark ? 1 : 0;
        if (DwmSetWindowAttribute(handle, 20, ref dark, sizeof(int)) != 0)
            _ = DwmSetWindowAttribute(handle, 19, ref dark, sizeof(int));
        // Windows 11：显式设置标题栏底色与文字色，避免文字与底色相同而看不见（旧系统忽略该属性）
        if (System.Windows.Application.Current.TryFindResource("WindowBackground") is System.Windows.Media.SolidColorBrush back)
        {
            var color = ToColorRef(back.Color);
            _ = DwmSetWindowAttribute(handle, 35, ref color, sizeof(int));
        }
        if (System.Windows.Application.Current.TryFindResource("TextPrimary") is System.Windows.Media.SolidColorBrush text)
        {
            var color = ToColorRef(text.Color);
            _ = DwmSetWindowAttribute(handle, 36, ref color, sizeof(int));
        }
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct WtaOptions
    {
        public uint Flags;
        public uint Mask;
    }

    [System.Runtime.InteropServices.DllImport("uxtheme.dll", ExactSpelling = true)]
    private static extern int SetWindowThemeAttribute(IntPtr hwnd, int attribute, ref WtaOptions options, int size);

    /// <summary>WPF-UI 应用主题时会隐藏标题栏文字与图标；此处恢复系统标题栏的绘制。</summary>
    private static void RestoreCaption(IntPtr handle)
    {
        var options = new WtaOptions { Flags = 0, Mask = 0x1 | 0x2 | 0x4 | 0x8 };
        _ = SetWindowThemeAttribute(handle, 1, ref options, System.Runtime.InteropServices.Marshal.SizeOf<WtaOptions>());
    }

    private static int ToColorRef(System.Windows.Media.Color c) => c.R | (c.G << 8) | (c.B << 16);

    [System.Runtime.InteropServices.DllImport("dwmapi.dll", ExactSpelling = true)]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    private static readonly string AssemblyName = typeof(ThemeService).Assembly.GetName().Name!;

    private static bool? _tokensDark;

    private static void ApplyTokens(bool dark)
    {
        if (_tokensDark == dark) return;
        var merged = System.Windows.Application.Current.Resources.MergedDictionaries;
        if (merged.Count <= TokenDictionaryIndex)
        {
            AppLog.Warn("语义色板未找到，主题切换未生效。");
            return;
        }
        merged[TokenDictionaryIndex] = new ResourceDictionary
        {
            Source = new Uri($"pack://application:,,,/{AssemblyName};component/Themes/Tokens.{(dark ? "Dark" : "Light")}.xaml"),
        };
        _tokensDark = dark;
        Changed?.Invoke(null, EventArgs.Empty);
    }
}
