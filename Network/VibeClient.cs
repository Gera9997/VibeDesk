using System;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using LiteNetLib;
using LiteNetLib.Utils;
using VibeDesk.Audio;
using VibeDesk.Input;
using VibeDesk.Network.P2P;
using VibeDesk.Network.Protocol;
using VibeDesk.Security;

namespace VibeDesk.Network
{
    public sealed class ClientAuthOutcome
    {
        public bool Success { get; init; }
        public AuthStatus Status { get; init; }
        public bool ViewOnly { get; init; }
        public int RetryAfterSeconds { get; init; }
        public string? ErrorMessage { get; init; }
    }

    public class VibeClient : IDisposable
    {
        private readonly DeviceIdentity _identity;
        private readonly EventBasedNetListener _listener;
        private readonly NetManager _netClient;
        private readonly StunPacketLayer _stunLayer;
        private readonly ActiveStunTracker _stunTracker = new();
        private readonly System.Collections.Concurrent.ConcurrentDictionary<NetPeer, byte> _racePeers = new();
        private volatile bool _connectRaceActive;
        private int _raceConnectedFlag;
        private TaskCompletionSource<bool>? _connectRaceTcs;
        private readonly FrameReassembler _reassembler;
        private NetPeer? _serverPeer;
        private AudioPlaybackManager? _audioPlayback;
        private volatile bool _isAudioEnabled = true;

        private EphemeralKeyPair? _ephemeralKeyPair;
        private byte[]? _clientNonce;
        private byte[]? _serverNonce;
        private SessionCrypto? _sessionCrypto;
        private volatile bool _isAuthenticated;
        private volatile bool _isViewOnly;
        private TaskCompletionSource<bool>? _handshakeTcs;
        private TaskCompletionSource<ClientAuthOutcome>? _authTcs;

        private Thread? _pollThread;
        private volatile bool _isRunning = false;

        private long _lastPingSendTicks = 0;
        private readonly Stopwatch _pingStopwatch = new();
        private readonly Stopwatch _fpsStopwatch = Stopwatch.StartNew();
        private int _framesThisSecond = 0;
        private long _bytesReceivedThisSecond = 0;

        public event Action<string>? OnStatusChanged;
        public event Action? OnConnected;
        public event Action? OnDisconnected;
        public event Action<byte[]>? OnFrameReceived;
        public event Action<AssembledStripe>? OnStripeReady;
        public event Action<int, int, byte, byte>? OnScreenInfoReceived;
        public event Action<string>? OnClipboardReceived;
        public event Action<IPEndPoint>? OnPunchReceived;
        public event Action<IPEndPoint>? OnPunchAckReceived;
        public event Action<bool, int, int, int, int>? OnCursorPositionReceived;
        public event Action<string>? OnHandshakeCompleted;
        public event Action<bool>? OnAuthenticated;
        public event Action<AuthStatus, int>? OnAuthFailed;
        public event Action<string>? OnMitmWarning;

        public const int DefaultClientPort = 15891;
        public bool IsConnected => _serverPeer != null && _serverPeer.ConnectionState == ConnectionState.Connected;
        public bool IsAuthenticated => IsConnected && _isAuthenticated && _sessionCrypto != null;
        public bool IsViewOnly => _isViewOnly;
        public string? ExpectedHostVibeId { get; set; }
        public byte[]? HostPublicKey { get; private set; }
        public string SasDisplay => _sessionCrypto?.SasDisplay ?? string.Empty;
        public DeviceIdentity Identity => _identity;

        public int PingMs { get; private set; }
        public int CurrentFps { get; private set; }
        public double IncomingKbps { get; private set; }
        public int RemoteWidth { get; private set; } = 1920;
        public int RemoteHeight { get; private set; } = 1080;
        public int RemoteMonitorCount { get; private set; } = 1;
        public int RemoteActiveMonitorIndex { get; private set; } = 0;

        public NetManager RawNetManager => _netClient;
        public int LocalPort => _netClient.LocalPort;
        public int InterfaceIndex { get; set; } = -1;
        public bool AllowReverseConnect { get; set; } = true;
        public IPEndPoint? DiscoveredStunEndPoint => _stunTracker.DiscoveredEndPoint;
        public StunNatReport? LatestNatReport => _stunTracker.LatestReport;

        public async Task<IPEndPoint?> QueryStunOverActiveSocketAsync(int timeoutMs = 1500)
        {
            var report = await QueryStunReportOverActiveSocketAsync(timeoutMs, waitForMultiple: false);
            return report.PrimaryEndPoint;
        }

        public async Task<StunNatReport> QueryStunReportOverActiveSocketAsync(int timeoutMs = 1500, bool waitForMultiple = false)
        {
            if (!_netClient.IsRunning)
            {
                Start();
            }
            return await _stunTracker.QueryAsync(RawNetManager, timeoutMs, waitForMultiple);
        }

        public void UpdateInterfaceIndex(int ifIndex)
        {
            InterfaceIndex = ifIndex;
            if (_netClient.IsRunning)
            {
                StunResolver.ApplySocketOptions(_netClient, ifIndex);
            }
        }

        public VibeClient(DeviceIdentity? identity = null)
        {
            _identity = identity ?? DeviceIdentity.GenerateNew();
            _listener = new EventBasedNetListener();
            _stunLayer = new StunPacketLayer(_stunTracker.HandleStunPacket);
            _netClient = new NetManager(_listener, _stunLayer)
            {
                AutoRecycle = true,
                IPv6Enabled = true,
                UnsyncedEvents = true,
                DisconnectTimeout = 20000,
                UnconnectedMessagesEnabled = true,
                UpdateTime = 5
            };

            _listener.NetworkReceiveUnconnectedEvent += (rawPoint, reader, messageType) =>
            {
                try
                {
                    var point = StunResolver.NormalizeEndPoint(rawPoint);

                    if (point.Port == 19302 || point.Port == 3478)
                    {
                        _stunTracker.HandleStunPacket(point, reader.GetRemainingBytes());
                        return;
                    }

                    if (reader.AvailableBytes >= 1)
                    {
                        byte firstByte = reader.PeekByte();
                        if (firstByte == (byte)PacketType.VibePunchAck)
                        {
                            reader.GetByte();
                            int idLen = reader.AvailableBytes > 0 ? reader.GetByte() : 0;
                            string id = idLen > 0 && reader.AvailableBytes >= idLen ? Encoding.UTF8.GetString(reader.GetRemainingBytes()) : "";
                            OnStatusChanged?.Invoke($"✅ Получен Punch-ACK от хоста: {point}");
                            OnPunchAckReceived?.Invoke(point);
                            OnPunchReceived?.Invoke(point);
                            return;
                        }

                        if (firstByte == (byte)PacketType.VibePunch)
                        {
                            reader.GetByte();
                            OnStatusChanged?.Invoke($"🥊 Получен UDP-пакет (Punch) от: {point}");
                            OnPunchReceived?.Invoke(point);
                            return;
                        }
                    }

                    byte[] data = reader.GetRemainingBytes();
                    string msg = Encoding.UTF8.GetString(data);
                    if (msg.StartsWith("VIBE_PUNCH"))
                    {
                        OnStatusChanged?.Invoke($"Получен UDP-пакет (Punch) от: {point}");
                        OnPunchReceived?.Invoke(point);
                    }
                }
                catch { }
            };

            _listener.ConnectionRequestEvent += request =>
            {
                if (AllowReverseConnect && (_connectRaceActive || _serverPeer == null))
                {
                    var peer = request.AcceptIfKey(VibeHost.ConnectionKey);
                    if (peer != null && _connectRaceActive)
                    {
                        _racePeers[peer] = 1;
                    }
                    return;
                }
                request.Reject();
            };

            _reassembler = new FrameReassembler();
            _reassembler.OnPliNeeded += SendPli;
            _reassembler.OnStripeReady += stripe => OnStripeReady?.Invoke(stripe);
            _reassembler.OnSendNackRequested += (frameId, missing) => SendVideoNack(frameId, missing);
            _reassembler.OnFrameReadyWithId += (frameId, frameBytes) =>
            {
                _framesThisSecond++;
                if (_serverPeer != null && _serverPeer.ConnectionState == ConnectionState.Connected)
                {
                    _serverPeer.Send(PacketBuilder.CreateFrameAck(frameId), DeliveryMethod.Unreliable);
                }
                OnFrameReceived?.Invoke(frameBytes);
            };

            _listener.PeerConnectedEvent += peer =>
            {
                if (_connectRaceActive && Interlocked.CompareExchange(ref _raceConnectedFlag, 1, 0) != 0)
                {
                    try { _netClient.DisconnectPeerForce(peer); } catch { }
                    return;
                }

                _connectRaceActive = false;
                _serverPeer = peer;

                foreach (var other in _racePeers.Keys)
                {
                    if (!ReferenceEquals(other, peer))
                    {
                        try { _netClient.DisconnectPeerForce(other); } catch { }
                    }
                }
                _racePeers.Clear();
                _connectRaceTcs?.TrySetResult(true);

                ResetCryptoState();
                _handshakeTcs ??= new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

                // Initiate X25519 + Ed25519 handshake immediately
                _ephemeralKeyPair = EphemeralKeyPair.Generate();
                _clientNonce = new byte[32];
                RandomNumberGenerator.Fill(_clientNonce);

                byte[] hello = PacketBuilder.CreateHandshakeClientHello(
                    _ephemeralKeyPair.PublicKeyBytes,
                    _clientNonce,
                    _identity.PublicKeyBytes);
                peer.Send(hello, DeliveryMethod.ReliableOrdered);

                OnStatusChanged?.Invoke($"Подключено к хосту: {StunResolver.NormalizeAddress(peer.Address)}:{peer.Port}. Выполняется X25519 рукопожатие...");
                OnConnected?.Invoke();

                Task.Run(() =>
                {
                    try
                    {
                        var playback = new AudioPlaybackManager();
                        if (playback.Start())
                        {
                            _audioPlayback = playback;
                        }
                        else
                        {
                            playback.Dispose();
                        }
                    }
                    catch { }
                });
            };

            _listener.PeerDisconnectedEvent += (peer, info) =>
            {
                _racePeers.TryRemove(peer, out _);

                if (_connectRaceActive && _serverPeer == null)
                {
                    if (_racePeers.IsEmpty)
                    {
                        _connectRaceActive = false;
                        _connectRaceTcs?.TrySetResult(false);
                    }
                    return;
                }

                if (_serverPeer != null && !ReferenceEquals(_serverPeer, peer))
                {
                    return;
                }

                _serverPeer = null;
                _connectRaceTcs?.TrySetResult(false);
                ResetCryptoState();
                _handshakeTcs?.TrySetResult(false);
                _authTcs?.TrySetResult(new ClientAuthOutcome { Success = false, Status = AuthStatus.Rejected, ErrorMessage = $"Отключено от хоста: {info.Reason}" });
                try
                {
                    _audioPlayback?.Stop();
                    _audioPlayback?.Dispose();
                    _audioPlayback = null;
                }
                catch { }
                if (_suppressDisconnectEvent || info.Reason == DisconnectReason.DisconnectPeerCalled)
                {
                    return;
                }
                OnStatusChanged?.Invoke($"Отключено от хоста: {info.Reason}");
                OnDisconnected?.Invoke();
            };

            _listener.NetworkReceiveEvent += (peer, reader, channel, deliveryMethod) =>
            {
                if (_serverPeer != null && !ReferenceEquals(_serverPeer, peer)) return;
                _bytesReceivedThisSecond += reader.AvailableBytes;
                ProcessIncomingPacket(peer, reader);
            };
        }

        public bool Start(int preferredPort = DefaultClientPort, string bindIp = "")
        {
            if (_netClient.IsRunning) return true;

            IPAddress? localAddr = null;
            if (!string.IsNullOrEmpty(bindIp) && IPAddress.TryParse(bindIp, out var parsed) && !IPAddress.IsLoopback(parsed))
            {
                localAddr = parsed;
            }

            // 1. Specific bind IP (only when explicitly requested)
            if (localAddr != null)
            {
                _netClient.IPv6Enabled = false;
                if (preferredPort > 0 && _netClient.Start(localAddr, IPAddress.IPv6None, preferredPort))
                {
                    StartPollThread();
                    return true;
                }
                if (_netClient.Start(localAddr, IPAddress.IPv6None, 0))
                {
                    StartPollThread();
                    return true;
                }
            }

            // 2. Dual-stack (0.0.0.0 + [::]) on preferred port, then ephemeral port
            _netClient.IPv6Enabled = true;
            if (preferredPort > 0 && _netClient.Start(IPAddress.Any, IPAddress.IPv6Any, preferredPort))
            {
                StartPollThread();
                return true;
            }
            if (_netClient.Start(IPAddress.Any, IPAddress.IPv6Any, 0))
            {
                StartPollThread();
                return true;
            }

            // 3. IPv4-only fallback on all interfaces
            _netClient.IPv6Enabled = false;
            if (preferredPort > 0 && _netClient.Start(preferredPort))
            {
                StartPollThread();
                return true;
            }
            if (_netClient.Start())
            {
                StartPollThread();
                return true;
            }

            OnStatusChanged?.Invoke("Не удалось запустить клиентский сетевой модуль.");
            return false;
        }

        private void StartPollThread()
        {
            if (_pollThread != null && _pollThread.IsAlive) return;

            StunResolver.ApplySocketOptions(_netClient, InterfaceIndex);
            _isRunning = true;
            _pollThread = new Thread(ClientPollLoop)
            {
                IsBackground = true,
                Name = "VibeDesk_ClientPollThread"
            };
            _pollThread.Start();
        }

        private volatile bool _suppressDisconnectEvent = false;

        public void ResetPeer()
        {
            _connectRaceActive = false;
            _raceConnectedFlag = 0;

            foreach (var p in _racePeers.Keys)
            {
                try { _netClient.DisconnectPeerForce(p); } catch { }
            }
            _racePeers.Clear();

            if (_serverPeer != null)
            {
                _suppressDisconnectEvent = true;
                try
                {
                    _serverPeer.Disconnect();
                    _serverPeer = null;
                }
                catch { }
                finally
                {
                    _suppressDisconnectEvent = false;
                }
            }
        }

        public bool Connect(string host, int port)
        {
            if (!_netClient.IsRunning)
            {
                if (!Start())
                {
                    return false;
                }
            }

            ResetPeer();
            _connectRaceTcs = null;
            _handshakeTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            StartPollThread();

            OnStatusChanged?.Invoke($"Подключение к {host}:{port}...");
            _serverPeer = _netClient.Connect(host, port, VibeHost.ConnectionKey);
            return _serverPeer != null;
        }

        public bool Connect(IPEndPoint endPoint)
        {
            return Connect(endPoint.Address.ToString(), endPoint.Port);
        }

        public async Task<bool> ConnectParallelAsync(System.Collections.Generic.IReadOnlyList<IPEndPoint> targets, int timeoutMs, CancellationToken ct = default)
        {
            if (targets == null || targets.Count == 0) return false;

            if (!_netClient.IsRunning && !Start())
            {
                return false;
            }

            ResetPeer();
            _connectRaceActive = true;
            _raceConnectedFlag = 0;
            var raceTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _connectRaceTcs = raceTcs;
            _handshakeTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            StartPollThread();

            var seen = new System.Collections.Generic.HashSet<IPEndPoint>();
            foreach (var ep in targets)
            {
                TryStartRaceTarget(ep, seen);
            }

            if (_racePeers.IsEmpty)
            {
                _connectRaceActive = false;
                return false;
            }

            try
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
                linked.CancelAfter(timeoutMs);
                var delayTask = Task.Delay(Timeout.Infinite, linked.Token);
                var completed = await Task.WhenAny(raceTcs.Task, delayTask);
                return completed == raceTcs.Task && raceTcs.Task.Result;
            }
            catch
            {
                return IsConnected;
            }
            finally
            {
                _connectRaceActive = false;
                if (!IsConnected)
                {
                    foreach (var p in _racePeers.Keys)
                    {
                        try { _netClient.DisconnectPeerForce(p); } catch { }
                    }
                    _racePeers.Clear();
                }
            }
        }

        public void TryAddParallelTarget(IPEndPoint target)
        {
            if (!_connectRaceActive || _raceConnectedFlag != 0 || !_netClient.IsRunning) return;
            TryStartRaceTarget(target, null);
        }

        private void TryStartRaceTarget(IPEndPoint target, System.Collections.Generic.HashSet<IPEndPoint>? seen)
        {
            var norm = StunResolver.NormalizeEndPoint(target);
            if (norm.Port <= 0 || norm.Port > 65535) return;
            if (norm.AddressFamily == AddressFamily.InterNetworkV6 && !_netClient.IPv6Enabled) return;
            if (seen != null && !seen.Add(norm)) return;

            foreach (var existing in _racePeers.Keys)
            {
                if (StunResolver.NormalizeAddress(existing.Address).Equals(norm.Address) && existing.Port == norm.Port)
                {
                    return;
                }
            }

            try
            {
                var peer = _netClient.Connect(norm, VibeHost.ConnectionKey);
                if (peer != null)
                {
                    _racePeers[peer] = 1;
                }
            }
            catch { }
        }

        public void PunchNat(IPEndPoint target)
        {
            if (!_netClient.IsRunning)
            {
                if (!Start()) return;
            }

            _handshakeTcs ??= new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            Punch(target);
        }

        public void Disconnect()
        {
            if (_serverPeer != null)
            {
                try
                {
                    _serverPeer.Disconnect();
                    // Flush disconnect packet over UDP to host immediately
                    for (int i = 0; i < 5; i++)
                    {
                        _netClient.PollEvents();
                        _netClient.TriggerUpdate();
                        Thread.Sleep(15);
                    }
                }
                catch { }
            }
            _isRunning = false;
            _pollThread?.Join(300);
            try
            {
                _audioPlayback?.Stop();
                _audioPlayback?.Dispose();
                _audioPlayback = null;
            }
            catch { }
            _netClient.Stop();
            _serverPeer = null;
            OnStatusChanged?.Invoke("Клиент отключен.");
        }

        private void ResetCryptoState()
        {
            _isAuthenticated = false;
            _isViewOnly = false;
            _ephemeralKeyPair = null;
            _clientNonce = null;
            _serverNonce = null;
            HostPublicKey = null;
            _sessionCrypto?.Dispose();
            _sessionCrypto = null;
        }

        public async Task<bool> WaitForHandshakeAsync(int timeoutMs = 5000)
        {
            if (_sessionCrypto != null) return true;
            var tcs = _handshakeTcs;
            if (tcs == null) return false;
            var completed = await Task.WhenAny(tcs.Task, Task.Delay(timeoutMs));
            return completed == tcs.Task && tcs.Task.Result;
        }

        public async Task<ClientAuthOutcome> AuthenticateAsync(AuthMode mode, string? password = null, int timeoutMs = 35000)
        {
            var peer = _serverPeer;
            var crypto = _sessionCrypto;
            if (peer == null || peer.ConnectionState != ConnectionState.Connected || crypto == null || _serverNonce == null || _clientNonce == null)
            {
                return new ClientAuthOutcome { Success = false, Status = AuthStatus.Rejected, ErrorMessage = "Защищённый канал не установлен." };
            }

            var tcs = new TaskCompletionSource<ClientAuthOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
            _authTcs = tcs;

            byte[] prefix = Encoding.UTF8.GetBytes("VibeDesk-Auth-v1");
            byte[] authMsg = new byte[prefix.Length + 32 + 32];
            prefix.CopyTo(authMsg.AsSpan(0));
            _serverNonce.CopyTo(authMsg.AsSpan(prefix.Length));
            _clientNonce.CopyTo(authMsg.AsSpan(prefix.Length + 32));
            byte[] sig = _identity.Sign(authMsg);

            byte[] req = PacketBuilder.CreateAuthRequest(mode, password, sig);
            SendEncrypted(req, DeliveryMethod.ReliableOrdered, isReliable: true);

            var completed = await Task.WhenAny(tcs.Task, Task.Delay(timeoutMs));
            if (completed != tcs.Task)
            {
                return new ClientAuthOutcome { Success = false, Status = AuthStatus.Timeout, ErrorMessage = "Превышено время ожидания подтверждения от хоста." };
            }

            return await tcs.Task;
        }

        private void SendEncrypted(ReadOnlySpan<byte> plaintext, DeliveryMethod deliveryMethod, bool isReliable)
        {
            var peer = _serverPeer;
            var crypto = _sessionCrypto;
            if (peer == null || peer.ConnectionState != ConnectionState.Connected || crypto == null) return;
            try
            {
                byte[] encrypted = crypto.Encrypt(plaintext, isReliable);
                peer.Send(encrypted, deliveryMethod);
            }
            catch { }
        }

        private void ClientPollLoop()
        {
            while (_isRunning)
            {
                try
                {
                    _netClient.PollEvents();

                    long nowMs = Stopwatch.GetTimestamp() * 1000L / Stopwatch.Frequency;
                    _reassembler.CheckPendingNacksAndTimeouts(nowMs);

                    if (_fpsStopwatch.ElapsedMilliseconds >= 1000)
                    {
                        CurrentFps = _framesThisSecond;
                        IncomingKbps = (_bytesReceivedThisSecond * 8.0) / 1024.0;
                        _framesThisSecond = 0;
                        _bytesReceivedThisSecond = 0;
                        _fpsStopwatch.Restart();

                        // Send periodic encrypted ping every 1 second once authenticated
                        if (IsAuthenticated)
                        {
                            _lastPingSendTicks = Stopwatch.GetTimestamp();
                            SendEncrypted(PacketBuilder.CreatePing(_lastPingSendTicks), DeliveryMethod.Unreliable, isReliable: false);
                        }
                    }
                }
                catch { }

                Thread.Sleep(5);
            }
        }

        private void ProcessIncomingPacket(NetPeer peer, NetPacketReader reader)
        {
            if (reader.AvailableBytes < 1) return;
            byte firstByte = reader.PeekByte();

            // 1. HandshakeServerHello (only accepted before _sessionCrypto is derived)
            if (_sessionCrypto == null)
            {
                if (firstByte != (byte)PacketType.HandshakeServerHello) return;
                reader.GetByte();
                HandleServerHello(peer, reader);
                return;
            }

            // 2. All post-handshake packets MUST arrive in EncryptedEnvelope
            if (firstByte != (byte)PacketType.EncryptedEnvelope) return;
            byte[] envelopeBytes = reader.GetRemainingBytes();
            if (!_sessionCrypto.TryDecrypt(envelopeBytes, out byte[] plaintext) || plaintext.Length < 1)
                return;

            var innerReader = new NetDataReader(plaintext);
            var packetType = (PacketType)innerReader.GetByte();

            if (packetType == PacketType.AuthResult)
            {
                if (innerReader.AvailableBytes >= 6)
                {
                    var status = (AuthStatus)innerReader.GetByte();
                    bool viewOnly = innerReader.GetByte() == 1;
                    int retrySec = innerReader.GetInt();

                    if (status == AuthStatus.Approved)
                    {
                        _isAuthenticated = true;
                        _isViewOnly = viewOnly;
                        OnStatusChanged?.Invoke($"🔐 Авторизация пройдена ({(viewOnly ? "Только просмотр" : "Полное управление")}).");
                        OnAuthenticated?.Invoke(viewOnly);
                        _authTcs?.TrySetResult(new ClientAuthOutcome { Success = true, Status = status, ViewOnly = viewOnly });
                    }
                    else
                    {
                        OnAuthFailed?.Invoke(status, retrySec);
                        _authTcs?.TrySetResult(new ClientAuthOutcome
                        {
                            Success = false,
                            Status = status,
                            RetryAfterSeconds = retrySec
                        });
                    }
                }
                return;
            }

            // Ignore media/control packets until authenticated
            if (!_isAuthenticated) return;

            switch (packetType)
            {
                case PacketType.FrameChunk:
                case PacketType.VideoChunk:
                case PacketType.VideoXorParity:
                    // Raw chunk including type byte
                    byte[] rawData = innerReader.GetRemainingBytes();
                    byte[] withType = new byte[rawData.Length + 1];
                    withType[0] = (byte)packetType;
                    Buffer.BlockCopy(rawData, 0, withType, 1, rawData.Length);
                    _reassembler.ProcessChunk(withType);
                    break;

                case PacketType.Pong:
                    if (innerReader.AvailableBytes >= 8)
                    {
                        long sendTicks = innerReader.GetLong();
                        long elapsedTicks = Stopwatch.GetTimestamp() - sendTicks;
                        PingMs = (int)((elapsedTicks * 1000.0) / Stopwatch.Frequency);
                    }
                    break;

                case PacketType.ScreenInfo:
                    if (innerReader.AvailableBytes >= 8)
                    {
                        RemoteWidth = innerReader.GetInt();
                        RemoteHeight = innerReader.GetInt();
                        byte monCount = 1;
                        byte activeMon = 0;
                        if (innerReader.AvailableBytes >= 2)
                        {
                            monCount = innerReader.GetByte();
                            activeMon = innerReader.GetByte();
                        }
                        RemoteMonitorCount = monCount;
                        RemoteActiveMonitorIndex = activeMon;
                        OnStatusChanged?.Invoke($"🖥️ [Дисплеи] Удаленный ПК имеет {monCount} монитор(ов). Активен #{activeMon + 1} ({RemoteWidth}x{RemoteHeight})");
                        OnScreenInfoReceived?.Invoke(RemoteWidth, RemoteHeight, monCount, activeMon);
                    }
                    break;

                case PacketType.Clipboard:
                    if (innerReader.AvailableBytes >= 4)
                    {
                        int textLen = innerReader.GetInt();
                        if (textLen >= 0 && innerReader.AvailableBytes >= textLen)
                        {
                            byte[] textBytes = new byte[textLen];
                            innerReader.GetBytes(textBytes, textLen);
                            string text = Encoding.UTF8.GetString(textBytes);
                            OnClipboardReceived?.Invoke(text);
                        }
                    }
                    break;

                case PacketType.CursorPosition:
                    if (innerReader.AvailableBytes >= 9)
                    {
                        bool visible = innerReader.GetByte() == 1;
                        short curX = innerReader.GetShort();
                        short curY = innerReader.GetShort();
                        short screenW = innerReader.GetShort();
                        short screenH = innerReader.GetShort();
                        OnCursorPositionReceived?.Invoke(visible, curX, curY, screenW, screenH);
                    }
                    break;

                case PacketType.AudioChunk:
                    if (innerReader.AvailableBytes >= 5 && _isAudioEnabled)
                    {
                        uint seq = innerReader.GetUInt();
                        int opusLen = innerReader.AvailableBytes;
                        byte[] opusData = innerReader.GetRemainingBytes();
                        _audioPlayback?.ProcessAudioChunk(opusData, 0, opusLen);
                    }
                    break;
            }
        }

        private void HandleServerHello(NetPeer peer, NetPacketReader reader)
        {
            if (reader.AvailableBytes < 160 || _ephemeralKeyPair == null || _clientNonce == null)
            {
                _handshakeTcs?.TrySetResult(false);
                peer.Disconnect();
                return;
            }

            byte[] serverIdPub = new byte[32];
            byte[] serverEphPub = new byte[32];
            byte[] serverNonce = new byte[32];
            byte[] signature = new byte[64];
            reader.GetBytes(serverIdPub, 32);
            reader.GetBytes(serverEphPub, 32);
            reader.GetBytes(serverNonce, 32);
            reader.GetBytes(signature, 64);

            // 1. Verify ServerIdentityPub matches ExpectedHostVibeId (prevents MitM host substitution!)
            string actualServerId = DeviceIdentity.DeriveVibeId(serverIdPub);
            if (!string.IsNullOrWhiteSpace(ExpectedHostVibeId))
            {
                string expectedNorm = DeviceIdentity.NormalizeVibeId(ExpectedHostVibeId);
                if (!string.Equals(actualServerId, expectedNorm, StringComparison.Ordinal))
                {
                    string warn = $"⚠️ ПРЕДУПРЕЖДЕНИЕ БЕЗОПАСНОСТИ (MitM): публичный ключ хоста ({DeviceIdentity.FormatVibeId(actualServerId)}) не соответствует ожидаемому Vibe ID ({DeviceIdentity.FormatVibeId(expectedNorm)})!";
                    OnStatusChanged?.Invoke(warn);
                    OnMitmWarning?.Invoke(warn);
                    _handshakeTcs?.TrySetResult(false);
                    peer.Disconnect();
                    return;
                }
            }

            // 2. Verify Ed25519 signature over X25519 handshake transcript
            byte[] transcript = SessionCrypto.BuildHandshakeTranscript(_ephemeralKeyPair.PublicKeyBytes, serverEphPub, _clientNonce, serverNonce);
            if (!DeviceIdentity.Verify(serverIdPub, transcript, signature))
            {
                string warn = "⚠️ ПРЕДУПРЕЖДЕНИЕ БЕЗОПАСНОСТИ (MitM): цифровая подпись хоста недействительна!";
                OnStatusChanged?.Invoke(warn);
                OnMitmWarning?.Invoke(warn);
                _handshakeTcs?.TrySetResult(false);
                peer.Disconnect();
                return;
            }

            try
            {
                byte[] sharedSecret = _ephemeralKeyPair.ComputeSharedSecret(serverEphPub);
                SessionCrypto crypto;
                try
                {
                    crypto = SessionCrypto.CreateFromHandshake(isHost: false, sharedSecret, _clientNonce, serverNonce);
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(sharedSecret);
                }

                HostPublicKey = serverIdPub;
                _serverNonce = serverNonce;
                _sessionCrypto = crypto;

                OnStatusChanged?.Invoke($"🔐 Защищённый канал X25519+AES-GCM установлен (код сверки: {crypto.SasDisplay}).");
                OnHandshakeCompleted?.Invoke(crypto.SasDisplay);
                _handshakeTcs?.TrySetResult(true);
            }
            catch (Exception ex)
            {
                OnStatusChanged?.Invoke($"❌ Ошибка завершения рукопожатия: {ex.Message}");
                _handshakeTcs?.TrySetResult(false);
                peer.Disconnect();
            }
        }

        public void SendMouseMove(double normX, double normY)
        {
            if (IsAuthenticated && !_isViewOnly)
            {
                SendEncrypted(PacketBuilder.CreateMouseMove(normX, normY), DeliveryMethod.Unreliable, isReliable: false);
            }
        }

        public void SendMouseRelative(int deltaX, int deltaY)
        {
            if (IsAuthenticated && !_isViewOnly)
            {
                SendEncrypted(PacketBuilder.CreateMouseRelative(deltaX, deltaY), DeliveryMethod.Unreliable, isReliable: false);
            }
        }

        public void SendMouseButton(VibeMouseButton button, bool isDown)
        {
            if (IsAuthenticated && !_isViewOnly)
            {
                SendEncrypted(PacketBuilder.CreateMouseButton(button, isDown), DeliveryMethod.ReliableOrdered, isReliable: true);
            }
        }

        public void SendPli()
        {
            if (IsAuthenticated)
            {
                SendEncrypted(PacketBuilder.CreatePli(), DeliveryMethod.ReliableUnordered, isReliable: false);
            }
        }

        public void SendMouseWheel(int delta)
        {
            if (IsAuthenticated && !_isViewOnly)
            {
                SendEncrypted(PacketBuilder.CreateMouseWheel(delta), DeliveryMethod.ReliableOrdered, isReliable: true);
            }
        }

        public void SendKey(ushort virtualKey, bool isDown)
        {
            if (IsAuthenticated && !_isViewOnly)
            {
                SendEncrypted(PacketBuilder.CreateKey(virtualKey, isDown), DeliveryMethod.ReliableOrdered, isReliable: true);
            }
        }

        public void SendClipboard(string text)
        {
            if (IsAuthenticated && !_isViewOnly)
            {
                SendEncrypted(PacketBuilder.CreateClipboard(text), DeliveryMethod.ReliableOrdered, isReliable: true);
            }
        }

        public void SendStreamSettings(float scale, int fps, int quality, int maxBitrateKbps = 0)
        {
            if (IsAuthenticated)
            {
                SendEncrypted(PacketBuilder.CreateStreamSettings(scale, fps, quality, maxBitrateKbps), DeliveryMethod.ReliableOrdered, isReliable: true);
            }
        }

        public void SendSwitchMonitor(byte monitorIndex)
        {
            if (IsAuthenticated)
            {
                SendEncrypted(PacketBuilder.CreateSwitchMonitor(monitorIndex), DeliveryMethod.ReliableOrdered, isReliable: true);
            }
        }

        public void SendAudioControl(bool enableAudio)
        {
            _isAudioEnabled = enableAudio;
            _audioPlayback?.SetMuted(!enableAudio);
            if (IsAuthenticated)
            {
                SendEncrypted(PacketBuilder.CreateAudioControl(enableAudio), DeliveryMethod.ReliableOrdered, isReliable: true);
            }
        }

        public void SendStreamMode(byte mode)
        {
            if (IsAuthenticated)
            {
                SendEncrypted(PacketBuilder.CreateStreamMode(mode), DeliveryMethod.ReliableOrdered, isReliable: true);
            }
        }

        /// <summary>
        /// Sends UDP NAT hole-punch packets toward a host endpoint.
        /// Fans across neighboring ports only when symmetric NAT or port stepping is indicated.
        /// </summary>
        public void Punch(IPEndPoint target, string deviceId = "", int portStep = 0, bool isSymmetric = false)
        {
            if (!_netClient.IsRunning) return;
            byte[] packet = PacketBuilder.CreatePunch(deviceId);
            bool expand = isSymmetric || portStep != 0;
            int radius = expand ? 2 : 0;
            StunResolver.SendPunchBurst(_netClient, target, packet, expand ? portStep : 0, radius);
        }

        public void SendVideoNack(uint frameId, ReadOnlyMemory<ushort> missingChunkIndices)
        {
            if (IsAuthenticated && missingChunkIndices.Length > 0)
            {
                byte[] nackPacket = PacketBuilder.CreateVideoNack(frameId, missingChunkIndices.Span);
                SendEncrypted(nackPacket, DeliveryMethod.Unreliable, isReliable: false);
            }
        }

        public void Dispose()
        {
            Disconnect();
        }
    }
}
