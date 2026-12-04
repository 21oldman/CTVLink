using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CTVLink.Protocol;

namespace CTVLink.Core.Discovery;

/// <summary>
/// UDP 发现（协议第 4 节）。
///
/// 三个容易踩的坑：
/// 1. **不能只用广播**：很多 AP 隔离广播但放行组播，所以广播 + 组播双发。
/// 2. **必须跳过虚拟网卡**：Hyper-V / VMware / VPN / TAP / WSL 的子网广播地址是黑洞，
///    往里发 probe 不但没响应，某些驱动还会阻塞 SendTo。
/// 3. **接收 socket 不要死绑 47822**：同机跑 tvmock 或第二个实例时端口会冲突；
///    客户端按 probe 的源地址单播应答，因此用临时端口同样能收到 announce。
///    只有 47822 可用时才绑它（兼容只回 47822 的老实现）。
/// </summary>
public sealed class UdpDiscoveryService : IDeviceDiscovery
{
    private const int OfflineAfterMs = 15_000;
    private const int ForgetAfterMs = 60_000;
    private const int ProbeIntervalMs = 5_000;

    private static readonly string[] VirtualNicHints =
    [
        "loopback", "hyper-v", "vethernet", "vmware", "virtualbox", "vbox",
        "tap-", "tap ", "vpn", "wsl", "bluetooth", "npcap", "pseudo", "teredo",
        "isatap", "6to4", "docker", "radmin", "zerotier", "tailscale", "wireguard",
    ];

    private sealed class Entry
    {
        public required DiscoveredDevice Device;
        public string Nonce = "";
        public bool Manual;
    }

    private readonly ConcurrentDictionary<string, Entry> _devices = new();
    private readonly ConcurrentDictionary<string, IPEndPoint> _manual = new();
    private readonly string _probeJson;
    private Socket? _socket;
    private CancellationTokenSource? _cts;
    private Task? _loop;
    private long _lastProbeMs;

    public UdpDiscoveryService()
    {
        HostId = Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant();
        var payload = JsonSerializer.SerializeToUtf8Bytes(new ProbeDto
        {
            T = "probe",
            Id = HostId,
            Ver = ProtocolConstants.VERSION,
        });
        _probeJson = Encoding.UTF8.GetString(payload);
    }

    /// <summary>本机 Host 标识（hex16），配对请求里用。</summary>
    public string HostId { get; }

    /// <summary>设备列表变化时触发（可能来自接收线程，UI 需自行 marshal）。</summary>
    public event Action? DevicesChanged;

    /// <summary>取得某个设备最近一次 announce 里的 nonce（配对哈希要用）。</summary>
    public string? NonceOf(string tvId) =>
        _devices.TryGetValue(tvId, out var e) ? e.Nonce : null;

    public IReadOnlyList<DiscoveredDevice> Snapshot()
    {
        long now = Environment.TickCount64;
        var list = new List<DiscoveredDevice>(_devices.Count);
        foreach (var e in _devices.Values)
        {
            if (now - e.Device.LastSeen.ToUnixTimeMilliseconds() > ForgetAfterMs) continue;
            list.Add(e.Device);
        }
        // 在线优先，其次按名称
        list.Sort((a, b) =>
        {
            bool ao = now - a.LastSeen.ToUnixTimeMilliseconds() <= OfflineAfterMs;
            bool bo = now - b.LastSeen.ToUnixTimeMilliseconds() <= OfflineAfterMs;
            if (ao != bo) return ao ? -1 : 1;
            return string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
        });
        return list;
    }

    public bool IsOnline(DiscoveredDevice d) =>
        Environment.TickCount64 - d.LastSeen.ToUnixTimeMilliseconds() <= OfflineAfterMs;

    public async Task StartAsync(CancellationToken ct = default)
    {
        if (_socket is not null) return;

        _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _socket = CreateSocket();
        _loop = Task.Run(() => ReceiveLoopAsync(_socket, _cts.Token));

        // 启动快发 3 次（间隔 200ms），让设备尽快出现在列表里
        for (int i = 0; i < 3; i++)
        {
            await ProbeAsync(_cts.Token).ConfigureAwait(false);
            if (i < 2) await Task.Delay(200, _cts.Token).ConfigureAwait(false);
        }
        _ = Task.Run(() => PeriodicProbeAsync(_cts.Token));
    }

    public async Task ProbeAsync(CancellationToken ct = default)
    {
        var sock = _socket;
        if (sock is null) return;
        _lastProbeMs = Environment.TickCount64;

        var probe = Encoding.UTF8.GetBytes(_probeJson);

        foreach (var ep in BuildProbeTargets())
        {
            try
            {
                await sock.SendToAsync(probe, SocketFlags.None, ep, ct).ConfigureAwait(false);
            }
            catch (SocketException) { /* 单个网卡不可用不影响其它 */ }
            catch (ObjectDisposedException) { return; }
        }
    }

    /// <summary>手工添加 IP 或 IP:PORT（跨网段兜底），会立即探测一次。</summary>
    public async Task AddManualAsync(string host, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(host)) return;
        host = host.Trim();

        IPAddress ip;
        int port = ProtocolConstants.PORT_DISCOVERY;
        int colon = host.LastIndexOf(':');
        if (colon > 0 && int.TryParse(host[(colon + 1)..], out var p) && p is > 0 and <= 65535)
        {
            port = p;
            host = host[..colon];
        }
        if (!IPAddress.TryParse(host, out ip!))
        {
            try
            {
                var addrs = await Dns.GetHostAddressesAsync(host, ct).ConfigureAwait(false);
                ip = addrs.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork)
                     ?? throw new ArgumentException($"无法解析主机名：{host}");
            }
            catch (Exception ex) when (ex is not ArgumentException)
            {
                throw new ArgumentException($"无法解析主机名：{host}", ex);
            }
        }

        var ep = new IPEndPoint(ip, port);
        _manual[ep.ToString()] = ep;

        // 占位条目，让用户立刻在列表里看到；收到 announce 后会被真实信息替换
        string key = "manual:" + ep;
        var now = DateTimeOffset.Now;
        _devices[key] = new Entry
        {
            Device = new DiscoveredDevice(key, ep.ToString(), "手工添加", ip.ToString(),
                ProtocolConstants.PORT_CONTROL, 3840, 2160, ["hevc", "avc"], true, now),
            Manual = true,
        };
        DevicesChanged?.Invoke();

        if (_socket is not null)
        {
            try
            {
                await _socket.SendToAsync(Encoding.UTF8.GetBytes(_probeJson), SocketFlags.None, ep, ct)
                    .ConfigureAwait(false);
            }
            catch (SocketException) { }
        }
    }

    private async Task PeriodicProbeAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(ProbeIntervalMs, ct).ConfigureAwait(false);
                await ProbeAsync(ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
    }

    private Socket CreateSocket()
    {
        var sock = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        sock.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.Broadcast, true);
        // 刻意不设 ReuseAddress：Windows 上两端都设会让 47822 被后绑者独占，
        // 单播 announce 只投给最后一个绑定的 socket，发现会静默失效。

        // 优先占 47822；被占用（同机 tvmock / 第二实例）就退到临时端口。
        // announce 是单播回源端口的，两种模式都能收到。
        try
        {
            sock.Bind(new IPEndPoint(IPAddress.Any, ProtocolConstants.PORT_DISCOVERY));
        }
        catch (SocketException)
        {
            sock.Bind(new IPEndPoint(IPAddress.Any, 0));
        }

        try
        {
            var group = IPAddress.Parse(ProtocolConstants.MULTICAST);
            sock.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.AddMembership,
                new MulticastOption(group, IPAddress.Any));
        }
        catch (SocketException) { }

        try { sock.ReceiveBufferSize = 256 * 1024; } catch (SocketException) { }
        return sock;
    }

    private async Task ReceiveLoopAsync(Socket sock, CancellationToken ct)
    {
        var buf = new byte[2048];
        EndPoint remote = new IPEndPoint(IPAddress.Any, 0);
        while (!ct.IsCancellationRequested)
        {
            SocketReceiveFromResult r;
            try
            {
                r = await sock.ReceiveFromAsync(buf, SocketFlags.None, remote, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException)
            {
                if (ct.IsCancellationRequested) break;
                continue;
            }

            if (r.ReceivedBytes <= 0) continue;
            try
            {
                HandleDatagram(buf.AsSpan(0, r.ReceivedBytes), (IPEndPoint)r.RemoteEndPoint);
            }
            catch (Exception)
            {
                // 单条畸形报文不能打死发现线程
            }
        }
    }

    private void HandleDatagram(ReadOnlySpan<byte> data, IPEndPoint from)
    {
        using var doc = JsonDocument.Parse(data.ToArray());
        if (!doc.RootElement.TryGetProperty("t", out var tEl)) return;
        if (!string.Equals(tEl.GetString(), "announce", StringComparison.Ordinal)) return;

        var root = doc.RootElement;
        string tvId = Str(root, "tv_id");
        if (string.IsNullOrEmpty(tvId)) tvId = from.Address.ToString(); // 容忍缺字段

        string name = Str(root, "name");
        if (string.IsNullOrEmpty(name)) name = from.Address.ToString();
        string model = Str(root, "model");
        int tcpPort = Int(root, "tcp_port", ProtocolConstants.PORT_CONTROL);
        int w = Int(root, "w", 1920);
        int h = Int(root, "h", 1080);
        bool needPair = !root.TryGetProperty("need_pair", out var np) || np.ValueKind != JsonValueKind.False;
        string nonce = Str(root, "nonce");

        var codecs = new List<string>();
        if (root.TryGetProperty("codecs", out var cs) && cs.ValueKind == JsonValueKind.Array)
        {
            foreach (var c in cs.EnumerateArray())
            {
                var s = c.GetString();
                if (!string.IsNullOrEmpty(s)) codecs.Add(s!);
            }
        }
        if (codecs.Count == 0) codecs.Add("hevc");

        var device = new DiscoveredDevice(tvId, name, model, from.Address.ToString(), tcpPort,
            w, h, codecs.ToArray(), needPair, DateTimeOffset.Now);

        _devices[tvId] = new Entry { Device = device, Nonce = nonce };

        // 同 IP 的手工占位条目让位给真实 announce
        foreach (var kv in _devices)
        {
            if (kv.Value.Manual && kv.Key != tvId
                && string.Equals(kv.Value.Device.Address, from.Address.ToString(), StringComparison.Ordinal))
            {
                _devices.TryRemove(kv.Key, out _);
            }
        }

        DevicesChanged?.Invoke();
    }

    private IEnumerable<IPEndPoint> BuildProbeTargets()
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up) continue;
            if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
            if (IsVirtual(nic)) continue;

            foreach (var ua in nic.GetIPProperties().UnicastAddresses)
            {
                if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                if (IPAddress.IsLoopback(ua.Address)) continue;

                IPAddress? bcast = null;
                try { bcast = SubnetBroadcast(ua.Address, ua.IPv4Mask); }
                catch (Exception) { }
                if (bcast is not null && seen.Add(bcast.ToString()))
                    yield return new IPEndPoint(bcast, ProtocolConstants.PORT_DISCOVERY);
            }
        }

        var multicast = new IPEndPoint(IPAddress.Parse(ProtocolConstants.MULTICAST), ProtocolConstants.PORT_DISCOVERY);
        if (seen.Add(multicast.ToString())) yield return multicast;

        foreach (var ep in _manual.Values)
            if (seen.Add(ep.ToString())) yield return ep;
    }

    private static bool IsVirtual(NetworkInterface nic)
    {
        string s = (nic.Name + " " + nic.Description).ToLowerInvariant();
        return VirtualNicHints.Any(h => s.Contains(h, StringComparison.Ordinal));
    }

    private static IPAddress? SubnetBroadcast(IPAddress addr, IPAddress? mask)
    {
        if (mask is null || mask.AddressFamily != AddressFamily.InterNetwork) return null;
        var a = addr.GetAddressBytes();
        var m = mask.GetAddressBytes();
        if (m.All(b => b == 0) || m.All(b => b == 255)) return null;
        var b = new byte[4];
        for (int i = 0; i < 4; i++) b[i] = (byte)(a[i] | ~m[i]);
        return new IPAddress(b);
    }

    private static string Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    private static int Int(JsonElement e, string name, int fallback) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n)
            ? n : fallback;

    private sealed class ProbeDto
    {
        [System.Text.Json.Serialization.JsonPropertyName("t")] public string T { get; set; } = "probe";
        [System.Text.Json.Serialization.JsonPropertyName("id")] public string Id { get; set; } = "";
        [System.Text.Json.Serialization.JsonPropertyName("ver")] public int Ver { get; set; }
    }

    public async ValueTask DisposeAsync()
    {
        try { _cts?.Cancel(); } catch { }
        if (_loop is not null)
        {
            try { await _loop.ConfigureAwait(false); } catch { }
        }
        _socket?.Dispose();
        _socket = null;
        _cts?.Dispose();
        _cts = null;
        _loop = null;
    }
}
