using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using LiteNetLib;
using VibeDesk.Network.Protocol;

namespace VibeDesk.Network.P2P
{
    public readonly record struct StunObservation(
        IPEndPoint ServerEndPoint,
        IPEndPoint MappedEndPoint,
        DateTime ReceivedUtc);

    public sealed class StunNatReport
    {
        public IPEndPoint? Ipv4EndPoint { get; init; }
        public IPEndPoint? Ipv6EndPoint { get; init; }
        public bool IsSymmetric { get; init; }
        public int PortStep { get; init; }
        public IReadOnlyList<int> PredictedPorts { get; init; } = Array.Empty<int>();
        public DateTime MeasuredAtUtc { get; init; } = DateTime.UtcNow;
        public string Message { get; init; } = string.Empty;

        public IPEndPoint? PrimaryEndPoint => Ipv4EndPoint ?? Ipv6EndPoint;
    }

    /// <summary>
    /// Tracks raw STUN responses received via <see cref="StunPacketLayer"/> on an active LiteNetLib socket.
    /// </summary>
    public sealed class ActiveStunTracker
    {
        private readonly List<StunObservation> _observations = new();
        private readonly object _lock = new();

        public IPEndPoint? DiscoveredEndPoint { get; private set; }
        public StunNatReport? LatestReport { get; private set; }

        public void HandleStunPacket(IPEndPoint serverEp, byte[] packet)
        {
            var ep = StunResolver.ParseResponse(packet);
            if (ep == null) return;

            ep = StunResolver.NormalizeEndPoint(ep);
            var normalizedServer = StunResolver.NormalizeEndPoint(serverEp);

            lock (_lock)
            {
                _observations.Add(new StunObservation(normalizedServer, ep, DateTime.UtcNow));
                if (_observations.Count > 32)
                {
                    _observations.RemoveAt(0);
                }

                var recent = _observations
                    .Where(o => (DateTime.UtcNow - o.ReceivedUtc).TotalSeconds <= 15)
                    .ToList();
                LatestReport = StunResolver.AnalyzeObservations(recent);
                DiscoveredEndPoint = LatestReport.PrimaryEndPoint ?? ep;
            }
        }

        public StunNatReport? GetFreshReport(TimeSpan maxAge)
        {
            lock (_lock)
            {
                if (LatestReport != null &&
                    LatestReport.PrimaryEndPoint != null &&
                    (DateTime.UtcNow - LatestReport.MeasuredAtUtc) <= maxAge)
                {
                    return LatestReport;
                }
                return null;
            }
        }

        public async Task<StunNatReport> QueryAsync(NetManager netManager, int timeoutMs = 1500, bool waitForMultiple = false)
        {
            if (netManager == null || !netManager.IsRunning)
            {
                return new StunNatReport { Message = "Сетевой модуль не запущен" };
            }

            lock (_lock)
            {
                _observations.Clear();
                LatestReport = null;
            }
            DiscoveredEndPoint = null;

            await StunResolver.SendStunQueriesViaNetManagerAsync(netManager, netManager.IPv6Enabled);

            var sw = Stopwatch.StartNew();
            long firstReplyMs = -1;

            while (sw.ElapsedMilliseconds < timeoutMs)
            {
                StunNatReport? snap;
                int obsCount;
                lock (_lock)
                {
                    snap = LatestReport;
                    obsCount = _observations.Count;
                }

                if (snap?.PrimaryEndPoint != null)
                {
                    if (firstReplyMs < 0) firstReplyMs = sw.ElapsedMilliseconds;
                    if (!waitForMultiple && obsCount >= 2) break;
                    if (!waitForMultiple && sw.ElapsedMilliseconds - firstReplyMs >= 200) break;
                    if (waitForMultiple && obsCount >= 3) break;
                }

                netManager.PollEvents();
                await Task.Delay(15);
            }

            lock (_lock)
            {
                return LatestReport ?? new StunNatReport { Message = "STUN серверы не ответили" };
            }
        }
    }

    public static class StunResolver
    {
        private static readonly ConcurrentDictionary<string, DateTime> _pendingTransactionIds = new();
        private static readonly ConcurrentDictionary<string, (DateTime CachedUtc, List<IPAddress> Addrs)> _dnsCache = new();
        private static readonly TimeSpan TransactionTtl = TimeSpan.FromSeconds(15);
        private static readonly TimeSpan DnsCacheTtl = TimeSpan.FromMinutes(5);

        private static readonly HttpClient SharedHttpClient = new()
        {
            Timeout = TimeSpan.FromMilliseconds(2000)
        };

        private static readonly (string Host, int Port)[] StunServers = new[]
        {
            ("stun.cloudflare.com", 3478),
            ("stun.l.google.com", 19302),
            ("stun1.l.google.com", 19302),
            ("stun2.l.google.com", 19302)
        };

        private static readonly IPEndPoint[] FallbackIpv4StunEndpoints = new[]
        {
            new IPEndPoint(IPAddress.Parse("162.159.207.0"), 3478),   // stun.cloudflare.com
            new IPEndPoint(IPAddress.Parse("162.159.192.1"), 3478),   // stun.cloudflare.com
            new IPEndPoint(IPAddress.Parse("142.250.150.127"), 19302), // stun.l.google.com
            new IPEndPoint(IPAddress.Parse("74.125.250.129"), 19302)   // stun1.l.google.com
        };

        public static IPAddress NormalizeAddress(IPAddress addr)
        {
            return addr.IsIPv4MappedToIPv6 ? addr.MapToIPv4() : addr;
        }

        public static IPEndPoint NormalizeEndPoint(IPEndPoint ep)
        {
            var normalizedAddr = NormalizeAddress(ep.Address);
            return ReferenceEquals(normalizedAddr, ep.Address) ? ep : new IPEndPoint(normalizedAddr, ep.Port);
        }

        public static async Task<IPEndPoint?> QueryAsync(UdpClient udp, string stunHost, int stunPort, int timeoutMs = 2000)
        {
            using var cts = new CancellationTokenSource(timeoutMs);
            try
            {
                var addrs = await Dns.GetHostAddressesAsync(stunHost, cts.Token);
                var ipv4 = addrs.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork);
                if (ipv4 == null) return null;

                byte[] request = CreateBindingRequest();
                await udp.SendAsync(request, request.Length, new IPEndPoint(ipv4, stunPort));
                var result = await udp.ReceiveAsync(cts.Token);
                return ParseResponse(result.Buffer, request.AsSpan(8, 12));
            }
            catch
            {
                return null;
            }
        }

        public static async Task<(IPEndPoint? EndPoint, bool IsSymmetric, string Message)> ProbeAsync(int localPort, string localIp = "", int ifIndex = -1)
        {
            IPAddress bindAddr = IPAddress.Any;
            if (!string.IsNullOrEmpty(localIp) && IPAddress.TryParse(localIp, out var parsedIp))
            {
                bindAddr = parsedIp;
            }

            try
            {
                using var probe = new UdpClient();
                probe.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);

                // Bind to physical network adapter index to bypass VPN routing table
                if (ifIndex > 0 && probe.Client.AddressFamily == AddressFamily.InterNetwork)
                {
                    try
                    {
                        int netOrder = IPAddress.HostToNetworkOrder(ifIndex);
                        probe.Client.SetSocketOption(SocketOptionLevel.IP, (SocketOptionName)31, netOrder);
                    }
                    catch { }
                }

                if (localPort > 0 || !bindAddr.Equals(IPAddress.Any))
                {
                    try
                    {
                        probe.Client.Bind(new IPEndPoint(bindAddr, localPort));
                    }
                    catch
                    {
                        if (localPort > 0) probe.Client.Bind(new IPEndPoint(IPAddress.Any, localPort));
                    }
                }

                var cfEp = await QueryAsync(probe, "stun.cloudflare.com", 3478, timeoutMs: 1800);
                var googleEp = await QueryAsync(probe, "stun.l.google.com", 19302, timeoutMs: 1800);

                if (cfEp == null && googleEp == null)
                {
                    googleEp = await QueryAsync(probe, "stun1.l.google.com", 19302, timeoutMs: 1800);
                }

                bool isSymmetric = cfEp != null && googleEp != null && googleEp.Port != cfEp.Port;
                var primary = cfEp ?? googleEp;
                if (primary != null)
                {
                    string natType = isSymmetric ? "Symmetric NAT (порт меняется)" : "Cone/EIM NAT (порт постоянный)";
                    return (primary, isSymmetric, $"STUN успешен: {primary.Address}:{primary.Port} [{natType}]");
                }
            }
            catch (Exception ex)
            {
                return (null, false, $"Ошибка STUN probe: {ex.Message}");
            }

            return (null, false, "STUN серверы не ответили (возможно, UDP блокируется провайдером)");
        }

        public static async Task<IPAddress?> GetPublicIpHttpAsync(int timeoutMs = 2000)
        {
            string[] services = new[]
            {
                "https://api.ipify.org",
                "https://icanhazip.com",
                "https://checkip.amazonaws.com"
            };

            using var cts = new CancellationTokenSource(Math.Max(300, timeoutMs));

            var tasks = services.Select(async url =>
            {
                try
                {
                    string res = (await SharedHttpClient.GetStringAsync(url, cts.Token)).Trim();
                    if (IPAddress.TryParse(res, out var parsed))
                    {
                        return NormalizeAddress(parsed);
                    }
                }
                catch { }
                return (IPAddress?)null;
            }).ToList();

            while (tasks.Count > 0)
            {
                var finished = await Task.WhenAny(tasks);
                tasks.Remove(finished);
                var ip = await finished;
                if (ip != null)
                {
                    try { cts.Cancel(); } catch { }
                    return ip;
                }
            }

            return null;
        }

        public static async Task<(IPEndPoint? EndPoint, string Message)> ResolveAsync(int localPort = 0, string localIp = "", int ifIndex = -1)
        {
            var (ep, _, msg) = await ProbeAsync(localPort, localIp, ifIndex);
            return (ep, msg);
        }

        public static async Task SendStunQueriesViaNetManagerAsync(NetManager netManager, bool includeIpv6 = false)
        {
            if (netManager == null || !netManager.IsRunning) return;
            await Task.Yield();

            // 1. Send immediate requests using cached DNS or fallback IPs (distinct TransactionId per server!)
            var sentTargets = new HashSet<IPEndPoint>();
            foreach (var (host, port) in StunServers)
            {
                if (_dnsCache.TryGetValue(host, out var cached) && (DateTime.UtcNow - cached.CachedUtc) < DnsCacheTtl)
                {
                    SendForAddressList(netManager, cached.Addrs, port, includeIpv6, sentTargets);
                }
            }

            if (sentTargets.Count == 0)
            {
                foreach (var ep in FallbackIpv4StunEndpoints)
                {
                    if (sentTargets.Add(ep))
                    {
                        try
                        {
                            byte[] req = CreateBindingRequest();
                            netManager.SendUnconnectedMessage(req, ep);
                        }
                        catch { }
                    }
                }
            }

            // 2. Refresh DNS in background and send fresh queries to any newly discovered endpoints
            _ = Task.Run(async () =>
            {
                foreach (var (host, port) in StunServers)
                {
                    if (!netManager.IsRunning) break;
                    if (_dnsCache.TryGetValue(host, out var cached) && (DateTime.UtcNow - cached.CachedUtc) < DnsCacheTtl)
                    {
                        continue;
                    }

                    try
                    {
                        using var dnsCts = new CancellationTokenSource(1200);
                        var addrs = await Dns.GetHostAddressesAsync(host, dnsCts.Token);
                        var filtered = addrs
                            .Where(a => a.AddressFamily == AddressFamily.InterNetwork ||
                                        (includeIpv6 && a.AddressFamily == AddressFamily.InterNetworkV6))
                            .ToList();

                        if (filtered.Count > 0)
                        {
                            _dnsCache[host] = (DateTime.UtcNow, filtered);
                            SendForAddressList(netManager, filtered, port, includeIpv6, sentTargets);
                        }
                    }
                    catch { }
                }
            });
        }

        private static void SendForAddressList(
            NetManager netManager,
            List<IPAddress> addrs,
            int port,
            bool includeIpv6,
            HashSet<IPEndPoint> sentTargets)
        {
            var ipv4 = addrs.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork);
            if (ipv4 != null)
            {
                var ep4 = new IPEndPoint(ipv4, port);
                if (sentTargets.Add(ep4))
                {
                    try
                    {
                        byte[] req = CreateBindingRequest();
                        netManager.SendUnconnectedMessage(req, ep4);
                    }
                    catch { }
                }
            }

            if (includeIpv6)
            {
                var ipv6 = addrs.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetworkV6);
                if (ipv6 != null)
                {
                    var ep6 = new IPEndPoint(ipv6, port);
                    if (sentTargets.Add(ep6))
                    {
                        try
                        {
                            byte[] req = CreateBindingRequest();
                            netManager.SendUnconnectedMessage(req, ep6);
                        }
                        catch { }
                    }
                }
            }
        }

        public static StunNatReport AnalyzeObservations(IReadOnlyList<StunObservation> observations)
        {
            if (observations == null || observations.Count == 0)
            {
                return new StunNatReport
                {
                    MeasuredAtUtc = DateTime.UtcNow,
                    Message = "STUN серверы не ответили"
                };
            }

            var ipv4Obs = observations
                .Where(o => o.MappedEndPoint.AddressFamily == AddressFamily.InterNetwork)
                .OrderBy(o => o.ServerEndPoint.Port == 3478 ? 0 : 1) // Prefer Cloudflare :3478 as primary
                .ThenBy(o => o.ReceivedUtc)
                .ToList();

            var ipv6Obs = observations
                .Where(o => o.MappedEndPoint.AddressFamily == AddressFamily.InterNetworkV6)
                .OrderBy(o => o.ReceivedUtc)
                .ToList();

            IPEndPoint? primary4 = ipv4Obs.FirstOrDefault().MappedEndPoint;
            IPEndPoint? primary6 = ipv6Obs.FirstOrDefault().MappedEndPoint;

            // Group IPv4 observations by unique server IP to detect Symmetric NAT port changes
            var distinctServers = ipv4Obs
                .GroupBy(o => o.ServerEndPoint.Address.ToString())
                .Select(g => g.First())
                .OrderBy(o => o.ReceivedUtc)
                .ToList();

            bool isSymmetric = false;
            int portStep = 0;
            var predictedPorts = new List<int>();

            if (distinctServers.Count >= 2)
            {
                var distinctPorts = distinctServers.Select(o => o.MappedEndPoint.Port).Distinct().ToList();
                isSymmetric = distinctPorts.Count > 1;
                if (isSymmetric)
                {
                    int p1 = distinctServers[0].MappedEndPoint.Port;
                    int p2 = distinctServers[1].MappedEndPoint.Port;
                    int delta = p2 - p1;
                    if (delta != 0 && Math.Abs(delta) <= 32)
                    {
                        portStep = delta;
                        int basePort = distinctServers[^1].MappedEndPoint.Port;
                        for (int k = 1; k <= 4; k++)
                        {
                            int candidate = basePort + (k * portStep);
                            if (candidate > 1024 && candidate < 65535 && !distinctPorts.Contains(candidate))
                            {
                                predictedPorts.Add(candidate);
                            }
                        }
                    }

                    // Also include all observed mapped ports as candidates
                    foreach (int p in distinctPorts)
                    {
                        if (!predictedPorts.Contains(p))
                        {
                            predictedPorts.Add(p);
                        }
                    }
                }
            }

            var primary = primary4 ?? primary6;
            string natType = isSymmetric
                ? (portStep != 0 ? $"Symmetric NAT (шаг порта {portStep:+#;-#;0})" : "Symmetric NAT (порт меняется)")
                : "Cone/EIM NAT (порт постоянный)";

            string msg = primary != null
                ? $"STUN успешен: {primary} [{natType}]" + (primary6 != null && primary4 != null ? $" + IPv6 [{primary6}]" : "")
                : "STUN серверы не ответили";

            return new StunNatReport
            {
                Ipv4EndPoint = primary4,
                Ipv6EndPoint = primary6,
                IsSymmetric = isSymmetric,
                PortStep = portStep,
                PredictedPorts = predictedPorts,
                MeasuredAtUtc = DateTime.UtcNow,
                Message = msg
            };
        }

        public static IReadOnlyList<int> BuildPredictedPortTargets(int basePort, int portStep, int radius = 4)
        {
            var ports = new List<int>();
            if (basePort <= 0 || basePort >= 65535) return ports;

            ports.Add(basePort);

            if (portStep != 0 && Math.Abs(portStep) <= 32)
            {
                for (int k = 1; k <= 4; k++)
                {
                    int p = basePort + (k * portStep);
                    if (p > 1024 && p < 65535 && !ports.Contains(p))
                        ports.Add(p);
                }
            }

            for (int delta = 1; delta <= radius; delta++)
            {
                int up = basePort + delta;
                int down = basePort - delta;
                if (up > 1024 && up < 65535 && !ports.Contains(up)) ports.Add(up);
                if (down > 1024 && down < 65535 && !ports.Contains(down)) ports.Add(down);
            }

            return ports;
        }

        public static void ApplySocketOptions(NetManager netManager, int interfaceIndex)
        {
            if (netManager == null) return;
            try
            {
                foreach (string fieldName in new[] { "_udpSocketv4", "_udpSocketv6" })
                {
                    FieldInfo? field = null;
                    for (Type? t = netManager.GetType(); t != null && field == null; t = t.BaseType)
                    {
                        field = t.GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.DeclaredOnly);
                    }
                    if (field?.GetValue(netManager) is not Socket socket) continue;

                    try
                    {
                        socket.SendBufferSize = ProtocolConstants.SocketBufferSize;
                        socket.ReceiveBufferSize = ProtocolConstants.SocketBufferSize;
                    }
                    catch { }

                    // Set or clear IP_UNICAST_IF (31) on IPv4 socket so physical NIC routing can be toggled at runtime
                    if (socket.AddressFamily == AddressFamily.InterNetwork && interfaceIndex >= 0)
                    {
                        try
                        {
                            int netOrder = IPAddress.HostToNetworkOrder(interfaceIndex);
                            socket.SetSocketOption(SocketOptionLevel.IP, (SocketOptionName)31, netOrder);
                        }
                        catch { }
                    }
                }
            }
            catch { }
        }

        /// <summary>
        /// Sends UDP NAT hole-punch packets toward <paramref name="target"/>, fanning out
        /// to neighboring/predicted ports only when symmetric NAT probing or positive radius is requested.
        /// </summary>
        public static void SendPunchBurst(NetManager netManager, IPEndPoint target, byte[] packet, int portStep = 0, int radius = 3)
        {
            if (netManager == null || !netManager.IsRunning) return;
            if (target.AddressFamily == AddressFamily.InterNetworkV6 && !netManager.IPv6Enabled) return;

            try
            {
                if ((radius > 0 || portStep != 0) && target.Port > 1024 && target.Port < 65535)
                {
                    foreach (int p in BuildPredictedPortTargets(target.Port, portStep, Math.Max(0, radius)))
                    {
                        netManager.SendUnconnectedMessage(packet, p == target.Port ? target : new IPEndPoint(target.Address, p));
                    }
                }
                else
                {
                    netManager.SendUnconnectedMessage(packet, target);
                }
            }
            catch { }
        }

        public static byte[] CreateBindingRequest()
        {
            byte[] request = new byte[20];
            request[0] = 0x00;
            request[1] = 0x01; // Binding Request
            request[2] = 0x00;
            request[3] = 0x00;
            request[4] = 0x21;
            request[5] = 0x12;
            request[6] = 0xA4;
            request[7] = 0x42; // Magic Cookie

            RandomNumberGenerator.Fill(request.AsSpan(8, 12));
            RegisterTransactionId(request.AsSpan(8, 12));
            return request;
        }

        private static void RegisterTransactionId(ReadOnlySpan<byte> txId)
        {
            DateTime now = DateTime.UtcNow;
            if (_pendingTransactionIds.Count > 128)
            {
                foreach (var kv in _pendingTransactionIds)
                {
                    if (now - kv.Value > TransactionTtl)
                    {
                        _pendingTransactionIds.TryRemove(kv.Key, out _);
                    }
                }
            }
            _pendingTransactionIds[Convert.ToHexString(txId)] = now;
        }

        public static bool IsPendingTransactionId(ReadOnlySpan<byte> txId)
        {
            if (txId.Length != 12) return false;
            string key = Convert.ToHexString(txId);
            if (_pendingTransactionIds.TryGetValue(key, out var createdUtc))
            {
                if (DateTime.UtcNow - createdUtc <= TransactionTtl)
                {
                    return true;
                }
                _pendingTransactionIds.TryRemove(key, out _);
            }
            return false;
        }

        public static IPEndPoint? ParseResponse(byte[] response, ReadOnlySpan<byte> expectedTransactionId = default)
        {
            if (response == null || response.Length < 20 || response[0] != 0x01 || response[1] != 0x01)
            {
                return null;
            }

            // Verify STUN Magic Cookie (RFC 5389)
            if (response[4] != 0x21 || response[5] != 0x12 || response[6] != 0xA4 || response[7] != 0x42)
            {
                return null;
            }

            // Strictly verify 12-byte Transaction ID against expected or pending issued IDs
            if (!expectedTransactionId.IsEmpty)
            {
                if (expectedTransactionId.Length != 12 ||
                    !CryptographicOperations.FixedTimeEquals(response.AsSpan(8, 12), expectedTransactionId))
                {
                    return null;
                }
            }
            else if (!IsPendingTransactionId(response.AsSpan(8, 12)))
            {
                return null;
            }

            int offset = 20;
            while (offset + 4 <= response.Length)
            {
                ushort attrType = (ushort)((response[offset] << 8) | response[offset + 1]);
                ushort attrLen = (ushort)((response[offset + 2] << 8) | response[offset + 3]);
                offset += 4;

                if (offset + attrLen > response.Length) break;

                if (attrType == 0x0020) // XOR-MAPPED-ADDRESS
                {
                    if (attrLen >= 8 && response[offset + 1] == 0x01) // IPv4
                    {
                        ushort xorPort = (ushort)((response[offset + 2] << 8) | response[offset + 3]);
                        int mappedPort = xorPort ^ 0x2112;

                        byte[] ipBytes = new byte[4];
                        ipBytes[0] = (byte)(response[offset + 4] ^ 0x21);
                        ipBytes[1] = (byte)(response[offset + 5] ^ 0x12);
                        ipBytes[2] = (byte)(response[offset + 6] ^ 0xA4);
                        ipBytes[3] = (byte)(response[offset + 7] ^ 0x42);

                        return new IPEndPoint(new IPAddress(ipBytes), mappedPort);
                    }
                    else if (attrLen >= 20 && response[offset + 1] == 0x02) // IPv6
                    {
                        ushort xorPort = (ushort)((response[offset + 2] << 8) | response[offset + 3]);
                        int mappedPort = xorPort ^ 0x2112;

                        byte[] ipBytes = new byte[16];
                        for (int i = 0; i < 16; i++)
                        {
                            ipBytes[i] = (byte)(response[offset + 4 + i] ^ response[4 + i]);
                        }

                        return new IPEndPoint(new IPAddress(ipBytes), mappedPort);
                    }
                }
                else if (attrType == 0x0001) // MAPPED-ADDRESS
                {
                    if (attrLen >= 8 && response[offset + 1] == 0x01) // IPv4
                    {
                        int mappedPort = (response[offset + 2] << 8) | response[offset + 3];
                        byte[] ipBytes = new byte[4];
                        Buffer.BlockCopy(response, offset + 4, ipBytes, 0, 4);
                        return new IPEndPoint(new IPAddress(ipBytes), mappedPort);
                    }
                    else if (attrLen >= 20 && response[offset + 1] == 0x02) // IPv6
                    {
                        int mappedPort = (response[offset + 2] << 8) | response[offset + 3];
                        byte[] ipBytes = new byte[16];
                        Buffer.BlockCopy(response, offset + 4, ipBytes, 0, 16);
                        return new IPEndPoint(new IPAddress(ipBytes), mappedPort);
                    }
                }

                // RFC 5389 attributes are padded to 4-byte boundaries
                int paddedLen = (attrLen + 3) & ~3;
                offset += paddedLen;
            }

            return null;
        }
    }
}
