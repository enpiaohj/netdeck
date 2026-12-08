using NetDeck.Application;
using NetDeck.Domain;
using Xunit;

namespace NetDeck.Domain.Tests;

/// <summary>与上次测试对比：只有确定结果参与，正常与异常的转换才算变化。</summary>
public class ResultComparisonTests
{
    [Theory]
    [InlineData(ResultGrade.Fail, ResultGrade.Usable, ResultChange.Improved)]
    [InlineData(ResultGrade.Unconfirmed, ResultGrade.Connectable, ResultChange.Improved)]
    [InlineData(ResultGrade.Usable, ResultGrade.Fail, ResultChange.Degraded)]
    [InlineData(ResultGrade.Connectable, ResultGrade.Unconfirmed, ResultChange.Degraded)]
    [InlineData(ResultGrade.Usable, ResultGrade.Connectable, ResultChange.None)]
    [InlineData(ResultGrade.Fail, ResultGrade.Warning, ResultChange.None)]
    public void TryCompare_正常与异常的转换(ResultGrade before, ResultGrade now, ResultChange expected)
    {
        Assert.True(ResultComparison.TryCompare(before, now, out var change));
        Assert.Equal(expected, change);
    }

    [Theory]
    [InlineData(null, ResultGrade.Usable)]
    [InlineData(ResultGrade.Fail, null)]
    [InlineData(ResultGrade.NotChecked, ResultGrade.Usable)]
    [InlineData(ResultGrade.Fail, ResultGrade.NotChecked)]
    public void TryCompare_缺少确定结果时不比较(ResultGrade? before, ResultGrade? now)
    {
        Assert.False(ResultComparison.TryCompare(before, now, out var change));
        Assert.Equal(ResultChange.None, change);
    }
}
