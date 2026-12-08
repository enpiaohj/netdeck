using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace NetDeck.Listener;

public readonly record struct ListenerPort(ProtocolType Protocol, int Number);

public enum ListenerState { Listening, Occupied, Failed, Stopped }

public enum ArrivalOutcome { Accepted, PeerDenied, Recorded, Replied, ReplyFailed }

public sealed record ListenerStatus(ListenerPort Port, ListenerState State, SocketError? Error = null);

public sealed record ListenerArrival(DateTimeOffset Time, IPAddress Peer, ListenerPort Port, ArrivalOutcome Outcome);

/// <summary>一次限时监听。每个端口独立绑定，事件仅保留近期记录，且不保留报文内容。</summary>
public sealed class PortListenerSession
{
    public const int ArrivalLimit = 500;
    public const int PortLimit = 200;

    private sealed class Endpoint(ListenerPort port)
    {
        public Socket? Socket;
        public volatile ListenerStatus Status = new(port, ListenerState.Stopped);
    }

    private readonly Endpoint[] _endpoints;
    private readonly HashSet<IPAddress> _peers;
    private readonly CancellationTokenSource _stop = new();
    private readonly Lock _lifetime = new();
    private bool _finished;
    private bool _manuallyStopped;
    private readonly Lock _arrivalsGate = new();
    private readonly Queue<ListenerArrival> _arrivals = new();
    private long _arrivalCount;
    private readonly TimeSpan _duration;
    private readonly long _started;

    public IPAddress Address { get; }
    public Task Completion { get; }
    public bool Expired { get; private set; }
    public TimeSpan Remaining => TimeSpan.FromTicks(Math.Max(0, (_duration - Stopwatch.GetElapsedTime(_started)).Ticks));
    public IReadOnlyList<ListenerStatus> GetStatuses() => [.. _endpoints.Select(e => e.Status)];

    public (long Count, IReadOnlyList<ListenerArrival> Recent) GetArrivals()
    {
        lock (_arrivalsGate) return (_arrivalCount, [.. _arrivals.Reverse()]);
    }

    public void ClearArrivals()
    {
        lock (_arrivalsGate)
        {
            _arrivals.Clear();
            _arrivalCount = 0;
        }
    }

    public PortListenerSession(IPAddress address, IEnumerable<ListenerPort> ports,
        IEnumerable<IPAddress> peers, TimeSpan duration)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(duration, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(duration, TimeSpan.FromHours(24));
        if (address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any)
            || address.Equals(IPAddress.Broadcast) || address.IsIPv6Multicast || address.IsIPv4MappedToIPv6
            || (address.AddressFamily == AddressFamily.InterNetwork && address.GetAddressBytes()[0] is >= 224 and <= 239))
            throw new ArgumentException("监听地址必须为单个本机单播地址。", nameof(address));

        Address = address;
        _peers = peers.ToHashSet();
        var entries = ports.Distinct().Take(PortLimit + 1).ToArray();
        if (entries.Length is 0 or > PortLimit || entries.Any(p => p.Number is < 1 or > 65535
            || p.Protocol is not (ProtocolType.Tcp or ProtocolType.Udp)))
            throw new ArgumentException("监听端口的数量、协议或范围无效。", nameof(ports));

        _endpoints = [.. entries.Select(Bind)];
        _duration = duration;
        _started = Stopwatch.GetTimestamp();
        _stop.CancelAfter(duration);
        Completion = RunAsync();
    }

    public void Stop()
    {
        lock (_lifetime)
        {
            if (_finished) return;
            if (!_stop.IsCancellationRequested) _manuallyStopped = true;
            _stop.Cancel();
            foreach (var endpoint in _endpoints) endpoint.Socket?.Dispose();
        }
    }

    private Endpoint Bind(ListenerPort port)
    {
        var endpoint = new Endpoint(port);
        Socket? socket = null;
        try
        {
            var tcp = port.Protocol == ProtocolType.Tcp;
            socket = new Socket(Address.AddressFamily, tcp ? SocketType.Stream : SocketType.Dgram, port.Protocol)
            {
                ExclusiveAddressUse = true,
            };
            socket.Bind(new IPEndPoint(Address, port.Number));
            if (tcp) socket.Listen(64);
            endpoint.Socket = socket;
            endpoint.Status = new(port, ListenerState.Listening);
        }
        catch (SocketException ex)
        {
            socket?.Dispose();
            endpoint.Status = new(port, ex.SocketErrorCode == SocketError.AddressAlreadyInUse
                ? ListenerState.Occupied : ListenerState.Failed, ex.SocketErrorCode);
        }
        return endpoint;
    }

    private async Task RunAsync()
    {
        try
        {
            var token = _stop.Token;
            await Task.WhenAll(_endpoints.Where(e => e.Socket is not null)
                .Select(e => Task.Run(() => ReceiveAsync(e, token)))).ConfigureAwait(false);
        }
        finally
        {
            lock (_lifetime)
            {
                Expired = _stop.IsCancellationRequested && !_manuallyStopped;
                _finished = true;
                _stop.Dispose();
            }
        }
    }

    private async Task ReceiveAsync(Endpoint endpoint, CancellationToken token)
    {
        using var socket = endpoint.Socket!;
        var port = endpoint.Status.Port;
        try
        {
            if (port.Protocol == ProtocolType.Tcp)
            {
                while (!token.IsCancellationRequested)
                {
                    using var client = await socket.AcceptAsync(token).ConfigureAwait(false);
                    if (client.RemoteEndPoint is IPEndPoint remote)
                        Record(remote.Address, port, Allows(remote.Address) ? ArrivalOutcome.Accepted : ArrivalOutcome.PeerDenied);
                }
            }
            else
            {
                await ReceiveUdpAsync(socket, port, token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (ObjectDisposedException) when (token.IsCancellationRequested) { }
        catch (SocketException) when (token.IsCancellationRequested) { }
        catch (SocketException ex)
        {
            endpoint.Status = new(port, ListenerState.Failed, ex.SocketErrorCode);
        }
        finally
        {
            if (endpoint.Status.State == ListenerState.Listening)
                endpoint.Status = new(port, ListenerState.Stopped);
        }
    }

    private async Task ReceiveUdpAsync(Socket socket, ListenerPort port, CancellationToken token)
    {
        var buffer = new byte[65535];
        EndPoint any = new IPEndPoint(Address.AddressFamily == AddressFamily.InterNetwork ? IPAddress.Any : IPAddress.IPv6Any, 0);
        long? lastReply = null;
        while (!token.IsCancellationRequested)
        {
            SocketReceiveFromResult received;
            try
            {
                received = await socket.ReceiveFromAsync(buffer.AsMemory(), SocketFlags.None, any, token).ConfigureAwait(false);
            }
            catch (SocketException ex) when (ex.SocketErrorCode is SocketError.ConnectionReset or SocketError.ConnectionRefused)
            {
                // Windows 可能把上一条应答的 ICMP 不可达交给接收方。继续接收下一条报文。
                continue;
            }

            var remote = (IPEndPoint)received.RemoteEndPoint;
            var outcome = Allows(remote.Address) ? ArrivalOutcome.Recorded : ArrivalOutcome.PeerDenied;
            if (outcome == ArrivalOutcome.Recorded && remote.Port != 0
                && (lastReply is null || Stopwatch.GetElapsedTime(lastReply.Value) >= TimeSpan.FromMilliseconds(100))
                && DiagnosticUdpReply.Create(port.Number, buffer.AsMemory(0, received.ReceivedBytes)) is { } reply)
            {
                lastReply = Stopwatch.GetTimestamp();
                try
                {
                    await socket.SendToAsync(reply.AsMemory(), SocketFlags.None, remote, token).ConfigureAwait(false);
                    outcome = ArrivalOutcome.Replied;
                }
                catch (SocketException) when (!token.IsCancellationRequested)
                {
                    outcome = ArrivalOutcome.ReplyFailed;
                }
            }
            Record(remote.Address, port, outcome);
        }
    }

    private bool Allows(IPAddress peer) => _peers.Count == 0 || _peers.Contains(peer);

    private void Record(IPAddress peer, ListenerPort port, ArrivalOutcome outcome)
    {
        lock (_arrivalsGate)
        {
            if (_arrivals.Count == ArrivalLimit) _arrivals.Dequeue();
            _arrivals.Enqueue(new ListenerArrival(DateTimeOffset.Now, peer, port, outcome));
            _arrivalCount++;
        }
    }
}
