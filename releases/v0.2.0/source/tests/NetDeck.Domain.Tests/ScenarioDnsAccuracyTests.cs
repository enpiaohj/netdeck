using System.Net;
using NetDeck.Application;
using NetDeck.Domain;
using NetDeck.Probes;
using Xunit;

namespace NetDeck.Domain.Tests;

public class ScenarioDnsAccuracyTests
{
    [Fact]
    public async Task 未填域名不会拼出错误的SRV查询()
    {
        var request = new DiagnosisRequest { RequestedTarget = IPAddress.Loopback.ToString(), DomainName = " " };
        var executor = new ProbeStepExecutor(request, SystemNameResolver.Instance);
        var srv = BuiltinTemplates.AdClientToDc.Steps[0];
        var result = await executor.ExecuteStepAsync(srv, IPAddress.Loopback, RunId.New(), CancellationToken.None);
        Assert.Equal(TransportOutcome.NotExecuted, result.Transport);
        Assert.Equal(ResultGrade.NotChecked, ResultGrading.Of(result));
        Assert.Contains("未提供域名", Assert.Single(result.Observations).Text);
    }

    [Fact]
    public async Task 解析失败不能当成目标端口失败()
    {
        var result = await new DiagnosisOrchestrator(new MissingNameResolver()).ExecuteAsync(new DiagnosisRequest
        {
            RequestedTarget = "dc01.corp.example.test",
            ScenarioId = BuiltinTemplates.AdClientToDc.Id,
        }, ct: CancellationToken.None);
        Assert.Equal(TransportOutcome.NameResolutionFailed, result.Run.Probes[0].Transport);
        Assert.Contains("NXDOMAIN", Assert.Single(result.Run.Probes[0].Observations).Text);
        Assert.Equal(BuiltinTemplates.AdClientToDc.Steps.Count + 1, result.Run.Probes.Count);
        Assert.All(result.Run.Probes.Skip(1), p => Assert.Equal(ResultGrade.NotChecked, ResultGrading.Of(p)));
        Assert.Contains("未连接目标", Assert.Single(Assert.Single(result.Run.Findings).Limitations));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void 有未检查项时任务不能判为全部通过(bool addTcpResult)
    {
        var run = new DiagnosisRun { SourceHost = "test", RequestedTarget = "example.test", AppVersion = NetDeckInfo.Version };
        var parameters = new ProbeParameters { ProbeType = ProbeType.TcpConnect, RequestedTarget = run.RequestedTarget };
        run.Probes.Add(new ProbeRun { RunId = run.Id, Parameters = parameters });
        if (addTcpResult)
            run.Probes.Add(new ProbeRun { RunId = run.Id, Parameters = parameters, Transport = TransportOutcome.Success });

        var summary = FindingFactory.CreateFindings(run, null)[^1];
        Assert.Equal(ConclusionLevel.NotChecked, summary.Level);
        Assert.Null(summary.Inference);
        var facts = Assert.Single(summary.ObservedFacts);
        Assert.Contains(addTcpResult ? "已执行 1 项" : "已执行 0 项", facts);
        Assert.Contains("未检查 1 项", facts);
        if (addTcpResult) Assert.Contains("仅传输层通过 1 项", facts);
    }

    private sealed class MissingNameResolver : INameResolver
    {
        public Task<IReadOnlyList<IPAddress>> ResolveAsync(string host, CancellationToken ct) =>
            Task.FromException<IReadOnlyList<IPAddress>>(new ProbeNameResolutionException(host,
                new InvalidOperationException(), "所选 DNS 服务器返回 NXDOMAIN。"));
    }
}
