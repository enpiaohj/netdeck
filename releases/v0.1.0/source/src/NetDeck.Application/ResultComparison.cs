using NetDeck.Domain;

namespace NetDeck.Application;

/// <summary>与上次相同范围的测试相比的变化。</summary>
public enum ResultChange
{
    None,
    Improved,
    Degraded,
}

/// <summary>
/// 结果对比：只比较两侧都有确定结果的项，“可用 / 可连接”视为正常，警告、失败、未确认为异常。
/// 未执行（<see cref="ResultGrade.NotChecked"/>）不参与对比，避免把“本次没测”当成变化。
/// </summary>
public static class ResultComparison
{
    public static bool TryCompare(ResultGrade? previous, ResultGrade? current, out ResultChange change)
    {
        change = ResultChange.None;
        if (previous is not { } before || current is not { } now) return false;
        if (before == ResultGrade.NotChecked || now == ResultGrade.NotChecked) return false;

        var wasNormal = IsNormal(before);
        var isNormal = IsNormal(now);
        if (wasNormal == isNormal) return true;
        change = isNormal ? ResultChange.Improved : ResultChange.Degraded;
        return true;
    }

    public static bool IsNormal(ResultGrade grade) => grade is ResultGrade.Usable or ResultGrade.Connectable;
}
