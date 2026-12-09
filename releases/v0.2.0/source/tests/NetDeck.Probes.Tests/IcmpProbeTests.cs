using System.ComponentModel;
using System.Net;
using System.Net.NetworkInformation;
using NetDeck.Domain;
using NetDeck.Probes;

namespace NetDeck.Probes.Tests;

public class IcmpProbeTests
{
    private static readonly IPAddress Target = IPAddress.Parse("192.0.2.20");
    private static readonly IPAddress Gateway = IPAddress.Parse("192.0.2.1");

    [Theory]
    [InlineData(IPStatus.DestinationHostUnreachable, TransportOutcome.Unreachable)]
    [InlineData(IPStatus.TimedOut, TransportOutcome.Timeout)]
    [InlineData(IPStatus.TtlExpired, TransportOutcome.Inconclusive)]
    [InlineData(IPStatus.NoResources, TransportOutcome.LocalError)]
    public async Task PingPreservesDistinctOutcomes(IPStatus status, TransportOutcome expected)
    {
        var probe = new IcmpProbe((_, _, _) => Task.FromResult(new IcmpProbe.EchoSample(status)));

        var run = await probe.ExecuteAsync(Target, 2, Request(ProbeType.IcmpPing));

        Assert.Equal(expected, run.Transport);
        Assert.Contains("回显应答 0/2", run.TransportDetail);
        Assert.NotNull(run.Stages.Single().Duration);
    }

    [Fact]
    public async Task LaterLocalErrorDoesNotEraseEchoAlreadyReceived()
    {
        var index = 0;
        var probe = new IcmpProbe((_, _, _) => ++index == 1
            ? Task.FromResult(new IcmpProbe.EchoSample(IPStatus.Success, Target, 7))
            : Task.FromException<IcmpProbe.EchoSample>(new Win32Exception(5)));

        var run = await probe.ExecuteAsync(Target, 2, Request(ProbeType.IcmpPing));

        Assert.Equal(TransportOutcome.Success, run.Transport);
        Assert.Contains("回显应答 1/2", ConclusionEvaluator.Evaluate(run).Rationale);
        Assert.Contains(run.Observations, observation => observation.Text.Contains("本机无法完成"));
    }

    [Fact]
    public async Task TraceContinuesPastSilentHopAndAcceptsIpv6HopLimitStatus()
    {
        var target = IPAddress.Parse("2001:db8::20");
        var gateway = IPAddress.Parse("2001:db8::1");
        var probe = new IcmpProbe((_, ttl, _) => Task.FromResult(ttl switch
        {
            1 => new IcmpProbe.EchoSample(IPStatus.TimeExceeded, gateway),
            2 => new IcmpProbe.EchoSample(IPStatus.TimedOut),
            _ => new IcmpProbe.EchoSample(IPStatus.Success, target),
        }));

        var run = await probe.TraceRouteAsync(target, 5, 3, Request(ProbeType.TraceRoute));

        Assert.Equal(TransportOutcome.Success, run.Transport);
        var hops = run.Observations.Where(observation => observation.Attributes.ContainsKey("ttl")).ToArray();
        Assert.Equal(3, hops.Length);
        Assert.Equal(gateway.ToString(), hops[0].Attributes["address"]);
        Assert.Equal("0", hops[1].Attributes["replies"]);
        Assert.Contains("第 3 跳", run.TransportDetail);
    }

    [Fact]
    public async Task TraceAtHopLimitCanHaveObservedRoutersWithoutReachingDestination()
    {
        var probe = new IcmpProbe((_, _, _) => Task.FromResult(new IcmpProbe.EchoSample(IPStatus.TtlExpired, Gateway)));

        var run = await probe.TraceRouteAsync(Target, 2, 3, Request(ProbeType.TraceRoute));

        Assert.Equal(TransportOutcome.Inconclusive, run.Transport);
        Assert.Equal(ConclusionLevel.Unconfirmed, ConclusionEvaluator.Evaluate(run).Level);
        Assert.Contains("已探测 2 跳", run.TransportDetail);
    }

    private static ProbeRequest Request(ProbeType type) => new()
    {
        RunId = RunId.New(),
        Parameters = new ProbeParameters
        {
            ProbeType = type,
            RequestedTarget = Target.ToString(),
            Timeout = TimeSpan.FromSeconds(1),
        },
    };
}
