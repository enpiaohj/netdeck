using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using NetDeck.Domain;

namespace NetDeck.Probes;

/// <summary>
/// ICMP 探针：目标回显与 TTL 递增路径探测（设计文档 4.3）。
/// 中间跳无回复且终点可达时显示"此跳未回复"，不据此定性丢包。
/// </summary>
public sealed class IcmpProbe : ProbeBase
{
    internal readonly record struct EchoSample(IPStatus Status, IPAddress? From = null, long RttMs = 0,
        string? LocalError = null);

    private readonly Func<IPAddress, byte, ProbeRequest, Task<EchoSample>> _send;

    public IcmpProbe() : this(SendOnceAsync) { }

    internal IcmpProbe(Func<IPAddress, byte, ProbeRequest, Task<EchoSample>> send) => _send = send;

    public override ProbeType Type => ProbeType.IcmpPing;

    public override string DisplayName => "ICMP Ping";

    /// <summary>
    /// 发送一次回显。指定了 IPv4 源地址且目标为 IPv4 时走 IcmpSendEcho2Ex 真正绑定源地址；
    /// 否则用 .NET Ping（无法绑定，由调用方标注限制）。
    /// </summary>
    private static async Task<EchoSample> SendOnceAsync(IPAddress target, byte ttl, ProbeRequest request)
    {
        var timeoutMs = (int)request.Parameters.Timeout.TotalMilliseconds;
        var payload = new byte[32];
        if (request.SourceAddress is { AddressFamily: AddressFamily.InterNetwork } source &&
            target.AddressFamily == AddressFamily.InterNetwork)
        {
            var (status, from, rtt) = await Task.Run(() => IcmpEchoV4.Send(source, target, timeoutMs, ttl, payload),
                    request.CancellationToken)
                .ConfigureAwait(false);
            return new EchoSample(status, from, rtt);
        }

        using var ping = new Ping();
        var reply = await ping.SendPingAsync(target, request.Parameters.Timeout, payload,
                new PingOptions(ttl, dontFragment: target.AddressFamily == AddressFamily.InterNetwork),
                request.CancellationToken)
            .ConfigureAwait(false);
        return new EchoSample(reply.Status, reply.Address, reply.RoundtripTime);
    }

    /// <summary>本次请求能否真正绑定源地址（IPv4 源 + IPv4 目标）。</summary>
    private static bool CanBindSource(IPAddress target, ProbeRequest request) =>
        request.SourceAddress is { AddressFamily: AddressFamily.InterNetwork } &&
        target.AddressFamily == AddressFamily.InterNetwork;

    /// <summary>登记源地址：可绑定则记录实际源地址，否则如实标注限制且不写源地址。</summary>
    private void RegisterSource(ProbeRun run, IPAddress target, ProbeRequest request, string scope)
    {
        if (request.SourceAddress is null) return;
        if (CanBindSource(target, request))
        {
            run.SourceAddress = request.SourceAddress.ToString();
            run.AddObservation(Observation.Now(
                $"{scope}绑定源地址 {request.SourceAddress}。", DisplayName));
        }
        else
        {
            NoteSourceNotBindable(run, request, DisplayName, scope, "仅支持 IPv4 源地址访问 IPv4 目标");
        }
    }

    public async Task<ProbeRun> ExecuteAsync(IPAddress target, int sampleCount, ProbeRequest request)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sampleCount);
        var run = NewRun(request);
        run.ResolvedAddresses = [target.ToString()];
        RegisterSource(run, target, request, "ICMP 回显");

        var timer = Stopwatch.StartNew();
        var samples = new List<EchoSample>();
        for (int i = 0; i < sampleCount; i++)
        {
            var sample = await ReceiveSampleAsync(target, 64, request).ConfigureAwait(false);
            samples.Add(sample);
            run.AddObservation(Observation.Now($"样本 {i + 1}/{sampleCount}：{Describe(sample)}", DisplayName));
        }

        run.Transport = Classify(samples);
        var replies = samples.Where(s => s.Status == IPStatus.Success).ToArray();
        var timeouts = samples.Count(s => s.Status == IPStatus.TimedOut);
        var summary = $"回显应答 {replies.Length}/{sampleCount}，超时 {timeouts} 次";
        if (replies.Length > 0)
        {
            var min = replies.Min(s => s.RttMs);
            var max = replies.Max(s => s.RttMs);
            summary += min == max ? $"，往返 {min} ms" : $"，往返 {min}–{max} ms";
        }
        run.TransportDetail = summary + "。";
        run.AddObservation(Observation.Now(run.TransportDetail, DisplayName));
        run.Stages = [new StageTiming
        {
            Stage = $"ICMP 回显 {replies.Length}/{sampleCount}",
            Duration = timer.Elapsed,
            StartUtc = run.StartUtc,
            EndUtc = DateTimeOffset.UtcNow,
        }];

        Complete(run);
        return run;
    }

    /// <summary>路径探测（TTL 递增）。每跳多个样本；中间跳无回复记录"此跳未回复"。</summary>
    public async Task<ProbeRun> TraceRouteAsync(
        IPAddress target, int maxHops, int samplesPerHop, ProbeRequest request)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxHops);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maxHops, byte.MaxValue);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(samplesPerHop);
        var run = NewRun(request);
        run.ResolvedAddresses = [target.ToString()];
        RegisterSource(run, target, request, "路径探测");

        var sampled = new List<EchoSample>();
        var observedHops = 0;
        for (int ttl = 1; ttl <= maxHops; ttl++)
        {
            var samples = new List<EchoSample>();
            for (int s = 0; s < samplesPerHop; s++)
                samples.Add(await ReceiveSampleAsync(target, (byte)ttl, request).ConfigureAwait(false));
            sampled.AddRange(samples);
            observedHops = ttl;

            var replies = samples.Where(IsHopResponse).ToArray();
            var addresses = replies.Select(s => s.From).OfType<IPAddress>()
                .Where(address => !address.Equals(IPAddress.Any) && !address.Equals(IPAddress.IPv6Any))
                .Distinct().ToArray();
            var details = new List<string>();
            if (replies.Length > 0)
                details.Add($"{(addresses.Length > 0 ? string.Join("、", addresses.Select(a => a.ToString())) : "回复方地址未报告")}，回复 {replies.Length}/{samplesPerHop}");
            var timeouts = samples.Count(s => s.Status == IPStatus.TimedOut);
            if (timeouts > 0)
                details.Add($"超时 {timeouts}/{samplesPerHop}" + (timeouts == samplesPerHop ? "（此跳未应答）" : ""));
            details.AddRange(samples.Where(s => !IsHopResponse(s) && s.Status != IPStatus.TimedOut)
                .Select(Describe).Distinct());

            run.AddObservation(Observation.Now($"跳 {ttl}：{string.Join("；", details)}", "路径追踪",
                attributes: new Dictionary<string, string>
                {
                    ["ttl"] = ttl.ToString(),
                    ["address"] = addresses.FirstOrDefault()?.ToString() ?? "",
                    ["replies"] = replies.Length.ToString(),
                    ["samples"] = samplesPerHop.ToString(),
                }));

            if (samples.Any(s => s.Status == IPStatus.Success) || samples.All(IsUnreachable) || samples.All(IsLocalError))
                break;
        }

        run.Transport = Classify(sampled);
        run.TransportDetail = run.Transport switch
        {
            TransportOutcome.Success => $"第 {observedHops} 跳收到目标的回显应答。",
            TransportOutcome.Unreachable => $"探测到第 {observedHops} 跳期间出现不可达反馈，未收到目标回显应答。",
            TransportOutcome.LocalError => "本机未能完成路径探测。请查看各跳的错误。",
            _ => $"已探测 {observedHops} 跳，未收到目标回显应答。",
        };
        run.AddObservation(Observation.Now(run.TransportDetail, "路径追踪"));
        Complete(run);
        return run;
    }

    private static void Complete(ProbeRun run)
    {
        if (run.Transport == TransportOutcome.LocalError)
        {
            run.SourceAddress = null;
            FinishRun(run, ProbeState.Failed);
        }
        else
            FinishRun(run);
    }

    private async Task<EchoSample> ReceiveSampleAsync(IPAddress target, byte ttl, ProbeRequest request)
    {
        request.CancellationToken.ThrowIfCancellationRequested();
        try
        {
            var sample = await _send(target, ttl, request).ConfigureAwait(false);
            request.CancellationToken.ThrowIfCancellationRequested();
            return sample;
        }
        catch (Exception ex) when (ex is PingException or Win32Exception)
        {
            return new EchoSample(IPStatus.Unknown, LocalError: ex.GetBaseException().Message);
        }
    }

    private static bool IsHopResponse(EchoSample sample) =>
        sample.Status is IPStatus.Success or IPStatus.TtlExpired or IPStatus.TimeExceeded;

    private static bool IsUnreachable(EchoSample sample) => sample.Status is IPStatus.BadRoute
        or IPStatus.DestinationUnreachable or IPStatus.DestinationNetworkUnreachable or IPStatus.DestinationHostUnreachable
        or IPStatus.DestinationProtocolUnreachable or IPStatus.DestinationPortUnreachable or IPStatus.DestinationScopeMismatch;

    private static bool IsLocalError(EchoSample sample) => sample.LocalError is not null ||
        sample.Status is IPStatus.NoResources or IPStatus.BadOption or IPStatus.HardwareError or IPStatus.BadDestination;

    private static TransportOutcome Classify(IReadOnlyList<EchoSample> samples)
    {
        if (samples.Any(s => s.Status == IPStatus.Success)) return TransportOutcome.Success;
        if (samples.Any(IsUnreachable)) return TransportOutcome.Unreachable;
        if (samples.All(IsLocalError)) return TransportOutcome.LocalError;
        return samples.All(s => s.Status == IPStatus.TimedOut) ? TransportOutcome.Timeout : TransportOutcome.Inconclusive;
    }

    private static string Describe(EchoSample sample)
    {
        var text = sample.Status switch
        {
            IPStatus.Success => $"收到回显应答，往返 {sample.RttMs} ms",
            IPStatus.TimedOut => "在时限内未收到回显应答",
            IPStatus.DestinationNetworkUnreachable => "收到目标网络不可达反馈",
            IPStatus.DestinationHostUnreachable => "收到目标主机不可达反馈",
            IPStatus.BadRoute => "系统报告没有到目标的有效路由",
            IPStatus.TtlExpired or IPStatus.TimeExceeded => "收到跳数限制耗尽的反馈",
            IPStatus.PacketTooBig => "收到数据包超过路径 MTU 的反馈",
            _ when IsUnreachable(sample) => $"收到目标不可达反馈（状态码 {(int)sample.Status}）",
            _ when IsLocalError(sample) => $"本机无法完成 ICMP 探测（{sample.LocalError ?? $"状态码 {(int)sample.Status}"}）",
            _ => $"未获得可用于判定的 ICMP 应答（状态码 {(int)sample.Status}）",
        };
        return text + (sample.From is { } from && !from.Equals(IPAddress.Any) && !from.Equals(IPAddress.IPv6Any) ? $"，来源 {from}。" : "。");
    }
}
