using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;
using NetDeck.Domain;

namespace NetDeck.Probes;

/// <summary>HTTP 探针选项。</summary>
public sealed record HttpProbeOptions
{
    /// <summary>使用 GET 而非 HEAD（设计文档：HEAD/GET 可选）。</summary>
    public bool UseGet { get; init; } = true;

    public bool FollowRedirects { get; init; } = true;

    public int MaxRedirects { get; init; } = 10;

    /// <summary>
    /// 使用系统代理。默认 false：内网诊断默认直连路径；
    /// 需要诊断"经代理路径"时显式开启（代理地址会作为观察记录）。
    /// </summary>
    public bool UseSystemProxy { get; init; }

    /// <summary>用户认为可接受的 HTTP 状态码集合（默认 2xx）。</summary>
    public IReadOnlySet<int> AcceptableStatusCodes { get; init; } =
        new HashSet<int>(Enumerable.Range(200, 100));

    /// <summary>忽略 TLS 证书错误。必须显式开启并记录（不悄悄忽略）。</summary>
    public bool DangerAcceptInvalidTls { get; init; }
}

/// <summary>
/// HTTP/HTTPS 探针（设计文档 4.4）：分阶段耗时（DNS/TCP/TLS+响应头）、重定向链、
/// 代理状态、用户定义可接受状态码。401/403 表示 HTTP 服务有应答，不代表业务可用。
/// </summary>
public sealed class HttpProbe : ProbeBase
{
    private readonly INameResolver _resolver;

    public HttpProbe(INameResolver? resolver = null)
    {
        _resolver = resolver ?? SystemNameResolver.Instance;
    }

    public override ProbeType Type => ProbeType.Http;

    public override string DisplayName => "HTTP/HTTPS";

    public async Task<ProbeRun> ExecuteAsync(
        Uri uri, ProbeRequest request, HttpProbeOptions? options = null)
    {
        var opt = options ?? new HttpProbeOptions();
        var run = NewRun(request);
        var ct = request.CancellationToken;
        var stages = new List<StageTiming>();

        run.AddObservation(Observation.Now(
            $"发起 {uri.Scheme.ToUpperInvariant()} 请求：{uri}（{(opt.UseGet ? "GET" : "HEAD")}）",
            DisplayName));

        var proxy = opt.UseSystemProxy ? HttpClient.DefaultProxy : null;
        var addresses = new Dictionary<string, IPAddress>(StringComparer.OrdinalIgnoreCase);
        var current = uri;
        var redirectLimit = opt.FollowRedirects ? Math.Max(0, opt.MaxRedirects) : 0;
        var hasHttpResponse = false;

        for (int hop = 0; ; hop++)
        {
            ct.ThrowIfCancellationRequested();
            var proxyUri = proxy?.IsBypassed(current) == false ? proxy.GetProxy(current) : null;
            var viaProxy = proxyUri is not null && !proxyUri.Equals(current);
            run.AddObservation(Observation.Now(
                viaProxy ? $"本次请求经代理 {proxyUri}。" : $"直连 {current.Authority}。", DisplayName,
                attributes: new Dictionary<string, string> { ["proxy"] = viaProxy ? proxyUri!.ToString() : "" }));

            var host = current.IdnHost.Trim('[', ']');
            IPAddress? destination = null;
            if (!viaProxy)
            {
                if (IPAddress.TryParse(host, out var literal))
                    destination = literal;
                else if (addresses.TryGetValue(host, out var cached))
                    destination = cached;
                else
                {
                    var dnsTimer = System.Diagnostics.Stopwatch.StartNew();
                    try
                    {
                        var resolved = hop == 0 && request.ResolvedTarget is { } known
                            ? [known] : await _resolver.ResolveAsync(host, ct).ConfigureAwait(false);
                        var duration = (hop == 0 ? request.ResolutionElapsed : null) ?? dnsTimer.Elapsed;
                        stages.Add(new StageTiming { Stage = "DNS 解析", Duration = duration });
                        destination = resolved.FirstOrDefault(ip => request.SourceAddress is null
                            || request.SourceAddress.AddressFamily == ip.AddressFamily);
                        if (destination is null)
                        {
                            SetFailure(TransportOutcome.LocalError, "HTTP_SOURCE_FAMILY",
                                $"DNS 已返回 {host} 的地址，但所选源地址与这些地址的 IPv4/IPv6 类型均不匹配。请选择匹配的源网卡。");
                            break;
                        }
                        addresses[host] = destination;
                        run.AddObservation(Observation.Now($"解析 {host} → {destination}（用时 {(int)duration.TotalMilliseconds} ms）。",
                            DisplayName));
                    }
                    catch (ProbeNameResolutionException ex)
                    {
                        SetFailure(TransportOutcome.NameResolutionFailed, "DNS_FAIL", ex.Message);
                        break;
                    }
                }

                if (request.SourceAddress is { } source && source.AddressFamily != destination.AddressFamily)
                {
                    SetFailure(TransportOutcome.LocalError, "HTTP_SOURCE_FAMILY",
                        $"目标 {destination} 与源地址 {source} 的 IPv4/IPv6 类型不匹配。请选择匹配的源网卡。");
                    break;
                }
                run.ResolvedAddresses = run.ResolvedAddresses.Append(destination.ToString())
                    .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            }

            var connected = false;
            using var handler = BuildHandler(opt, proxy, viaProxy ? null : destination, request.SourceAddress, (local, remote) =>
            {
                connected = true;
                run.SourceAddress = local.Address.ToString();
                run.AddObservation(Observation.Now($"TCP 连接成功：{local} → {remote}。", DisplayName));
            }, () => run.AddObservation(Observation.Now(
                "TLS 证书验证未通过。根据所选设置继续请求。", DisplayName)));
            using var client = new HttpClient(handler) { Timeout = request.Parameters.Timeout };
            using var message = new HttpRequestMessage(opt.UseGet ? HttpMethod.Get : HttpMethod.Head, current);
            message.Headers.UserAgent.ParseAdd(NetDeckInfo.UserAgent);

            var timer = System.Diagnostics.Stopwatch.StartNew();
            HttpResponseMessage response;
            try
            {
                response = await client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, ct)
                    .ConfigureAwait(false);
            }
            catch (HttpRequestException ex)
            {
                var secureError = ex.HttpRequestError == HttpRequestError.SecureConnectionError;
                var socketError = (ex.GetBaseException() as SocketException)?.SocketErrorCode;
                var outcome = connected || secureError ? TransportOutcome.Success
                    : socketError is { } code ? ClassifySocketError(code)
                    : ex.HttpRequestError == HttpRequestError.NameResolutionError ? TransportOutcome.NameResolutionFailed
                    : TransportOutcome.Inconclusive;
                var detail = secureError ? $"{current.Authority} 的 TLS 握手失败。请查看握手错误及请求地址。"
                    : outcome == TransportOutcome.Refused ? $"{current.Authority} 的 TCP 连接被拒绝。"
                    : outcome == TransportOutcome.NameResolutionFailed ? $"无法解析 {current.Host}。"
                    : connected ? $"TCP 已连接，但未能读取 {current.Authority} 的有效 HTTP 响应。"
                    : $"无法连接到 {current.Authority}。请查看连接记录。";
                SetFailure(outcome, secureError ? "HTTP_TLS_HANDSHAKE" : socketError?.ToString() ?? ex.HttpRequestError.ToString(), detail,
                    connected || secureError ? ProtocolOutcome.ProtocolError : null);
                run.AddObservation(Observation.Now(ex.GetBaseException().Message, DisplayName));
                break;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                SetFailure(connected ? TransportOutcome.Success : TransportOutcome.Timeout, "HTTP_TIMEOUT",
                    connected
                        ? $"TCP 已连接，但 {current.Authority} 未在 {request.Parameters.Timeout.TotalSeconds:g} 秒内返回 HTTP 响应头。"
                        : $"连接 {current.Authority} 在 {request.Parameters.Timeout.TotalSeconds:g} 秒内未完成。",
                    connected || hasHttpResponse ? ProtocolOutcome.NoResponse : null);
                break;
            }

            using (response)
            {
                hasHttpResponse = true;
                run.Transport = TransportOutcome.Success;
                stages.Add(new StageTiming
                {
                    Stage = hop == 0 ? "HTTP 响应头" : $"重定向请求 {hop}",
                    Duration = timer.Elapsed,
                });
                var status = (int)response.StatusCode;
                var server = response.Headers.Server.ToString();
                var contentType = response.Content.Headers.ContentType?.ToString();
                run.AddObservation(Observation.Now(
                    $"{current} 返回 HTTP {status}（用时 {(int)timer.Elapsed.TotalMilliseconds} ms）。" +
                    (server.Length > 0 ? $" 服务器标识：{server}。" : "") +
                    (contentType is not null ? $" 内容类型：{contentType}。" : ""), DisplayName,
                    attributes: new Dictionary<string, string>
                    {
                        ["status"] = status.ToString(),
                        ["reason"] = response.StatusCode.ToString(),
                    }));

                if (opt.AcceptableStatusCodes.Contains(status))
                {
                    run.Protocol = ProtocolOutcome.Success;
                    run.ProtocolDetail = $"HTTP {status} 符合本次检查的预期状态。";
                    break;
                }

                run.Protocol = ProtocolOutcome.ServiceError;
                run.ProtocolDetail = $"已收到 HTTP {status} 响应，该状态码不在本次检查的预期范围。";
                if (status is not (301 or 302 or 303 or 307 or 308) || !opt.FollowRedirects)
                    break;

                var location = response.Headers.Location;
                if (location is null)
                {
                    run.ProtocolDetail = $"已收到 HTTP {status}，但应答没有提供重定向地址。";
                    break;
                }

                if (!Uri.TryCreate(current, location, out var next) || next.Scheme is not ("http" or "https"))
                {
                    run.ProtocolDetail = $"已收到 HTTP {status}，但重定向地址不是有效的 HTTP 或 HTTPS 网址。";
                    break;
                }

                run.AddObservation(Observation.Now($"HTTP {status} 重定向：{current} → {next}", DisplayName));
                if (hop >= redirectLimit)
                {
                    run.ProtocolDetail = $"已达到 {redirectLimit} 次重定向上限，最终页面未确认。";
                    break;
                }
                current = next;
            }
        }

        run.Stages = stages;
        if (run.ProtocolDetail is not null || run.TransportDetail is not null)
            run.AddObservation(Observation.Now((run.ProtocolDetail ?? run.TransportDetail)!, DisplayName));
        FinishRun(run);
        return run;

        void SetFailure(TransportOutcome outcome, string code, string detail, ProtocolOutcome? protocol = null)
        {
            run.ErrorCode = code;
            run.Transport = hasHttpResponse ? TransportOutcome.Success : outcome;
            if (hasHttpResponse || protocol is not null)
            {
                run.Protocol = protocol ?? ProtocolOutcome.ServiceError;
                run.ProtocolDetail = hasHttpResponse ? $"初始服务器已返回 HTTP 响应，后续重定向未完成。{detail}" : detail;
            }
            else
            {
                run.TransportDetail = detail;
            }
        }
    }

    private static SocketsHttpHandler BuildHandler(
        HttpProbeOptions opt, IWebProxy? proxy, IPAddress? destination, IPAddress? source,
        Action<IPEndPoint, IPEndPoint> onConnected, Action onInvalidCertAccepted)
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = proxy is not null,
            Proxy = proxy,
        };

        handler.ConnectCallback = async (ctx, ct) =>
        {
            EndPoint endpoint = destination is not null
                ? new IPEndPoint(destination, ctx.DnsEndPoint.Port)
                : new DnsEndPoint(ctx.DnsEndPoint.Host, ctx.DnsEndPoint.Port, source?.AddressFamily ?? AddressFamily.Unspecified);
            var socket = endpoint.AddressFamily == AddressFamily.Unspecified
                ? new Socket(SocketType.Stream, ProtocolType.Tcp)
                : new Socket(endpoint.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
            try
            {
                socket.NoDelay = true;
                if (source is not null)
                    socket.Bind(new IPEndPoint(source, 0));
                await socket.ConnectAsync(endpoint, ct).ConfigureAwait(false);
                onConnected((IPEndPoint)socket.LocalEndPoint!, (IPEndPoint)socket.RemoteEndPoint!);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        };

        if (opt.DangerAcceptInvalidTls)
        {
            handler.SslOptions = new SslClientAuthenticationOptions
            {
                RemoteCertificateValidationCallback = (_, _, _, errors) =>
                {
                    if (errors != SslPolicyErrors.None)
                        onInvalidCertAccepted();
                    return true;
                },
            };
        }

        return handler;
    }
}
