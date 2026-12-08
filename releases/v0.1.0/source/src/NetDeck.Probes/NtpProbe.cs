using System.Net;
using NetDeck.Domain;

namespace NetDeck.Probes;

/// <summary>
/// NTP 探针（设计文档 4.4）：合规客户端请求、校验模式/长度/来源合法性、计算往返与时间偏差。
/// 不将单次偏差视为权威校时审计。
/// </summary>
public sealed class NtpProbe : ProbeBase
{
    public override ProbeType Type => ProbeType.Ntp;

    public override string DisplayName => "NTP 时间同步";

    public Task<ProbeRun> ExecuteAsync(IPAddress target, ProbeRequest request) =>
        ExecuteAsync(new IPEndPoint(target, 123), request);

    internal async Task<ProbeRun> ExecuteAsync(IPEndPoint endpoint, ProbeRequest request)
    {
        var target = endpoint.Address;
        var run = NewRun(request);
        var timeout = request.Parameters.Timeout;
        var ct = request.CancellationToken;
        run.ResolvedAddresses = [target.ToString()];

        var request_ = NtpWire.BuildClientRequest();
        run.AddObservation(Observation.Now(
            $"向 {endpoint}/UDP 发送 NTP 客户端请求（{request_.Length} 字节）", DisplayName));

        using var udp = new System.Net.Sockets.UdpClient(target.AddressFamily);
        if (request.SourceAddress is { } src)
            udp.Client.Bind(new System.Net.IPEndPoint(src, 0));

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);

        var t0 = DateTimeOffset.UtcNow; // 发送时刻（用于偏差估算）
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var sent = false;
        var receivedRefusal = false;
        var receivedUnmatched = false;
        try
        {
            udp.Connect(endpoint);
            run.SourceAddress = (udp.Client.LocalEndPoint as IPEndPoint)?.Address.ToString();
            await udp.SendAsync(request_.AsMemory(), timeoutCts.Token).ConfigureAwait(false);
            sent = true;
            var sendSw = sw.Elapsed;

            while (true)
            {
                System.Net.Sockets.UdpReceiveResult result;
                try
                {
                    result = await udp.ReceiveAsync(timeoutCts.Token).ConfigureAwait(false);
                }
                catch (System.Net.Sockets.SocketException ex) when (
                    ex.SocketErrorCode is System.Net.Sockets.SocketError.ConnectionReset
                        && !receivedRefusal)
                {
                    receivedRefusal = true;
                    run.AddObservation(Observation.Now(
                        "收到 ICMP 不可达反馈（NTP 服务未监听或被明确拒绝）", DisplayName));
                    continue;
                }

                var recvUtc = DateTimeOffset.UtcNow;
                var info = NtpWire.TryParseServerResponse(result.Buffer);
                if (info is null)
                {
                    run.Transport = TransportOutcome.Success;
                    run.Protocol = ProtocolOutcome.ProtocolError;
                    run.ProtocolDetail =
                        $"收到 {result.Buffer.Length} 字节响应，但不是有效的 NTP 服务器应答（模式或长度不符）";
                    run.AddObservation(Observation.Now(run.ProtocolDetail, DisplayName));
                    FinishRun(run);
                    return run;
                }

                if (!result.Buffer.AsSpan(24, 8).SequenceEqual(request_.AsSpan(40, 8)))
                {
                    if (!receivedUnmatched)
                        run.AddObservation(Observation.Now("已忽略原始时间戳与本次请求不匹配的 NTP 应答。", DisplayName));
                    receivedUnmatched = true;
                    continue;
                }

                sw.Stop();
                run.Transport = TransportOutcome.Success;
                run.Stages =
                [
                    new StageTiming { Stage = "NTP 请求", Duration = sendSw, StartUtc = run.StartUtc },
                    new StageTiming { Stage = "等待响应", Duration = sw.Elapsed },
                ];
                if (info.Stratum is 0 or >= 16 || (result.Buffer[0] >> 6) == 3)
                {
                    run.Protocol = ProtocolOutcome.ServiceError;
                    run.ProtocolDetail = info.Stratum == 0 ? "对端拒绝提供时间样本。" : "对端时间未同步。";
                    run.AddObservation(Observation.Now(run.ProtocolDetail, DisplayName));
                    FinishRun(run);
                    return run;
                }

                // 估算偏差 = 服务器时间 −（t0 + 往返/2），单次采样仅供参考
                var offset = info.ServerTimeUtc - (t0 + (recvUtc - t0) / 2);
                run.Protocol = ProtocolOutcome.Success;
                run.AddObservation(Observation.Now(
                    $"收到有效的 NTP 服务器应答：版本 {info.Version}，层级（Stratum）{info.Stratum}，" +
                    $"往返 {(int)sw.Elapsed.TotalMilliseconds} ms", DisplayName,
                    attributes: new Dictionary<string, string>
                    {
                        ["stratum"] = info.Stratum.ToString(),
                        ["rttMs"] = ((int)sw.Elapsed.TotalMilliseconds).ToString(),
                    }));
                run.AddObservation(Observation.Now(
                    $"服务器时间 {info.ServerTimeUtc:yyyy-MM-dd HH:mm:ss.fff} UTC，" +
                    $"估算偏差 {offset.TotalMilliseconds:+0;-0} ms（单次采样，非权威校时审计）",
                    DisplayName));

                FinishRun(run);
                return run;
            }
        }
        catch (System.Net.Sockets.SocketException ex)
        {
            run.Transport = ClassifySocketError(ex.SocketErrorCode);
            run.ErrorCode = ex.SocketErrorCode.ToString();
            run.AddObservation(Observation.Now($"套接字错误：{ex.SocketErrorCode}", DisplayName));
            FinishRun(run);
            return run;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            run.Transport = receivedRefusal ? TransportOutcome.Refused
                : receivedUnmatched ? TransportOutcome.Success : TransportOutcome.Timeout;
            if (sent && !receivedRefusal) run.Protocol = ProtocolOutcome.NoResponse;
            run.ErrorCode = receivedRefusal ? "ConnectionReset" : "NTP_NO_RESPONSE";
            run.TransportDetail = receivedRefusal ? "收到 ICMP 端口不可达反馈。"
                : receivedUnmatched ? "收到目标端点的 NTP 应答，但在时限内未收到与本次请求匹配的应答。"
                : sent ? $"已发送 NTP 请求，{timeout.TotalSeconds:g} 秒内未收到应答。" : "发送 NTP 请求超时。";
            run.AddObservation(Observation.Now(run.TransportDetail, DisplayName));
            FinishRun(run);
            return run;
        }
        catch (OperationCanceledException)
        {
            run.State = ProbeState.Canceled;
            run.EndUtc = DateTimeOffset.UtcNow;
            run.AddObservation(Observation.Now("已取消。", DisplayName));
            return run;
        }
    }
}
