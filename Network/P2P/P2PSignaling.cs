using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MQTTnet;
using MQTTnet.Formatter;
using VibeDesk.Security;

namespace VibeDesk.Network.P2P
{
    public class PeerEndpointInfo
    {
        public string DeviceId { get; set; } = string.Empty;
        public string RequestId { get; set; } = string.Empty;
        public bool IsProbe { get; set; } = false;
        public string PublicIp { get; set; } = string.Empty;
        public int PublicPort { get; set; }
        public string PhysicalPublicIp { get; set; } = string.Empty;
        public int PhysicalPublicPort { get; set; }
        public string LocalIp { get; set; } = string.Empty;
        public int LocalPort { get; set; }
        public string Ipv6Ip { get; set; } = string.Empty;
        public int Ipv6Port { get; set; }
        public bool NatIsSymmetric { get; set; }
        public int NatPortStep { get; set; }
        public bool ReverseConnect { get; set; } = false;

        // Cryptographic authentication fields for MQTT signaling
        public string IdentityPublicKeyBase64 { get; set; } = string.Empty;
        public long TimestampUnix { get; set; }
        public string Nonce { get; set; } = string.Empty;
        public string SignatureBase64 { get; set; } = string.Empty;
    }

    public class P2PSignaling : IDisposable
    {
        private enum BrokerTransport
        {
            Tcp,
            Tls,
            WebSocketTls
        }

        private sealed record BrokerEndpoint(
            string Host,
            int Port,
            BrokerTransport Transport,
            string? WebSocketUri = null);

        private sealed class BrokerSlot
        {
            public string ClusterName { get; }
            public IReadOnlyList<BrokerEndpoint> Endpoints { get; }
            public SemaphoreSlim Lock { get; } = new(1, 1);
            public IMqttClient? Client;
            public string? SubscribedHostTopic;
            public string ActiveEndpointLabel = string.Empty;
            public long Generation;
            public int ReconnectScheduled;
            public DateTime LastConnectAttemptUtc = DateTime.MinValue;
            public DateTime ConnectedAtUtc = DateTime.MinValue;
            public DateTime NextAllowedConnectUtc = DateTime.MinValue;
            public int RapidDisconnectCount;

            public bool IsConnected => Client != null && Client.IsConnected;

            public BrokerSlot(string clusterName, IReadOnlyList<BrokerEndpoint> endpoints)
            {
                ClusterName = clusterName;
                Endpoints = endpoints;
            }
        }

        private static readonly (string Cluster, BrokerEndpoint[] Endpoints)[] DefaultClusters = new[]
        {
            ("EMQX", new[]
            {
                new BrokerEndpoint("broker.emqx.io", 8883, BrokerTransport.Tls),
                new BrokerEndpoint("broker.emqx.io", 8084, BrokerTransport.WebSocketTls, "wss://broker.emqx.io:8084/mqtt"),
                new BrokerEndpoint("broker.emqx.io", 1883, BrokerTransport.Tcp)
            }),
            ("HiveMQ", new[]
            {
                new BrokerEndpoint("broker.hivemq.com", 8883, BrokerTransport.Tls),
                new BrokerEndpoint("broker.hivemq.com", 8884, BrokerTransport.WebSocketTls, "wss://broker.hivemq.com:8884/mqtt"),
                new BrokerEndpoint("broker.hivemq.com", 1883, BrokerTransport.Tcp)
            }),
            ("Mosquitto", new[]
            {
                new BrokerEndpoint("test.mosquitto.org", 1883, BrokerTransport.Tcp)
            })
        };

        private (string Host, int Port, bool UseTls)? _customBroker;
        private readonly DeviceIdentity? _identity;
        private readonly MqttClientFactory _factory = new();
        private readonly object _slotsLock = new();
        private List<BrokerSlot> _slots = new();

        private readonly ConcurrentDictionary<string, Action<MqttApplicationMessageReceivedEventArgs>> _pendingResponses = new();
        private readonly ConcurrentDictionary<string, Lazy<(DateTime CreatedUtc, Task<PeerEndpointInfo?> ResponseTask)>> _hostRequestCache = new();
        private readonly Timer _watchdogTimer;
        private volatile bool _isDisposed;

        private string? _registeredHostId;
        private Func<PeerEndpointInfo, Task<PeerEndpointInfo?>>? _registeredHostCallback;

        public event Action<string>? OnLog;
        public bool IsConnected => GetSlotsSnapshot().Any(s => s.IsConnected);

        public P2PSignaling(DeviceIdentity? identity = null)
        {
            _identity = identity;
            RebuildSlots();
            _watchdogTimer = new Timer(_ => _ = WatchdogTickAsync(), null, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10));
        }

        public void ConfigureCustomBroker(string? host, int port = 8883, bool useTls = true)
        {
            if (string.IsNullOrWhiteSpace(host))
            {
                _customBroker = null;
            }
            else
            {
                _customBroker = (host.Trim(), port > 0 && port <= 65535 ? port : 8883, useTls);
            }

            RebuildSlots();
        }

        private void RebuildSlots()
        {
            List<BrokerSlot> oldSlots;
            var newSlots = new List<BrokerSlot>();

            if (_customBroker != null)
            {
                var cb = _customBroker.Value;
                newSlots.Add(new BrokerSlot("Custom", new[]
                {
                    new BrokerEndpoint(cb.Host, cb.Port, cb.UseTls ? BrokerTransport.Tls : BrokerTransport.Tcp)
                }));
            }
            else
            {
                foreach (var (cluster, eps) in DefaultClusters)
                {
                    newSlots.Add(new BrokerSlot(cluster, eps));
                }
            }

            lock (_slotsLock)
            {
                oldSlots = _slots;
                _slots = newSlots;
            }

            foreach (var slot in oldSlots)
            {
                DisposeSlotClient(slot);
            }
        }

        private List<BrokerSlot> GetSlotsSnapshot()
        {
            lock (_slotsLock)
            {
                return _slots.ToList();
            }
        }

        public static string BuildCanonicalPayload(PeerEndpointInfo info)
        {
            string basePayload = $"{DeviceIdentity.NormalizeVibeId(info.DeviceId)}|{info.RequestId}|{info.IsProbe}|{info.PublicIp}|{info.PublicPort}|{info.PhysicalPublicIp}|{info.PhysicalPublicPort}|{info.LocalIp}|{info.LocalPort}|{info.TimestampUnix}|{info.Nonce}";
            if (!info.ReverseConnect && string.IsNullOrEmpty(info.Ipv6Ip) && info.Ipv6Port == 0 && !info.NatIsSymmetric && info.NatPortStep == 0)
            {
                return basePayload;
            }
            string extended = $"{basePayload}|{info.Ipv6Ip}|{info.Ipv6Port}|{info.NatIsSymmetric}|{info.NatPortStep}";
            return info.ReverseConnect ? $"{extended}|rev" : extended;
        }

        public static void SignEndpointInfo(PeerEndpointInfo info, DeviceIdentity identity)
        {
            info.DeviceId = identity.VibeId;
            info.IdentityPublicKeyBase64 = identity.PublicKeyBase64;
            info.TimestampUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            if (string.IsNullOrEmpty(info.Nonce))
            {
                byte[] n = new byte[12];
                RandomNumberGenerator.Fill(n);
                info.Nonce = Convert.ToHexString(n);
            }
            string canonical = BuildCanonicalPayload(info);
            byte[] sig = identity.Sign(Encoding.UTF8.GetBytes(canonical));
            info.SignatureBase64 = Convert.ToBase64String(sig);
        }

        public static bool VerifyEndpointInfo(PeerEndpointInfo info, string? expectedDeviceId = null, int maxClockSkewSeconds = 120)
        {
            if (info == null) return false;
            if (string.IsNullOrWhiteSpace(info.IdentityPublicKeyBase64) || string.IsNullOrWhiteSpace(info.SignatureBase64))
                return false;

            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            if (Math.Abs(now - info.TimestampUnix) > maxClockSkewSeconds)
                return false;

            try
            {
                byte[] pubKey = Convert.FromBase64String(info.IdentityPublicKeyBase64);
                byte[] sig = Convert.FromBase64String(info.SignatureBase64);
                if (pubKey.Length != DeviceIdentity.PublicKeySize || sig.Length != DeviceIdentity.SignatureSize)
                    return false;

                string derivedId = DeviceIdentity.DeriveVibeId(pubKey);
                if (!string.Equals(derivedId, DeviceIdentity.NormalizeVibeId(info.DeviceId), StringComparison.Ordinal))
                    return false;

                if (!string.IsNullOrWhiteSpace(expectedDeviceId) &&
                    !string.Equals(derivedId, DeviceIdentity.NormalizeVibeId(expectedDeviceId), StringComparison.Ordinal))
                    return false;

                string canonical = BuildCanonicalPayload(info);
                return DeviceIdentity.Verify(pubKey, Encoding.UTF8.GetBytes(canonical), sig);
            }
            catch
            {
                return false;
            }
        }

        public async Task<bool> ConnectBrokerAsync()
        {
            if (_isDisposed) return false;

            var slots = GetSlotsSnapshot();
            if (slots.Count == 0) return false;
            if (slots.Any(s => s.IsConnected)) return true;

            string? hostTopic = string.IsNullOrEmpty(_registeredHostId) ? null : $"vibedesk/session/{_registeredHostId}/req";
            var tasks = slots.Select(slot => EnsureSlotConnectedAsync(slot, hostTopic, force: false)).ToList();
            return await WaitForAtLeastOneAsync(tasks, graceMsAfterFirst: 1200);
        }

        public async Task RegisterHostAsync(string hostId, Func<PeerEndpointInfo, Task<PeerEndpointInfo?>> onClientRequest)
        {
            if (_isDisposed) return;

            hostId = DeviceIdentity.NormalizeVibeId(hostId);
            _registeredHostId = hostId;
            _registeredHostCallback = onClientRequest;

            string topicReq = $"vibedesk/session/{hostId}/req";
            var slots = GetSlotsSnapshot();
            var tasks = slots.Select(slot => EnsureSlotConnectedAsync(slot, topicReq, force: true)).ToList();
            await WaitForAtLeastOneAsync(tasks, graceMsAfterFirst: 1500);
        }

        private static async Task<bool> WaitForAtLeastOneAsync(List<Task<bool>> tasks, int graceMsAfterFirst)
        {
            if (tasks.Count == 0) return false;

            var pending = new List<Task<bool>>(tasks);
            bool anySuccess = false;

            while (pending.Count > 0)
            {
                var finished = await Task.WhenAny(pending);
                pending.Remove(finished);
                if (finished.Status == TaskStatus.RanToCompletion && finished.Result)
                {
                    anySuccess = true;
                    break;
                }
            }

            if (anySuccess && pending.Count > 0 && graceMsAfterFirst > 0)
            {
                // Give other clusters a brief grace window to also finish connecting in parallel
                await Task.WhenAny(Task.WhenAll(pending), Task.Delay(graceMsAfterFirst));
            }

            return anySuccess;
        }

        public async Task RefreshConnectionsOnNetworkChangeAsync()
        {
            if (_isDisposed) return;

            var slots = GetSlotsSnapshot();
            string? hostTopic = string.IsNullOrEmpty(_registeredHostId) ? null : $"vibedesk/session/{_registeredHostId}/req";

            foreach (var slot in slots)
            {
                slot.RapidDisconnectCount = 0;
                slot.NextAllowedConnectUtc = DateTime.MinValue;
                DisposeSlotClient(slot);
            }

            if (!string.IsNullOrEmpty(hostTopic))
            {
                var tasks = slots.Select(s => EnsureSlotConnectedAsync(s, hostTopic, force: true)).ToList();
                await WaitForAtLeastOneAsync(tasks, graceMsAfterFirst: 1500);
            }
        }

        private async Task WatchdogTickAsync()
        {
            if (_isDisposed || string.IsNullOrEmpty(_registeredHostId)) return;

            string topicReq = $"vibedesk/session/{_registeredHostId}/req";
            var slots = GetSlotsSnapshot();
            foreach (var slot in slots)
            {
                if (_isDisposed) return;
                if (!slot.IsConnected || !string.Equals(slot.SubscribedHostTopic, topicReq, StringComparison.Ordinal))
                {
                    _ = EnsureSlotConnectedAsync(slot, topicReq, force: false);
                }
            }

            await Task.CompletedTask;
        }

        private static Task SubscribeTopicAsync(IMqttClient client, string topic, CancellationToken ct)
        {
            var opts = new MqttClientSubscribeOptionsBuilder().WithTopicFilter(topic).Build();
            return client.SubscribeAsync(opts, ct);
        }

        private static Task UnsubscribeTopicAsync(IMqttClient client, string topic, CancellationToken ct)
        {
            var opts = new MqttClientUnsubscribeOptionsBuilder().WithTopicFilter(topic).Build();
            return client.UnsubscribeAsync(opts, ct);
        }

        private async Task<bool> EnsureSlotConnectedAsync(BrokerSlot slot, string? hostTopic, bool force)
        {
            if (_isDisposed) return false;

            bool lockTaken = false;
            try
            {
                await slot.Lock.WaitAsync();
                lockTaken = true;
            }
            catch (ObjectDisposedException)
            {
                return false;
            }

            try
            {
                if (_isDisposed) return false;

                if (slot.Client != null && slot.Client.IsConnected)
                {
                    if (hostTopic == null || string.Equals(slot.SubscribedHostTopic, hostTopic, StringComparison.Ordinal))
                    {
                        return true;
                    }

                    // Already connected; subscribe to the host topic with bounded timeout.
                    try
                    {
                        using var subCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                        await SubscribeTopicAsync(slot.Client, hostTopic, subCts.Token);
                        slot.SubscribedHostTopic = hostTopic;
                        OnLog?.Invoke($"Vibe ID зарегистрирован в глобальной сети ({slot.ActiveEndpointLabel}): {DeviceIdentity.FormatVibeId(_registeredHostId)}");
                        return true;
                    }
                    catch
                    {
                        // Subscription failed on this connection (half-dead broker/node); rotate below.
                        DisposeSlotClientInternal(slot);
                    }
                }

                if (!force && (DateTime.UtcNow < slot.NextAllowedConnectUtc || (DateTime.UtcNow - slot.LastConnectAttemptUtc) < TimeSpan.FromSeconds(3)))
                {
                    return false;
                }
                slot.LastConnectAttemptUtc = DateTime.UtcNow;

                foreach (var endpoint in slot.Endpoints)
                {
                    if (_isDisposed) return false;

                    var targets = await ResolveCandidateTargetsAsync(endpoint);
                    foreach (var (connectHost, label) in targets)
                    {
                        if (_isDisposed) return false;

                        long gen = Interlocked.Increment(ref slot.Generation);
                        var client = _factory.CreateMqttClient();
                        bool committed = false;

                        try
                        {
                            int attemptTimeoutSec = endpoint.Transport == BrokerTransport.Tcp ? 4 : 6;
                            var builder = new MqttClientOptionsBuilder()
                                .WithProtocolVersion(MqttProtocolVersion.V311)
                                .WithClientId($"VibeDesk_{Guid.NewGuid():N}")
                                .WithKeepAlivePeriod(TimeSpan.FromSeconds(15))
                                .WithCleanSession(true)
                                .WithTimeout(TimeSpan.FromSeconds(attemptTimeoutSec));

                            if (endpoint.Transport == BrokerTransport.WebSocketTls && !string.IsNullOrEmpty(endpoint.WebSocketUri))
                            {
                                builder = builder
                                    .WithWebSocketServer(ws => ws.WithUri(endpoint.WebSocketUri))
                                    .WithTlsOptions(tls => tls.UseTls());
                            }
                            else
                            {
                                builder = builder.WithTcpServer(connectHost, endpoint.Port);
                                if (endpoint.Transport == BrokerTransport.Tls)
                                {
                                    builder = builder.WithTlsOptions(tls =>
                                    {
                                        tls.UseTls();
                                        tls.WithTargetHost(endpoint.Host);
                                    });
                                }
                            }

                            var options = builder.Build();

                            client.ApplicationMessageReceivedAsync += e => HandleSlotMessageAsync(e);
                            client.DisconnectedAsync += e =>
                            {
                                if (_isDisposed || Interlocked.Read(ref slot.Generation) != gen)
                                    return Task.CompletedTask;

                                slot.SubscribedHostTopic = null;
                                if (committed)
                                {
                                    bool rapid = (DateTime.UtcNow - slot.ConnectedAtUtc).TotalSeconds < 60;
                                    int count = rapid ? ++slot.RapidDisconnectCount : (slot.RapidDisconnectCount = 0);
                                    int backoffSec = count switch
                                    {
                                        <= 1 => 2,
                                        2 => 6,
                                        3 => 15,
                                        _ => 30
                                    };
                                    slot.NextAllowedConnectUtc = DateTime.UtcNow.AddSeconds(backoffSec);

                                    // Suppress repetitive log spam when other broker slots remain connected
                                    if (count <= 2 || !IsConnected)
                                    {
                                        OnLog?.Invoke($"Соединение с брокером {endpoint.Host} ({e.Reason}) разорвано. Переподключение...");
                                    }
                                    ScheduleSlotReconnect(slot, backoffSec * 1000);
                                }
                                return Task.CompletedTask;
                            };

                            using var connCts = new CancellationTokenSource(TimeSpan.FromSeconds(attemptTimeoutSec + 1));
                            var res = await client.ConnectAsync(options, connCts.Token);
                            if (res.ResultCode != MqttClientConnectResultCode.Success)
                            {
                                SafeDisposeClient(client);
                                continue;
                            }

                            if (!string.IsNullOrEmpty(hostTopic))
                            {
                                using var subCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                                await SubscribeTopicAsync(client, hostTopic, subCts.Token);
                            }

                            DisposeSlotClientInternal(slot, incrementGeneration: false);
                            slot.Client = client;
                            slot.SubscribedHostTopic = hostTopic;
                            slot.ActiveEndpointLabel = label;
                            slot.ConnectedAtUtc = DateTime.UtcNow;
                            committed = true;

                            string modeLabel = endpoint.Transport switch
                            {
                                BrokerTransport.Tls => "TLS",
                                BrokerTransport.WebSocketTls => "WSS",
                                _ => "TCP"
                            };
                            if (slot.RapidDisconnectCount <= 2 || !GetSlotsSnapshot().Any(s => !ReferenceEquals(s, slot) && s.IsConnected))
                            {
                                OnLog?.Invoke($"Подключено к брокеру сигналов ({modeLabel}): {label}");
                                if (!string.IsNullOrEmpty(hostTopic) && !string.IsNullOrEmpty(_registeredHostId))
                                {
                                    OnLog?.Invoke($"Vibe ID зарегистрирован в глобальной сети ({endpoint.Host}): {DeviceIdentity.FormatVibeId(_registeredHostId)}");
                                }
                            }
                            return true;
                        }
                        catch (Exception ex)
                        {
                            if (!committed)
                            {
                                Interlocked.Increment(ref slot.Generation);
                                SafeDisposeClient(client);
                            }
                            OnLog?.Invoke($"Не удалось подключиться к {label}: {ex.Message}");
                        }
                    }
                }

                return false;
            }
            finally
            {
                if (lockTaken)
                {
                    try { slot.Lock.Release(); } catch { }
                }
            }
        }

        private static async Task<List<(string ConnectHost, string Label)>> ResolveCandidateTargetsAsync(BrokerEndpoint endpoint)
        {
            var list = new List<(string, string)>();
            if (endpoint.Transport == BrokerTransport.WebSocketTls)
            {
                list.Add((endpoint.Host, $"{endpoint.Host}:{endpoint.Port}"));
                return list;
            }

            try
            {
                using var dnsCts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                var addrs = await Dns.GetHostAddressesAsync(endpoint.Host, dnsCts.Token);
                var ipv4s = addrs
                    .Where(a => a.AddressFamily == AddressFamily.InterNetwork)
                    .Distinct()
                    .Take(2)
                    .ToList();

                foreach (var ip in ipv4s)
                {
                    list.Add((ip.ToString(), $"{endpoint.Host}:{endpoint.Port} [{ip}]"));
                }
            }
            catch
            {
                // Fall back to hostname resolution inside MQTTnet
            }

            if (list.Count == 0)
            {
                list.Add((endpoint.Host, $"{endpoint.Host}:{endpoint.Port}"));
            }

            return list;
        }

        private void ScheduleSlotReconnect(BrokerSlot slot, int delayMs = 2000)
        {
            if (_isDisposed || string.IsNullOrEmpty(_registeredHostId)) return;
            if (Interlocked.CompareExchange(ref slot.ReconnectScheduled, 1, 0) != 0) return;

            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(Math.Max(500, delayMs));
                    if (_isDisposed || string.IsNullOrEmpty(_registeredHostId)) return;
                    string topicReq = $"vibedesk/session/{_registeredHostId}/req";
                    await EnsureSlotConnectedAsync(slot, topicReq, force: false);
                }
                catch { }
                finally
                {
                    Interlocked.Exchange(ref slot.ReconnectScheduled, 0);
                }
            });
        }

        private void MarkSlotUnhealthy(BrokerSlot slot, IMqttClient failedClient)
        {
            _ = Task.Run(async () =>
            {
                bool taken = false;
                try
                {
                    await slot.Lock.WaitAsync(1000);
                    taken = true;
                    if (ReferenceEquals(slot.Client, failedClient))
                    {
                        DisposeSlotClientInternal(slot);
                    }
                }
                catch { }
                finally
                {
                    if (taken)
                    {
                        try { slot.Lock.Release(); } catch { }
                    }
                }

                if (!_isDisposed && !string.IsNullOrEmpty(_registeredHostId))
                {
                    string topicReq = $"vibedesk/session/{_registeredHostId}/req";
                    await EnsureSlotConnectedAsync(slot, topicReq, force: false);
                }
            });
        }

        private void DisposeSlotClient(BrokerSlot slot)
        {
            if (slot.Lock.Wait(250))
            {
                try
                {
                    DisposeSlotClientInternal(slot);
                }
                finally
                {
                    try { slot.Lock.Release(); } catch { }
                }
            }
            else
            {
                DisposeSlotClientInternal(slot);
            }
        }

        private static void DisposeSlotClientInternal(BrokerSlot slot, bool incrementGeneration = true)
        {
            if (incrementGeneration)
            {
                Interlocked.Increment(ref slot.Generation);
            }
            slot.SubscribedHostTopic = null;
            var client = slot.Client;
            slot.Client = null;
            SafeDisposeClient(client);
        }

        private static void SafeDisposeClient(IMqttClient? client)
        {
            if (client == null) return;
            Task.Run(() =>
            {
                try { client.Dispose(); } catch { }
            });
        }

        private async Task HandleSlotMessageAsync(MqttApplicationMessageReceivedEventArgs e)
        {
            string topic = e.ApplicationMessage.Topic ?? string.Empty;

            // 1. Pending outgoing client request response?
            if (_pendingResponses.TryGetValue(topic, out var responseCallback))
            {
                responseCallback(e);
            }

            // 2. Host incoming session request?
            string? registeredHostId = _registeredHostId;
            if (!string.IsNullOrEmpty(registeredHostId))
            {
                string topicReq = $"vibedesk/session/{registeredHostId}/req";
                if (string.Equals(topic, topicReq, StringComparison.Ordinal))
                {
                    await OnHostApplicationMessageReceived(e, registeredHostId);
                }
            }
        }

        private async Task OnHostApplicationMessageReceived(MqttApplicationMessageReceivedEventArgs e, string hostId)
        {
            try
            {
                string payload = Encoding.UTF8.GetString(e.ApplicationMessage.Payload.ToArray());
                var clientInfo = JsonSerializer.Deserialize<PeerEndpointInfo>(payload);
                if (clientInfo == null || _registeredHostCallback == null) return;

                if (_identity != null && !VerifyEndpointInfo(clientInfo))
                {
                    return; // Ignore unsigned, tampered, or stale signaling request
                }

                PeerEndpointInfo? hostInfo;
                if (!string.IsNullOrEmpty(clientInfo.RequestId))
                {
                    CleanupHostRequestCache();
                    string cacheKey = $"{hostId}|{clientInfo.RequestId}";
                    var lazyEntry = _hostRequestCache.GetOrAdd(cacheKey, _ =>
                        new Lazy<(DateTime CreatedUtc, Task<PeerEndpointInfo?> ResponseTask)>(
                            () => (DateTime.UtcNow, InvokeAndSignHostCallbackAsync(clientInfo)),
                            LazyThreadSafetyMode.ExecutionAndPublication));
                    hostInfo = await lazyEntry.Value.ResponseTask;
                }
                else
                {
                    hostInfo = await InvokeAndSignHostCallbackAsync(clientInfo);
                }

                if (hostInfo == null || string.IsNullOrEmpty(clientInfo.RequestId))
                {
                    return;
                }

                string responsePayload = JsonSerializer.Serialize(hostInfo);
                string specificTopicRes = $"vibedesk/session/{hostId}/res/{clientInfo.RequestId}";

                // Publish response across all currently connected broker slots so whichever broker
                // the client is listening on receives the answer immediately.
                var slots = GetSlotsSnapshot();
                var publishTasks = slots
                    .Select(s => s.Client)
                    .Where(c => c != null && c.IsConnected)
                    .Select(async c =>
                    {
                        try
                        {
                            using var pubCts = new CancellationTokenSource(TimeSpan.FromSeconds(4));
                            var msg = new MqttApplicationMessageBuilder()
                                .WithTopic(specificTopicRes)
                                .WithPayload(responsePayload)
                                .Build();
                            await c!.PublishAsync(msg, pubCts.Token);
                        }
                        catch { }
                    });

                await Task.WhenAll(publishTasks);
            }
            catch (Exception ex)
            {
                OnLog?.Invoke($"Ошибка обработки запроса пира: {ex.Message}");
            }
        }

        private async Task<PeerEndpointInfo?> InvokeAndSignHostCallbackAsync(PeerEndpointInfo clientInfo)
        {
            var cb = _registeredHostCallback;
            if (cb == null) return null;

            var hostInfo = await cb(clientInfo);
            if (hostInfo == null) return null;

            if (!string.IsNullOrEmpty(clientInfo.RequestId))
            {
                hostInfo.RequestId = clientInfo.RequestId;
            }

            if (_identity != null)
            {
                SignEndpointInfo(hostInfo, _identity);
            }

            return hostInfo;
        }

        private void CleanupHostRequestCache()
        {
            if (_hostRequestCache.Count <= 32) return;
            var cutoff = DateTime.UtcNow.AddSeconds(-30);
            foreach (var kv in _hostRequestCache)
            {
                if (kv.Value.IsValueCreated && kv.Value.Value.CreatedUtc < cutoff)
                {
                    _hostRequestCache.TryRemove(kv.Key, out _);
                }
            }
        }

        public async Task<PeerEndpointInfo?> RequestHostEndpointsAsync(string hostId, PeerEndpointInfo myClientInfo, int timeoutMs = 7000)
        {
            if (_isDisposed) return null;

            hostId = DeviceIdentity.NormalizeVibeId(hostId);
            if (string.IsNullOrEmpty(myClientInfo.RequestId))
            {
                byte[] reqRnd = new byte[8];
                RandomNumberGenerator.Fill(reqRnd);
                myClientInfo.RequestId = Convert.ToHexString(reqRnd);
            }
            string reqId = myClientInfo.RequestId;

            if (_identity != null)
            {
                SignEndpointInfo(myClientInfo, _identity);
            }

            string topicReq = $"vibedesk/session/{hostId}/req";
            string specificTopicRes = $"vibedesk/session/{hostId}/res/{reqId}";

            var tcs = new TaskCompletionSource<PeerEndpointInfo?>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var cts = new CancellationTokenSource(timeoutMs);
            using var reg = cts.Token.Register(() => tcs.TrySetResult(null));

            _pendingResponses[specificTopicRes] = e =>
            {
                try
                {
                    string payload = Encoding.UTF8.GetString(e.ApplicationMessage.Payload.ToArray());
                    var hostInfo = JsonSerializer.Deserialize<PeerEndpointInfo>(payload);
                    if (hostInfo != null && hostInfo.RequestId == reqId)
                    {
                        if (_identity != null && !VerifyEndpointInfo(hostInfo, hostId))
                        {
                            return; // Reject forged/MitM signaling response!
                        }
                        tcs.TrySetResult(hostInfo);
                    }
                }
                catch
                {
                    // Ignore malformed response
                }
            };

            var subscribedClients = new ConcurrentBag<IMqttClient>();
            try
            {
                string payload = JsonSerializer.Serialize(myClientInfo);
                var slots = GetSlotsSnapshot();

                // Connect any disconnected slots in parallel if none are connected yet, or top up disconnected ones in background.
                var connectedSlots = slots.Where(s => s.IsConnected).ToList();
                if (connectedSlots.Count == 0)
                {
                    await ConnectBrokerAsync();
                    connectedSlots = slots.Where(s => s.IsConnected).ToList();
                }
                else
                {
                    // Also reconnect disconnected slots in the background so failover is ready
                    foreach (var s in slots.Where(s => !s.IsConnected))
                    {
                        string? hostTopic = string.IsNullOrEmpty(_registeredHostId) ? null : $"vibedesk/session/{_registeredHostId}/req";
                        _ = EnsureSlotConnectedAsync(s, hostTopic, force: false);
                    }
                }

                if (connectedSlots.Count == 0)
                {
                    return null;
                }

                async Task QuerySlotAsync(BrokerSlot slot)
                {
                    var client = slot.Client;
                    if (client == null || !client.IsConnected) return;

                    try
                    {
                        using var opCts = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
                        opCts.CancelAfter(Math.Min(timeoutMs, 4500));

                        await SubscribeTopicAsync(client, specificTopicRes, opCts.Token);
                        subscribedClients.Add(client);

                        var message = new MqttApplicationMessageBuilder()
                            .WithTopic(topicReq)
                            .WithPayload(payload)
                            .Build();

                        await client.PublishAsync(message, opCts.Token);
                    }
                    catch
                    {
                        MarkSlotUnhealthy(slot, client);
                    }
                }

                // Send request across all connected broker clusters simultaneously
                var sendTask = Task.WhenAll(connectedSlots.Select(QuerySlotAsync));

                // Wait for either the first valid response or timeout (never propagate MQTT transport exceptions)
                var completed = await Task.WhenAny(tcs.Task, sendTask);
                if (completed == sendTask && !tcs.Task.IsCompleted)
                {
                    // If all initial sends failed because sockets dropped, try reconnecting remaining slots once if time remains
                    if (subscribedClients.IsEmpty && !cts.IsCancellationRequested)
                    {
                        await ConnectBrokerAsync();
                        var retrySlots = slots.Where(s => s.IsConnected).ToList();
                        if (retrySlots.Count > 0)
                        {
                            await Task.WhenAll(retrySlots.Select(QuerySlotAsync));
                        }
                    }
                }

                return await tcs.Task;
            }
            catch
            {
                return null;
            }
            finally
            {
                _pendingResponses.TryRemove(specificTopicRes, out _);
                foreach (var c in subscribedClients)
                {
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            if (c.IsConnected)
                            {
                                using var unsubCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                                await UnsubscribeTopicAsync(c, specificTopicRes, unsubCts.Token);
                            }
                        }
                        catch { }
                    });
                }
            }
        }

        public void Dispose()
        {
            _isDisposed = true;
            try
            {
                _watchdogTimer?.Dispose();
                var slots = GetSlotsSnapshot();
                foreach (var slot in slots)
                {
                    DisposeSlotClient(slot);
                    try { slot.Lock.Dispose(); } catch { }
                }
            }
            catch { }
        }
    }
}
