using System.Windows;

namespace NetDeck.Desktop.Services;

/// <summary>界面密度：只压缩表格行高（舒适 36 / 紧凑 28），其余尺寸不变。</summary>
public static class DensityService
{
    public const string Comfortable = "comfortable";
    public const string Compact = "compact";

    public static void Apply(string? density)
    {
        if (System.Windows.Application.Current is not { } app) return;
        app.Resources["DataRowHeight"] = density == Compact ? 28.0 : 36.0;
    }

    public static string Label(string? density) => density == Compact ? "紧凑" : "舒适";
}
