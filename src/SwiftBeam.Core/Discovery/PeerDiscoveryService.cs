using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using SwiftBeam.Core.Protocol;

namespace SwiftBeam.Core.Discovery;

internal sealed record DiscoveryBeacon(
    string Magic,
    string Kind,
    string ServerId,
    string DeviceName,
    string OsPlatform,
    int TransferPort,
    bool RequiresPin,
    bool AllowUnencrypted);

public sealed class PeerDiscoveryService : IAsyncDisposable
{
    private const string BeaconMagic = "SWB1";
    private static readonly IPAddress IPv6MulticastGroup = IPAddress.Parse("ff02::53:4201");

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    private readonly object _peersLock = new();
    private readonly Dictionary<string, PeerInfo> _peers = new(StringComparer.OrdinalIgnoreCase);

    private readonly string _localServerId;
    private readonly Func<(string DeviceName, int TransferPort, bool RequiresPin, bool AllowUnencrypted, bool IsServerRunning)> _stateProvider;
    private readonly int _discoveryPort;

    private Socket? _ipv4Listener;
    private Socket? _ipv6Listener;
    private CancellationTokenSource? _cts;
    private readonly List<Task> _tasks = [];
    private TailscaleStatusSnapshot _latestTailscaleStatus = TailscaleStatusSnapshot.NotInstalled;

    public TailscaleStatusSnapshot LatestTailscaleStatus => _latestTailscaleStatus;
    public event Action<IReadOnlyList<PeerInfo>>? PeersChanged;
    public event Action<TailscaleStatusSnapshot>? TailscaleStatusChanged;
    public event Action<string>? Log;

    public PeerDiscoveryService(
        string localServerId,
        int discoveryPort,
        Func<(string DeviceName, int TransferPort, bool RequiresPin, bool AllowUnencrypted, bool IsServerRunning)> stateProvider)
    {
        _localServerId = localServerId;
        _discoveryPort = discoveryPort;
        _stateProvider = stateProvider;
    }

    public IReadOnlyList<PeerInfo> GetPeersSnapshot()
    {
        lock (_peersLock)
        {
            return _peers.Values
                .Where(p => p.BestEndpoint is not null)
                .OrderBy(p => (int)(p.BestEndpoint?.LinkKind ?? LinkKind.Other))
                .ThenBy(p => p.DeviceName, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
    }

    public void Start()
    {
        if (_cts is not null) return;
        _cts = new CancellationTokenSource();

        StartIPv4Listener(_cts.Token);
        StartIPv6MulticastListener(_cts.Token);

        _tasks.Add(Task.Run(() => BroadcastLoopAsync(_cts.Token)));
        _tasks.Add(Task.Run(() => TailscalePollLoopAsync(_cts.Token)));
        _tasks.Add(Task.Run(() => PruneLoopAsync(_cts.Token)));
    }

    public async Task SendProbeNowAsync()
    {
        try
        {
            await BroadcastPacketAsync("PROBE", CancellationToken.None).ConfigureAwait(false);
        }
        catch { }

        try
        {
            await ProbeTailscalePeersOnceAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch { }
    }

    private void StartIPv4Listener(CancellationToken ct)
    {
        try
        {
            var sock = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            sock.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            sock.EnableBroadcast = true;
            sock.Bind(new IPEndPoint(IPAddress.Any, _discoveryPort));
            _ipv4Listener = sock;
            _tasks.Add(Task.Run(() => ReceiveLoopAsync(sock, ct)));
        }
        catch (Exception ex)
        {
            Log?.Invoke($"IPv4 discovery listener warning: {ex.Message}");
        }
    }

    private void StartIPv6MulticastListener(CancellationToken ct)
    {
        try
        {
            var sock = new Socket(AddressFamily.InterNetworkV6, SocketType.Dgram, ProtocolType.Udp);
            sock.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            sock.Bind(new IPEndPoint(IPAddress.IPv6Any, _discoveryPort));

            JoinMulticastOnActiveInterfaces(sock);

            _ipv6Listener = sock;
            _tasks.Add(Task.Run(() => ReceiveLoopAsync(sock, ct)));
        }
        catch (Exception ex)
        {
            Log?.Invoke($"IPv6 direct-cable discovery listener warning: {ex.Message}");
        }
    }

    private void JoinMulticastOnActiveInterfaces(Socket sock)
    {
        var interfaces = NetworkInfo.GetActiveAddresses()
            .Where(a => a.IPv6InterfaceIndex.HasValue)
            .Select(a => a.IPv6InterfaceIndex!.Value)
            .Distinct()
            .ToList();

        foreach (int idx in interfaces)
        {
            try
            {
                sock.SetSocketOption(
                    SocketOptionLevel.IPv6,
                    SocketOptionName.AddMembership,
                    new IPv6MulticastOption(IPv6MulticastGroup, idx));
            }
            catch
            {
                // Ignore if already joined or interface doesn't support multicast
            }
        }
    }

    private async Task ReceiveLoopAsync(Socket sock, CancellationToken ct)
    {
        byte[] buffer = new byte[4096];
        EndPoint anyRemote = sock.AddressFamily == AddressFamily.InterNetworkV6
            ? new IPEndPoint(IPAddress.IPv6Any, 0)
            : new IPEndPoint(IPAddress.Any, 0);

        while (!ct.IsCancellationRequested)
        {
            try
            {
                var result = await sock.ReceiveFromAsync(buffer, SocketFlags.None, anyRemote, ct).ConfigureAwait(false);
                if (result.ReceivedBytes <= 0 || result.RemoteEndPoint is not IPEndPoint remoteEp)
                    continue;

                string json = Encoding.UTF8.GetString(buffer, 0, result.ReceivedBytes);
                var beacon = JsonSerializer.Deserialize<DiscoveryBeacon>(json, JsonOptions);
                if (beacon is null || beacon.Magic != BeaconMagic)
                    continue;

                // Ignore our own beacons
                if (string.Equals(beacon.ServerId, _localServerId, StringComparison.OrdinalIgnoreCase))
                    continue;

                if (beacon.Kind == "PROBE")
                {
                    _ = SendUnicastPacketAsync("HELLO", remoteEp.Address, ct);
                    if (!NetworkInfo.IsTailscaleIPv4(remoteEp.Address))
                    {
                        _ = BroadcastPacketAsync("HELLO", ct);
                    }
                }

                if (beacon.TransferPort > 0)
                {
                    RegisterDiscoveredPeer(beacon, remoteEp.Address);
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch
            {
                // Ignore malformed UDP packets
            }
        }
    }

    private void RegisterDiscoveredPeer(DiscoveryBeacon beacon, IPAddress remoteIp)
    {
        if (remoteIp.IsIPv4MappedToIPv6)
            remoteIp = remoteIp.MapToIPv4();

        var localAddrs = NetworkInfo.GetActiveAddresses();
        var linkKind = NetworkInfo.ClassifyRemoteAddress(remoteIp, localAddrs);
        string host = remoteIp.ToString();

        bool changed = false;
        lock (_peersLock)
        {
            // Remove any TCP-fallback placeholder for this same Tailscale IP now that we have the real beacon
            string fallbackId = $"ts-{host}";
            if (!string.Equals(beacon.ServerId, fallbackId, StringComparison.OrdinalIgnoreCase) &&
                _peers.Remove(fallbackId))
            {
                changed = true;
            }

            if (!_peers.TryGetValue(beacon.ServerId, out var peer))
            {
                peer = new PeerInfo(
                    beacon.ServerId,
                    beacon.DeviceName,
                    beacon.OsPlatform,
                    beacon.TransferPort,
                    beacon.RequiresPin,
                    beacon.AllowUnencrypted);
                _peers[beacon.ServerId] = peer;
                changed = true;
            }
            else
            {
                if (peer.DeviceName != beacon.DeviceName ||
                    peer.Port != beacon.TransferPort ||
                    peer.RequiresPin != beacon.RequiresPin ||
                    peer.AllowUnencrypted != beacon.AllowUnencrypted)
                {
                    peer.DeviceName = beacon.DeviceName;
                    peer.Port = beacon.TransferPort;
                    peer.RequiresPin = beacon.RequiresPin;
                    peer.AllowUnencrypted = beacon.AllowUnencrypted;
                    changed = true;
                }
            }

            bool hadEndpoint = peer.OrderedEndpoints.Any(e => e.Host.Equals(host, StringComparison.OrdinalIgnoreCase));
            peer.UpsertEndpoint(host, beacon.TransferPort, linkKind);
            if (linkKind == LinkKind.Tailscale)
            {
                var tsMatch = _latestTailscaleStatus.OnlinePeers
                    .FirstOrDefault(p => p.IPv4Address.Equals(host, StringComparison.OrdinalIgnoreCase));
                if (tsMatch is not null && !string.Equals(peer.TailscaleRouteLabel, tsMatch.RouteLabel, StringComparison.Ordinal))
                {
                    peer.TailscaleRouteLabel = tsMatch.RouteLabel;
                    changed = true;
                }
            }
            if (!hadEndpoint) changed = true;
        }

        if (changed)
            PeersChanged?.Invoke(GetPeersSnapshot());
    }

    private async Task BroadcastLoopAsync(CancellationToken ct)
    {
        // Send an immediate probe + hello on startup
        await BroadcastPacketAsync("PROBE", ct).ConfigureAwait(false);

        int tick = 0;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(2500, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            // Periodically re-join IPv6 multicast on newly plugged-in Ethernet cables!
            tick++;
            if (tick % 4 == 0 && _ipv6Listener is not null)
            {
                JoinMulticastOnActiveInterfaces(_ipv6Listener);
            }

            await BroadcastPacketAsync("HELLO", ct).ConfigureAwait(false);
        }
    }

    private async Task BroadcastPacketAsync(string kind, CancellationToken ct)
    {
        var state = _stateProvider();
        var beacon = new DiscoveryBeacon(
            BeaconMagic,
            kind,
            _localServerId,
            state.DeviceName,
            GetOsLabel(),
            state.IsServerRunning ? state.TransferPort : 0,
            state.RequiresPin,
            state.AllowUnencrypted);

        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(beacon, JsonOptions);
        var activeAddresses = NetworkInfo.GetActiveAddresses();

        // 1. Send IPv4 broadcasts bound to EACH active non-Tailscale IPv4 interface
        foreach (var addr in activeAddresses.Where(a =>
                     a.Address.AddressFamily == AddressFamily.InterNetwork &&
                     a.LinkKind != LinkKind.Tailscale))
        {
            try
            {
                using var sender = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                sender.EnableBroadcast = true;
                sender.Bind(new IPEndPoint(addr.Address, 0));

                if (addr.BroadcastAddress is not null)
                {
                    await sender.SendToAsync(payload, SocketFlags.None, new IPEndPoint(addr.BroadcastAddress, _discoveryPort), ct).ConfigureAwait(false);
                }

                await sender.SendToAsync(payload, SocketFlags.None, new IPEndPoint(IPAddress.Broadcast, _discoveryPort), ct).ConfigureAwait(false);
            }
            catch
            {
                // Best-effort per interface
            }
        }

        // 2. Send IPv6 link-local multicast on EACH active IPv6 interface (zero-config direct cable discovery between Windows & Linux!)
        var ipv6Indices = activeAddresses
            .Where(a => a.IPv6InterfaceIndex.HasValue)
            .Select(a => a.IPv6InterfaceIndex!.Value)
            .Distinct()
            .ToList();

        foreach (int ifIndex in ipv6Indices)
        {
            try
            {
                using var sender6 = new Socket(AddressFamily.InterNetworkV6, SocketType.Dgram, ProtocolType.Udp);
                sender6.SetSocketOption(SocketOptionLevel.IPv6, SocketOptionName.MulticastInterface, ifIndex);
                sender6.SetSocketOption(SocketOptionLevel.IPv6, SocketOptionName.MulticastTimeToLive, 1);
                await sender6.SendToAsync(payload, SocketFlags.None, new IPEndPoint(IPv6MulticastGroup, _discoveryPort), ct).ConfigureAwait(false);
            }
            catch
            {
                // Best-effort per interface
            }
        }
    }

    private async Task SendUnicastPacketAsync(string kind, IPAddress targetIp, CancellationToken ct)
    {
        try
        {
            if (targetIp.IsIPv4MappedToIPv6)
                targetIp = targetIp.MapToIPv4();

            var state = _stateProvider();
            var beacon = new DiscoveryBeacon(
                BeaconMagic,
                kind,
                _localServerId,
                state.DeviceName,
                GetOsLabel(),
                state.IsServerRunning ? state.TransferPort : 0,
                state.RequiresPin,
                state.AllowUnencrypted);

            byte[] payload = JsonSerializer.SerializeToUtf8Bytes(beacon, JsonOptions);
            using var sender = new Socket(targetIp.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
            await sender.SendToAsync(payload, SocketFlags.None, new IPEndPoint(targetIp, _discoveryPort), ct).ConfigureAwait(false);
        }
        catch
        {
            // Best-effort unicast reply/probe
        }
    }

    private async Task TailscalePollLoopAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay(800, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        while (!ct.IsCancellationRequested)
        {
            try
            {
                await ProbeTailscalePeersOnceAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch
            {
                // Ignore transient Tailscale CLI/network/timeout errors
            }

            try
            {
                await Task.Delay(10_000, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private async Task ProbeTailscalePeersOnceAsync(CancellationToken ct)
    {
        var snapshot = await TailscaleDiscoveryService.GetStatusAsync(ct).ConfigureAwait(false);
        var prev = _latestTailscaleStatus;
        _latestTailscaleStatus = snapshot;

        if (prev.IsInstalled != snapshot.IsInstalled ||
            prev.IsRunning != snapshot.IsRunning ||
            prev.BackendState != snapshot.BackendState ||
            prev.SelfIp != snapshot.SelfIp ||
            prev.OnlinePeers.Count != snapshot.OnlinePeers.Count)
        {
            TailscaleStatusChanged?.Invoke(snapshot);
        }

        if (!snapshot.IsRunning || snapshot.OnlinePeers.Count == 0)
            return;

        // 1. Update route hints (Direct vs Relay) on any known peers & send fast unicast UDP PROBEs
        UpdateTailscaleRouteHints(snapshot.OnlinePeers);

        var udpTasks = new List<Task>(snapshot.OnlinePeers.Count);
        foreach (var tsPeer in snapshot.OnlinePeers)
        {
            if (IPAddress.TryParse(tsPeer.IPv4Address, out var ip))
            {
                udpTasks.Add(SendUnicastPacketAsync("PROBE", ip, ct));
            }
        }
        await Task.WhenAll(udpTasks).ConfigureAwait(false);

        // Give UDP HELLO replies a brief moment to arrive before TCP fallback check
        try { await Task.Delay(350, ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { return; }

        // 2. Lightweight TCP fallback on default transfer port (45890) so remote peers running older SwiftBeam (e.g. v1.6.2)
        //    or filtering UDP 45891 still appear automatically in the Connect dropdown!
        using var sem = new SemaphoreSlim(8);
        var tcpTasks = new List<Task>();

        foreach (var tsPeer in snapshot.OnlinePeers)
        {
            if (HasRealBeaconForHost(tsPeer.IPv4Address))
                continue;

            tcpTasks.Add(Task.Run(async () =>
            {
                await sem.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    int port = ProtocolConstants.DefaultTransferPort;
                    if (await IsTcpPortOpenAsync(tsPeer.IPv4Address, port, ct).ConfigureAwait(false))
                    {
                        RegisterTailscaleFallbackPeer(tsPeer, port);
                    }
                }
                finally
                {
                    sem.Release();
                }
            }, ct));
        }

        if (tcpTasks.Count > 0)
        {
            await Task.WhenAll(tcpTasks).ConfigureAwait(false);
        }
    }

    private bool HasRealBeaconForHost(string host)
    {
        string fallbackId = $"ts-{host}";
        lock (_peersLock)
        {
            return _peers.Values.Any(p =>
                !string.Equals(p.ServerId, fallbackId, StringComparison.OrdinalIgnoreCase) &&
                p.OrderedEndpoints.Any(e => e.Host.Equals(host, StringComparison.OrdinalIgnoreCase)));
        }
    }

    private void UpdateTailscaleRouteHints(IReadOnlyList<TailscalePeerRecord> tsPeers)
    {
        bool changed = false;
        lock (_peersLock)
        {
            foreach (var ts in tsPeers)
            {
                string route = ts.RouteLabel;
                foreach (var peer in _peers.Values)
                {
                    if (peer.OrderedEndpoints.Any(e => e.Host.Equals(ts.IPv4Address, StringComparison.OrdinalIgnoreCase)) &&
                        !string.Equals(peer.TailscaleRouteLabel, route, StringComparison.Ordinal))
                    {
                        peer.TailscaleRouteLabel = route;
                        changed = true;
                    }
                }
            }
        }

        if (changed)
            PeersChanged?.Invoke(GetPeersSnapshot());
    }

    private void RegisterTailscaleFallbackPeer(TailscalePeerRecord tsPeer, int port)
    {
        string fallbackId = $"ts-{tsPeer.IPv4Address}";
        bool changed = false;

        lock (_peersLock)
        {
            // If a real UDP beacon arrived in the meantime, skip the fallback
            if (_peers.Values.Any(p =>
                    !string.Equals(p.ServerId, fallbackId, StringComparison.OrdinalIgnoreCase) &&
                    p.OrderedEndpoints.Any(e => e.Host.Equals(tsPeer.IPv4Address, StringComparison.OrdinalIgnoreCase))))
            {
                return;
            }

            if (!_peers.TryGetValue(fallbackId, out var peer))
            {
                peer = new PeerInfo(
                    fallbackId,
                    tsPeer.HostName,
                    tsPeer.OsPlatform,
                    port,
                    requiresPin: true,
                    allowUnencrypted: false)
                {
                    TailscaleRouteLabel = tsPeer.RouteLabel
                };
                _peers[fallbackId] = peer;
                changed = true;
            }
            else
            {
                if (peer.DeviceName != tsPeer.HostName)
                {
                    peer.DeviceName = tsPeer.HostName;
                    changed = true;
                }
                if (peer.TailscaleRouteLabel != tsPeer.RouteLabel)
                {
                    peer.TailscaleRouteLabel = tsPeer.RouteLabel;
                    changed = true;
                }
            }

            peer.UpsertEndpoint(tsPeer.IPv4Address, port, LinkKind.Tailscale);
        }

        if (changed)
            PeersChanged?.Invoke(GetPeersSnapshot());
    }

    private static async Task<bool> IsTcpPortOpenAsync(string host, int port, CancellationToken ct)
    {
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromMilliseconds(1200));
            using var client = new TcpClient();
            await client.ConnectAsync(host, port, timeoutCts.Token).ConfigureAwait(false);
            return client.Connected;
        }
        catch
        {
            return false;
        }
    }

    private async Task PruneLoopAsync(CancellationToken ct)
    {
        var lanMaxAge = TimeSpan.FromSeconds(12);
        var tailscaleMaxAge = TimeSpan.FromSeconds(28);
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(3000, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            bool removedAny = false;

            lock (_peersLock)
            {
                foreach (var peer in _peers.Values)
                {
                    if (peer.PruneEndpoints(lanMaxAge, tailscaleMaxAge))
                        removedAny = true;
                }

                var staleIds = _peers.Where(kv => kv.Value.BestEndpoint is null)
                    .Select(kv => kv.Key)
                    .ToList();

                foreach (var id in staleIds)
                {
                    _peers.Remove(id);
                    removedAny = true;
                }
            }

            if (removedAny)
                PeersChanged?.Invoke(GetPeersSnapshot());
        }
    }

    private static string GetOsLabel()
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) return "Windows";
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux)) return "Linux";
        if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX)) return "macOS";
        return "Other";
    }

    public async ValueTask DisposeAsync()
    {
        if (_cts is not null)
        {
            await _cts.CancelAsync().ConfigureAwait(false);
            try { _ipv4Listener?.Dispose(); } catch { }
            try { _ipv6Listener?.Dispose(); } catch { }
            try { await Task.WhenAll(_tasks).ConfigureAwait(false); } catch { }
            _cts.Dispose();
            _cts = null;
        }
    }
}
