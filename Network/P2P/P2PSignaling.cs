using System;
using System.Buffers;
using System.Collections.Generic;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MQTTnet;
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

        // Cryptographic authentication fields for MQTT signaling
        public string IdentityPublicKeyBase64 { get; set; } = string.Empty;
        public long TimestampUnix { get; set; }
        public string Nonce { get; set; } = string.Empty;
        public string SignatureBase64 { get; set; } = string.Empty;
    }

    public class P2PSignaling : IDisposable
    {
        private static readonly (string Host, int Port, bool UseTls)[] DefaultBrokers = new[]
        {
            ("broker.emqx.io", 8883, true),
            ("broker.hivemq.com", 8883, true)
        };

        private (string Host, int Port, bool UseTls)? _customBroker;
        private readonly DeviceIdentity? _identity;

        private IMqttClient? _mqttClient;
        private readonly MqttClientFactory _factory = new();
        private readonly SemaphoreSlim _connectLock = new(1, 1);
        private readonly Timer _watchdogTimer;
        private bool _isDisposed = false;

        private string? _registeredHostId;
        private Func<PeerEndpointInfo, Task<PeerEndpointInfo?>>? _registeredHostCallback;
        private string? _activeBrokerHost;

        public event Action<string>? OnLog;
        public bool IsConnected => _mqttClient != null && _mqttClient.IsConnected;

        public P2PSignaling(DeviceIdentity? identity = null)
        {
            _identity = identity;
            _watchdogTimer = new Timer(async _ =>
            {
                if (_isDisposed) return;
                if (!string.IsNullOrEmpty(_registeredHostId) && (_mqttClient == null || !_mqttClient.IsConnected))
                {
                    await ReRegisterAsync();
                }
            }, null, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10));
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
        }

        public static string BuildCanonicalPayload(PeerEndpointInfo info)
        {
            return $"{DeviceIdentity.NormalizeVibeId(info.DeviceId)}|{info.RequestId}|{info.IsProbe}|{info.PublicIp}|{info.PublicPort}|{info.PhysicalPublicIp}|{info.PhysicalPublicPort}|{info.LocalIp}|{info.LocalPort}|{info.TimestampUnix}|{info.Nonce}";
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

        private IEnumerable<(string Host, int Port, bool UseTls)> GetBrokers()
        {
            if (_customBroker != null)
                yield return _customBroker.Value;

            foreach (var b in DefaultBrokers)
                yield return b;
        }

        public async Task<bool> ConnectBrokerAsync()
        {
            if (_mqttClient != null && _mqttClient.IsConnected)
            {
                return true;
            }

            await _connectLock.WaitAsync();
            try
            {
                if (_mqttClient != null && _mqttClient.IsConnected)
                {
                    return true;
                }

                foreach (var (host, port, useTls) in GetBrokers())
                {
                    try
                    {
                        _mqttClient?.Dispose();
                        _mqttClient = _factory.CreateMqttClient();

                        var builder = new MqttClientOptionsBuilder()
                            .WithTcpServer(host, port)
                            .WithClientId($"VibeDesk_{Guid.NewGuid():N}")
                            .WithKeepAlivePeriod(TimeSpan.FromSeconds(15))
                            .WithCleanSession(true)
                            .WithTimeout(TimeSpan.FromSeconds(8));

                        if (useTls)
                        {
                            builder = builder.WithTlsOptions(tls => tls.UseTls());
                        }

                        var options = builder.Build();

                        _mqttClient.DisconnectedAsync += async e =>
                        {
                            if (_isDisposed) return;
                            OnLog?.Invoke($"[Signaling] Соединение с брокером {host} разорвано ({e.Reason}). Переподключение...");
                            await Task.Delay(2000);
                            if (!_isDisposed && !string.IsNullOrEmpty(_registeredHostId) && _registeredHostCallback != null)
                            {
                                await ReRegisterAsync();
                            }
                        };

                        var res = await _mqttClient.ConnectAsync(options);
                        if (res.ResultCode == MqttClientConnectResultCode.Success)
                        {
                            _activeBrokerHost = host;
                            OnLog?.Invoke($"Подключено к защищённому брокеру сигналов ({(useTls ? "TLS" : "TCP")}): {host}:{port}");
                            return true;
                        }
                    }
                    catch (Exception ex)
                    {
                        OnLog?.Invoke($"Не удалось подключиться к {host}:{port}: {ex.Message}");
                    }
                }

                return false;
            }
            finally
            {
                _connectLock.Release();
            }
        }

        private async Task ReRegisterAsync()
        {
            if (_isDisposed) return;
            try
            {
                if (await ConnectBrokerAsync() && !string.IsNullOrEmpty(_registeredHostId) && _registeredHostCallback != null)
                {
                    await RegisterHostAsync(_registeredHostId, _registeredHostCallback);
                }
            }
            catch { }
        }

        public async Task RegisterHostAsync(string hostId, Func<PeerEndpointInfo, Task<PeerEndpointInfo?>> onClientRequest)
        {
            hostId = DeviceIdentity.NormalizeVibeId(hostId);
            _registeredHostId = hostId;
            _registeredHostCallback = onClientRequest;

            if (!await ConnectBrokerAsync()) return;

            string topicReq = $"vibedesk/session/{hostId}/req";

            _mqttClient!.ApplicationMessageReceivedAsync -= OnHostApplicationMessageReceived;
            _mqttClient!.ApplicationMessageReceivedAsync += OnHostApplicationMessageReceived;

            await _mqttClient.SubscribeAsync(topicReq);
            OnLog?.Invoke($"Vibe ID зарегистрирован в глобальной сети ({_activeBrokerHost}): {DeviceIdentity.FormatVibeId(hostId)}");
        }

        private async Task OnHostApplicationMessageReceived(MqttApplicationMessageReceivedEventArgs e)
        {
            if (string.IsNullOrEmpty(_registeredHostId)) return;
            string topicReq = $"vibedesk/session/{_registeredHostId}/req";
            if (e.ApplicationMessage.Topic == topicReq)
            {
                try
                {
                    string payload = Encoding.UTF8.GetString(e.ApplicationMessage.Payload.ToArray());
                    var clientInfo = JsonSerializer.Deserialize<PeerEndpointInfo>(payload);
                    if (clientInfo != null && _registeredHostCallback != null)
                    {
                        if (_identity != null && !VerifyEndpointInfo(clientInfo))
                        {
                            return; // Ignore unsigned, tampered, or stale signaling request
                        }

                        var hostInfo = await _registeredHostCallback(clientInfo);
                        if (hostInfo == null)
                        {
                            return; // Ignored (e.g. anonymous IsProbe or rate-limited)
                        }

                        if (!string.IsNullOrEmpty(clientInfo.RequestId))
                        {
                            hostInfo.RequestId = clientInfo.RequestId;
                        }

                        if (_identity != null)
                        {
                            SignEndpointInfo(hostInfo, _identity);
                        }

                        string responsePayload = JsonSerializer.Serialize(hostInfo);

                        if (!string.IsNullOrEmpty(clientInfo.RequestId))
                        {
                            string specificTopicRes = $"vibedesk/session/{_registeredHostId}/res/{clientInfo.RequestId}";
                            var specificMsg = new MqttApplicationMessageBuilder()
                                .WithTopic(specificTopicRes)
                                .WithPayload(responsePayload)
                                .Build();
                            await _mqttClient!.PublishAsync(specificMsg);
                        }
                    }
                }
                catch (Exception ex)
                {
                    OnLog?.Invoke($"Ошибка обработки запроса пира: {ex.Message}");
                }
            }
        }

        public async Task<PeerEndpointInfo?> RequestHostEndpointsAsync(string hostId, PeerEndpointInfo myClientInfo, int timeoutMs = 7000)
        {
            if (!await ConnectBrokerAsync()) return null;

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
            cts.Token.Register(() => tcs.TrySetResult(null));

            Task MessageHandler(MqttApplicationMessageReceivedEventArgs e)
            {
                if (e.ApplicationMessage.Topic == specificTopicRes)
                {
                    try
                    {
                        string payload = Encoding.UTF8.GetString(e.ApplicationMessage.Payload.ToArray());
                        var hostInfo = JsonSerializer.Deserialize<PeerEndpointInfo>(payload);
                        if (hostInfo != null && hostInfo.RequestId == reqId)
                        {
                            if (_identity != null && !VerifyEndpointInfo(hostInfo, hostId))
                            {
                                return Task.CompletedTask; // Reject forged/MitM signaling response!
                            }
                            tcs.TrySetResult(hostInfo);
                        }
                    }
                    catch
                    {
                        // Ignore malformed response
                    }
                }
                return Task.CompletedTask;
            }

            _mqttClient!.ApplicationMessageReceivedAsync += MessageHandler;

            try
            {
                await _mqttClient.SubscribeAsync(specificTopicRes);

                string payload = JsonSerializer.Serialize(myClientInfo);
                var message = new MqttApplicationMessageBuilder()
                    .WithTopic(topicReq)
                    .WithPayload(payload)
                    .Build();

                await _mqttClient.PublishAsync(message);
                return await tcs.Task;
            }
            finally
            {
                _mqttClient.ApplicationMessageReceivedAsync -= MessageHandler;
                try
                {
                    await _mqttClient.UnsubscribeAsync(specificTopicRes);
                }
                catch { }
            }
        }

        public void Dispose()
        {
            _isDisposed = true;
            try
            {
                _watchdogTimer?.Dispose();
                _connectLock.Dispose();
                var client = _mqttClient;
                _mqttClient = null;
                if (client != null)
                {
                    Task.Run(() =>
                    {
                        try { client.Dispose(); } catch { }
                    });
                }
            }
            catch { }
        }
    }
}
