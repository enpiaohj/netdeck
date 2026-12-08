using System.Net;
using System.Net.Sockets;
using NetDeck.Domain;
using NetDeck.Probes.DnsProtocol;

namespace NetDeck.Probes;

/// <summary>
/// DNS 探针：向指定 DNS 服务器发送真实查询报文（UDP，截断时 TCP 重试）。
/// 设计文档 4.2：RCODE、答案、TTL、CNAME 链、权威位、截断标识分别呈现；
/// NXDOMAIN 属于"收到有效响应、业务查询失败"。
/// </summary>
public sealed class DnsProbe : ProbeBase
{
    public override ProbeType Type => ProbeType.Dns;

    public override string DisplayName => "DNS 解析";

    /// <summary>执行一次向指定服务器的查询。</summary>
    public async Task<ProbeRun> ExecuteAsync(
        IPAddress dnsServer,
        string queryName,
        DnsRecordType queryType,
        ProbeRequest request,
        bool useTcp = false,
        bool recursionDesired = true,
        CancellationToken ct = default) =>
        await ExecuteAsync(new IPEndPoint(dnsServer, 53), queryName, queryType, request, useTcp, recursionDesired, ct)
            .ConfigureAwait(false);

    internal async Task<ProbeRun> ExecuteAsync(IPEndPoint endpoint, string queryName, DnsRecordType queryType,
        ProbeRequest request, bool useTcp = false, bool recursionDesired = true, CancellationToken ct = default)
    {
        var dnsServer = endpoint.Address;
        var parameters = request.Parameters with
        {
            Extra = new Dictionary<string, string>(request.Parameters.Extra) { ["recordType"] = queryType.ToString() },
        };
        var run = NewRun(request with { Parameters = parameters });
        run.SourceAddress = request.SourceAddress?.ToString();

        var timeout = request.Parameters.Timeout;
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(ct, request.CancellationToken);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(caller.Token);
        deadline.CancelAfter(timeout);
        var started = false;
        var retryTcp = false;
        try
        {
            queryName = queryName.Trim();
            if (queryName.Length == 0) throw new DnsWireFormatException("请填写查询名称。");
            var (message, txId) = DnsWire.BuildQuery(queryName, queryType, recursionDesired);
            run.AddObservation(Observation.Now(
                $"查询 {dnsServer}：{queryName}（{queryType}，{(useTcp ? "TCP" : "UDP")}）", DisplayName,
                attributes: new Dictionary<string, string>
                {
                    ["dnsServer"] = dnsServer.ToString(), ["query"] = queryName, ["type"] = queryType.ToString(),
                }));
            var sw = System.Diagnostics.Stopwatch.StartNew();
            started = true;
            var response = useTcp
                ? await DnsTransport.QueryTcpAsync(endpoint, message, txId, timeout, request.SourceAddress, deadline.Token)
                    .ConfigureAwait(false)
                : await DnsTransport.QueryUdpAsync(endpoint, message, txId, timeout, request.SourceAddress, deadline.Token,
                    skipTruncatedRecords: true).ConfigureAwait(false);
            if (response.Truncated && !useTcp)
            {
                retryTcp = true;
                run.AddObservation(Observation.Now("收到 UDP 截断应答，尝试使用 TCP 取得完整应答。", DisplayName));
                response = await DnsTransport.QueryTcpAsync(endpoint, message, txId, timeout, request.SourceAddress, deadline.Token)
                    .ConfigureAwait(false);
            }
            var answers = DnsQueryClient.MatchingAnswers(response, queryName, queryType);
            sw.Stop();

            run.Stages = [new StageTiming
            {
                Stage = retryTcp ? "DNS UDP + TCP 查询" : useTcp ? "DNS TCP 查询" : "DNS UDP 查询",
                Duration = sw.Elapsed,
                StartUtc = run.StartUtc,
                EndUtc = DateTimeOffset.UtcNow,
            }];

            run.Transport = TransportOutcome.Success;
            run.AddObservation(Observation.Now(
                $"服务器返回 {DnsResponse.RcodeText(response.Rcode)}，匹配的 {queryType} 记录 {answers.Count} 条" +
                (response.Authoritative ? "，权威应答。" : "。"),
                DisplayName,
                attributes: new Dictionary<string, string> { ["rcode"] = DnsResponse.RcodeText(response.Rcode) }));

            // 协议层判定：收到合法响应 = DNS 服务可响应；业务结果按 RCODE 区分
            switch (response.Rcode)
            {
                case DnsRcode.NoError when answers.Count > 0:
                    run.Protocol = ProtocolOutcome.Success;
                    foreach (var rec in answers)
                        run.AddObservation(Observation.Now(
                            $"{rec.Type} 记录：{rec.Name} → {rec.ValuesJoined}（TTL {rec.Ttl}s）", DisplayName));
                    run.ResolvedAddresses = answers.Where(r => r.Type is DnsRecordType.A or DnsRecordType.AAAA)
                        .SelectMany(r => r.Values).Distinct().ToArray();
                    break;
                case DnsRcode.NoError:
                    run.Protocol = ProtocolOutcome.ServiceError;
                    run.ErrorCode = "DNS_NODATA";
                    run.ProtocolDetail = $"DNS 服务器已应答（NOERROR），但未返回匹配的 {queryType} 记录。";
                    run.AddObservation(Observation.Now(run.ProtocolDetail, DisplayName));
                    break;
                case DnsRcode.NameError:
                    // NXDOMAIN：服务可响应、该查询业务失败
                    run.Protocol = ProtocolOutcome.ServiceError;
                    run.ErrorCode = "DNS_NXDOMAIN";
                    run.ProtocolDetail = "DNS 服务器已应答并返回 NXDOMAIN（在其解析视图中名称不存在）。";
                    run.AddObservation(Observation.Now(run.ProtocolDetail, DisplayName));
                    break;
                case DnsRcode.ServerFailure:
                    run.Protocol = ProtocolOutcome.ServiceError;
                    run.ErrorCode = "DNS_SERVFAIL";
                    run.ProtocolDetail = "SERVFAIL（服务器内部失败）。DNS 服务已应答但未能完成解析。";
                    run.AddObservation(Observation.Now(run.ProtocolDetail, DisplayName));
                    break;
                case DnsRcode.Refused:
                    run.Protocol = ProtocolOutcome.ServiceError;
                    run.ErrorCode = "DNS_REFUSED";
                    run.ProtocolDetail = "REFUSED（服务器拒绝该查询）。";
                    run.AddObservation(Observation.Now(run.ProtocolDetail, DisplayName));
                    break;
                default:
                    run.Protocol = ProtocolOutcome.ProtocolError;
                    run.ProtocolDetail = $"异常响应码 {DnsResponse.RcodeText(response.Rcode)}。";
                    run.AddObservation(Observation.Now(run.ProtocolDetail, DisplayName));
                    break;
            }

            FinishRun(run);
            return run;
        }
        catch (DnsWireFormatException ex)
        {
            run.Transport = started ? TransportOutcome.Success : TransportOutcome.NotExecuted;
            run.Protocol = started ? ProtocolOutcome.ProtocolError : ProtocolOutcome.NotExecuted;
            run.ProtocolDetail = ex.Message;
            run.ErrorCode = started ? "DNS_WIRE_FORMAT" : "DNS_INVALID_QUERY";
            run.AddObservation(Observation.Now(started ? $"DNS 应答无效：{ex.Message}" : ex.Message, DisplayName));
            FinishRun(run);
            return run;
        }
        catch (SocketException ex)
        {
            run.Transport = retryTcp ? TransportOutcome.Success : ClassifySocketError(ex.SocketErrorCode);
            if (retryTcp)
            {
                run.Protocol = ProtocolOutcome.NoResponse;
                run.ProtocolDetail = "DNS 已返回 UDP 截断应答，但无法通过 TCP 取得完整应答。查询结果未确认。";
                run.AddObservation(Observation.Now(run.ProtocolDetail, DisplayName));
            }
            run.ErrorCode = ex.SocketErrorCode.ToString();
            run.AddObservation(Observation.Now($"套接字错误：{ex.SocketErrorCode}", DisplayName));
            FinishRun(run, run.Transport is TransportOutcome.Timeout ? ProbeState.Completed : ProbeState.Failed);
            return run;
        }
        catch (OperationCanceledException) when (!caller.IsCancellationRequested)
        {
            run.Transport = retryTcp ? TransportOutcome.Success : TransportOutcome.Timeout;
            run.Protocol = ProtocolOutcome.NoResponse;
            run.ErrorCode = "DNS_TIMEOUT";
            run.AddObservation(Observation.Now(
                retryTcp ? "已收到 UDP 截断应答，但 TCP 未在时限内返回完整应答。查询结果未确认。"
                    : $"{(useTcp ? "TCP" : "UDP")} 查询在 {timeout.TotalSeconds:0.##} 秒内未收到应答。", DisplayName));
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
        catch (Exception ex)
        {
            run.Transport = TransportOutcome.LocalError;
            run.ErrorCode = ex.GetType().Name;
            run.AddObservation(Observation.Now($"本地错误：{ex.Message}", DisplayName));
            FinishRun(run, ProbeState.Failed);
            return run;
        }
    }
}
