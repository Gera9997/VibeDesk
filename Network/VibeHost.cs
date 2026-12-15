using System;
using System.Buffers.Binary;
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
using VibeDesk.Capture;
using VibeDesk.Input;
using VibeDesk.Native;
using VibeDesk.Network.P2P;
using VibeDesk.Network.Protocol;
using VibeDesk.Security;

namespace VibeDesk.Network
{
    public enum HostSessionState
    {
        Disconnected = 0,
        AwaitingHello = 1,
        AwaitingAuth = 2,
        AwaitingUserApproval = 3,
        Authenticated = 4
    }

    public sealed class HostAuthPrompt
    {
        public string ClientId { get; init; } = string.Empty;
        public byte[] ClientPublicKey { get; init; } = Array.Empty<byte>();
        public string ClientFingerprint { get; init; } = string.Empty;
        public string SasDisplay { get; init; } = string.Empty;
        public string RemoteEndPoint { get; init; } = string.Empty;
    }

    public sealed class HostAuthDecision
    {
        public bool Approved { get; init; }
        public bool ViewOnly { get; init; }
        public bool TrustDevice { get; init; }
        public AuthStatus Status { get; init; } = AuthStatus.Rejected;
    }

    public class VibeHost : IDisposable
    {
        public const int DefaultPort = 15890;
        public const string ConnectionKey = "VibeDesk_v1";

        private readonly DeviceIdentity _identity;
        private readonly SecurityStore _securityStore;
        private readonly SecurityRateLimiter _rateLimiter;

        private readonly EventBasedNetListener _listener;
        private readonly NetManager _netServer;
        private readonly StunPacketLayer _stunLayer;
        private readonly ActiveStunTracker _stunTracker = new();
        private readonly HostRetransmitAndSender _retransmitSender = new();
        private readonly System.Collections.Concurrent.ConcurrentDictionary<NetPeer, byte> _reversePeers = new();
        private ScreenCaptureManager? _captureManager;
        private AudioCaptureManager? _audioCapture;
        private volatile bool _isAudioStreamingEnabled = true;
        private uint _audioSequence = 0;
        private NetPeer? _connectedPeer;

        private volatile HostSessionState _sessionState = HostSessionState.Disconnected;
        private SessionCrypto? _sessionCrypto;
        private byte[]? _pendingClientIdentityPub;
        private byte[]? _pendingClientNonce;
        private byte[]? _pendingServerNonce;
        private volatile bool _isViewOnlySession;
        private string? _authenticatedClientId;
        private readonly object _authLock = new();

        private Thread? _streamingThread;
        private volatile bool _isRunning = false;
        private volatile int _targetFps = 25;
        private volatile int _maxBitrateKbps = 15000;
        private volatile int _configuredQuality = 60;
        private int _adaptiveVideoStreamQuality = 60;
        private int _adaptiveVideoStreamQualityV2 = 60;
        private volatile byte _streamMode = 0; // 0 = TurboMjpeg (strips), 1 = VideoStream (full frame), 2 = VideoStream v2 (optimized)
        private uint _frameCounter = 0;
        private volatile uint _lastClientAckedFrameId = 0;
        private uint _lastSentFrameId = 0;
        private long _lastFrameSentTicks = 0;

        // Hardware cursor state
        private int _lastCursorX = -1;
        private int _lastCursorY = -1;
        private bool _lastCursorVisible = true;

        public event Action<string>? OnStatusChanged;
        public event Action<NetPeer>? OnClientConnected;
        public event Action<NetPeer>? OnClientDisconnected;
        public event Action<string>? OnClipboardReceived;
        public event Action<IPEndPoint>? OnPunchReceived;
        public event Action<string, string, bool>? OnSessionAuthenticated;
        public event Action? OnSessionEnded;
        public event Action<string>? OnSecurityAlert;

        public Func<HostAuthPrompt, Task<HostAuthDecision>>? AuthorizationHandler { get; set; }

        public int Port { get; private set; }
        public int ScreenWidth => _captureManager?.ScreenWidth ?? 1920;
        public int ScreenHeight => _captureManager?.ScreenHeight ?? 1080;
        public string ActiveCaptureEngine => _captureManager?.ActiveEngineName ?? "None";
        public bool HasClient => _connectedPeer != null && _connectedPeer.ConnectionState == ConnectionState.Connected && _sessionState == HostSessionState.Authenticated;
        public HostSessionState SessionState => _sessionState;
        public bool IsViewOnlySession => _isViewOnlySession;
        public string? ConnectedClientId => _authenticatedClientId;
        public string? CurrentSasDisplay => _sessionCrypto?.SasDisplay;
        public DeviceIdentity Identity => _identity;
        public string DeviceId { get; set; } = string.Empty;
        public int InterfaceIndex { get; set; } = -1;

        public int CurrentFps { get; private set; }
        public double OutgoingKbps { get; private set; }
        public int MaxBitrateKbps { get => _maxBitrateKbps; set => _maxBitrateKbps = Math.Clamp(value, 500, 50000); }

        public NetManager RawNetManager => _netServer;
        public IPEndPoint? DiscoveredStunEndPoint => _stunTracker.DiscoveredEndPoint;
        public StunNatReport? LatestNatReport => _stunTracker.LatestReport;

        public async Task<IPEndPoint?> QueryStunOverActiveSocketAsync(int timeoutMs = 1500)
        {
            var report = await QueryStunReportOverActiveSocketAsync(timeoutMs, waitForMultiple: false);
            return report.PrimaryEndPoint;
        }

        public Task<StunNatReport> QueryStunReportOverActiveSocketAsync(int timeoutMs = 1500, bool waitForMultiple = false)
        {
            return _stunTracker.QueryAsync(RawNetManager, timeoutMs, waitForMultiple);
        }

        public StunNatReport? GetFreshStunReport(TimeSpan maxAge)
        {
            return _stunTracker.GetFreshReport(maxAge);
        }

        public VibeHost(
            int port = DefaultPort,
            DeviceIdentity? identity = null,
            SecurityStore? securityStore = null,
            SecurityRateLimiter? rateLimiter = null)
        {
            Port = port;
            _identity = identity ?? DeviceIdentity.GenerateNew();
            DeviceId = _identity.VibeId;
            _securityStore = securityStore ?? new SecurityStore(loadImmediately: false);
            _rateLimiter = rateLimiter ?? new SecurityRateLimiter();

            _listener = new EventBasedNetListener();
            _stunLayer = new StunPacketLayer(_stunTracker.HandleStunPacket);
            _netServer = new NetManager(_listener, _stunLayer)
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
                        if (firstByte == (byte)PacketType.VibePunch)
                        {
                            reader.GetByte();
                            int idLen = reader.AvailableBytes > 0 ? reader.GetByte() : 0;
                            string fromId = idLen > 0 && reader.AvailableBytes >= idLen ? Encoding.UTF8.GetString(reader.GetRemainingBytes()) : "";
                            OnStatusChanged?.Invoke($"🥊 [Punch] Получен от клиента {point} (ID: {fromId})");
                            OnPunchReceived?.Invoke(point);

                            // Send VibePunchAck response immediately
                            byte[] ackPacket = PacketBuilder.CreatePunchAck(_identity.VibeId);
                            _netServer.SendUnconnectedMessage(ackPacket, point);
                            return;
                        }

                        if (firstByte == (byte)PacketType.VibePunchAck)
                        {
                            reader.GetByte();
                            OnPunchReceived?.Invoke(point);
                            return;
                        }
                    }

                    byte[] data = reader.GetRemainingBytes();
                    string msg = Encoding.UTF8.GetString(data);

                    if (msg.StartsWith("VIBE_DISC:", StringComparison.Ordinal))
                    {
                        // Signed LAN discovery: VIBE_DISC:{targetId}:{nonceHex}
                        var parts = msg.Split(':');
                        string myNormId = DeviceIdentity.NormalizeVibeId(string.IsNullOrEmpty(DeviceId) ? _identity.VibeId : DeviceId);
                        if (parts.Length >= 3 &&
                            string.Equals(DeviceIdentity.NormalizeVibeId(parts[1]), myNormId, StringComparison.Ordinal) &&
                            !string.IsNullOrWhiteSpace(parts[2]))
                        {
                            string signedResp = LanDiscovery.CreateSignedResponse(_identity, Port, parts[2]);
                            byte[] resp = Encoding.UTF8.GetBytes(signedResp);
                            _netServer.SendUnconnectedMessage(resp, point);
                            OnStatusChanged?.Invoke($"[LAN Discovery] Отправлен подписанный ответ пиру: {point.Address}:{point.Port}");
                        }
                    }

                    if (msg.StartsWith("VIBE_PUNCH", StringComparison.Ordinal))
                    {
                        OnPunchReceived?.Invoke(point);
                        return;
                    }
                }
                catch { }
            };

            _listener.ConnectionRequestEvent += request =>
            {
                var remoteEp = StunResolver.NormalizeEndPoint(request.RemoteEndPoint);
                OnStatusChanged?.Invoke($"[Хост] Входящий запрос на сеанс от {remoteEp}...");

                // Anti-hijacking: NEVER drop an active or handshaking session by matching IP!
                if (_connectedPeer != null &&
                    (_connectedPeer.ConnectionState == ConnectionState.Connected || _sessionState != HostSessionState.Disconnected))
                {
                    request.Reject();
                    OnStatusChanged?.Invoke($"[Хост] ⚠️ Запрос отклонён: активен защищённый сеанс ({StunResolver.NormalizeAddress(_connectedPeer.Address)})");
                    return;
                }

                request.AcceptIfKey(ConnectionKey);
                OnStatusChanged?.Invoke($"[Хост] Начато криптографическое рукопожатие с {remoteEp}");
            };

            _listener.PeerConnectedEvent += peer =>
            {
                if (_connectedPeer != null &&
                    (_connectedPeer.ConnectionState == ConnectionState.Connected || _sessionState != HostSessionState.Disconnected) &&
                    !ReferenceEquals(_connectedPeer, peer))
                {
                    _reversePeers.TryRemove(peer, out _);
                    try { _netServer.DisconnectPeerForce(peer); } catch { }
                    return;
                }

                _reversePeers.TryRemove(peer, out _);
                foreach (var other in _reversePeers.Keys)
                {
                    if (!ReferenceEquals(other, peer))
                    {
                        try { _netServer.DisconnectPeerForce(other); } catch { }
                    }
                }
                _reversePeers.Clear();

                ResetSessionCryptoState();
                _connectedPeer = peer;
                _sessionState = HostSessionState.AwaitingHello;
                _lastClientAckedFrameId = 0;
                _lastSentFrameId = 0;
                _lastFrameSentTicks = 0;
                OnStatusChanged?.Invoke($"🔐 Ожидание X25519 рукопожатия от {StunResolver.NormalizeAddress(peer.Address)}:{peer.Port}...");
            };

            _listener.PeerDisconnectedEvent += (peer, info) =>
            {
                _reversePeers.TryRemove(peer, out _);
                if (_connectedPeer == peer)
                {
                    bool wasAuthenticated = _sessionState == HostSessionState.Authenticated;
                    _connectedPeer = null;
                    ResetSessionCryptoState();
                    OnStatusChanged?.Invoke($"Клиент отключен: {info.Reason}");
                    if (wasAuthenticated)
                    {
                        OnClientDisconnected?.Invoke(peer);
                        OnSessionEnded?.Invoke();
                    }
                }
            };

            _listener.NetworkReceiveEvent += (peer, reader, channel, deliveryMethod) =>
            {
                ProcessIncomingPacket(peer, reader);
            };
        }

        private void ResetSessionCryptoState()
        {
            lock (_authLock)
            {
                _sessionState = HostSessionState.Disconnected;
                _isViewOnlySession = false;
                _authenticatedClientId = null;
                _pendingClientIdentityPub = null;
                _pendingClientNonce = null;
                _pendingServerNonce = null;
                _sessionCrypto?.Dispose();
                _sessionCrypto = null;
            }
        }

        public void ForceDisconnectClient()
        {
            ClearReverseConnectPeers();
            var peer = _connectedPeer;
            if (peer != null)
            {
                try
                {
                    peer.Disconnect();
                }
                catch { }
            }
            ResetSessionCryptoState();
            _connectedPeer = null;
            OnSessionEnded?.Invoke();
        }

        public void SetStreamSettings(float scale, int targetFps, int quality, int maxBitrateKbps = 0)
        {
            _targetFps = Math.Clamp(targetFps, 15, 120);
            _configuredQuality = Math.Clamp(quality, 10, 100);
            _adaptiveVideoStreamQuality = _configuredQuality;
            _adaptiveVideoStreamQualityV2 = _configuredQuality;
            if (maxBitrateKbps > 0)
            {
                _maxBitrateKbps = Math.Clamp(maxBitrateKbps, 500, 50000);
            }
            _captureManager?.SetScale(scale);
            _captureManager?.SetQuality(quality);
            OnStatusChanged?.Invoke($"[Настройки стрима] Масштаб: {(int)(scale * 100)}%, Цель FPS: {_targetFps}, Качество: {quality}%, Кэп: {_maxBitrateKbps} Кбит/с");
        }

        public bool Start(int targetFps = 25, int jpegQuality = 55, float scale = 0.70f, string bindIp = "", int maxBitrateKbps = 15000)
        {
            if (_isRunning) return true;

            try
            {
                _targetFps = Math.Clamp(targetFps, 15, 120);
                _maxBitrateKbps = Math.Clamp(maxBitrateKbps, 500, 50000);
                _captureManager = new ScreenCaptureManager(jpegQuality, scale);
            }
            catch (Exception ex)
            {
                OnStatusChanged?.Invoke($"Ошибка инициализации захвата: {ex.Message}");
                return false;
            }

            bool bound = false;
            if (!string.IsNullOrEmpty(bindIp) && IPAddress.TryParse(bindIp, out var localAddr) && !IPAddress.IsLoopback(localAddr))
            {
                _netServer.IPv6Enabled = false;
                bound = _netServer.Start(localAddr, IPAddress.IPv6None, Port);
            }

            if (!bound)
            {
                _netServer.IPv6Enabled = true;
                bound = _netServer.Start(IPAddress.Any, IPAddress.IPv6Any, Port);
            }

            if (!bound)
            {
                _netServer.IPv6Enabled = false;
                bound = _netServer.Start(Port);
            }

            if (!bound)
            {
                OnStatusChanged?.Invoke($"Не удалось запустить сервер на порту {Port}");
                return false;
            }

            StunResolver.ApplySocketOptions(_netServer, InterfaceIndex);

            // Enable 1ms multimedia timer resolution on Windows for precise 25-120 FPS
            try { Win32.timeBeginPeriod(1); } catch { }

            _isRunning = true;
            _streamingThread = new Thread(StreamingLoop)
            {
                IsBackground = true,
                Priority = ThreadPriority.AboveNormal,
                Name = "VibeDesk_StreamingThread"
            };
            _streamingThread.Start();

            Task.Run(() =>
            {
                try
                {
                    var capture = new AudioCaptureManager();
                    capture.OnAudioChunkReady += (opusData, length) =>
                    {
                        var peer = _connectedPeer;
                        var crypto = _sessionCrypto;
                        if (peer != null &&
                            peer.ConnectionState == ConnectionState.Connected &&
                            _sessionState == HostSessionState.Authenticated &&
                            crypto != null &&
                            _isAudioStreamingEnabled)
                        {
                            uint seq = unchecked(++_audioSequence);
                            byte[] packet = PacketBuilder.CreateAudioChunk(seq, opusData, 0, length);
                            SendEncrypted(peer, crypto, packet, DeliveryMethod.Sequenced, isReliable: true);
                        }
                    };
                    if (capture.Start())
                    {
                        _audioCapture = capture;
                    }
                    else
                    {
                        capture.Dispose();
                    }
                }
                catch (Exception ex)
                {
                    OnStatusChanged?.Invoke($"[Звук] Предупреждение: не удалось инициализировать захват звука: {ex.Message}");
                }
            });

            OnStatusChanged?.Invoke($"Хост запущен на порту {Port}. Движок: {_captureManager.ActiveEngineName}, FPS: {_targetFps}, Кэп: {_maxBitrateKbps} Кбит/с");
            return true;
        }

        public void Stop()
        {
            _isRunning = false;
            _streamingThread?.Join(500);
            _audioCapture?.Stop();
            _audioCapture?.Dispose();
            _audioCapture = null;
            _netServer.Stop();
            _captureManager?.Dispose();
            _captureManager = null;
            _connectedPeer = null;
            ResetSessionCryptoState();

            try { Win32.timeEndPeriod(1); } catch { }

            OnStatusChanged?.Invoke("Хост остановлен.");
        }

        private void StreamingLoop()
        {
            var stopwatch = new Stopwatch();
            var fpsStopwatch = Stopwatch.StartNew();
            var keepaliveSw = Stopwatch.StartNew();
            int framesThisSecond = 0;
            long bytesSentThisSecond = 0;

            long maxBytesPerSec = (_maxBitrateKbps * 1024L) / 8L;
            double tokenBucket = maxBytesPerSec * 0.15; // burst-окно 150 мс
            long lastTokenTicks = Stopwatch.GetTimestamp();

            while (_isRunning)
            {
                stopwatch.Restart();
                long frameIntervalMs = Math.Max(1, 1000 / _targetFps);

                try
                {
                    _netServer.PollEvents();

                    if (fpsStopwatch.ElapsedMilliseconds >= 1000)
                    {
                        CurrentFps = framesThisSecond;
                        OutgoingKbps = (bytesSentThisSecond * 8.0) / 1024.0;
                        framesThisSecond = 0;
                        bytesSentThisSecond = 0;
                        fpsStopwatch.Restart();
                    }

                    // Обновляем параметры Token Bucket
                    maxBytesPerSec = (_maxBitrateKbps * 1024L) / 8L;
                    double maxBurst = Math.Max(65536, maxBytesPerSec * 0.25);
                    long tokenNow = Stopwatch.GetTimestamp();
                    double elapsedSec = Math.Max(0, (double)(tokenNow - lastTokenTicks) / Stopwatch.Frequency);
                    lastTokenTicks = tokenNow;
                    tokenBucket = Math.Min(maxBurst, tokenBucket + (elapsedSec * maxBytesPerSec));

                    // NAT Keepalive: каждые 15 секунд отправляем STUN-запрос через активный сокет,
                    // чтобы роутер держал внешний UDP-порт открытым и обновлялся DiscoveredStunEndPoint.
                    if (_connectedPeer == null && keepaliveSw.ElapsedMilliseconds >= 15_000)
                    {
                        keepaliveSw.Restart();
                        _ = StunResolver.SendStunQueriesViaNetManagerAsync(_netServer, _netServer.IPv6Enabled);
                    }

                    var peer = _connectedPeer;
                    var crypto = _sessionCrypto;
                    if (peer != null &&
                        peer.ConnectionState == ConnectionState.Connected &&
                        _sessionState == HostSessionState.Authenticated &&
                        crypto != null &&
                        _captureManager != null)
                    {
                        // Hardware Cursor: stream coordinates with 0 latency (encrypted)
                        try
                        {
                            var ci = new Win32.CURSORINFO { cbSize = System.Runtime.InteropServices.Marshal.SizeOf<Win32.CURSORINFO>() };
                            if (Win32.GetCursorInfo(out ci))
                            {
                                bool visible = (ci.flags & Win32.CURSOR_SHOWING) != 0 && ci.hCursor != IntPtr.Zero;
                                int curX = ci.ptScreenPos.X;
                                int curY = ci.ptScreenPos.Y;

                                if (curX != _lastCursorX || curY != _lastCursorY || visible != _lastCursorVisible)
                                {
                                    _lastCursorX = curX;
                                    _lastCursorY = curY;
                                    _lastCursorVisible = visible;

                                    byte[] cursorPacket = PacketBuilder.CreateCursorPosition(visible, curX, curY, ScreenWidth, ScreenHeight);
                                    SendEncrypted(peer, crypto, cursorPacket, DeliveryMethod.Unreliable, isReliable: false);
                                    _netServer.TriggerUpdate();
                                }
                            }
                        }
                        catch { }

                        uint inFlight = _lastSentFrameId > _lastClientAckedFrameId ? (_lastSentFrameId - _lastClientAckedFrameId) : 0;
                        long nowTicks = Stopwatch.GetTimestamp();
                        long msSinceLastSend = _lastFrameSentTicks == 0 ? 999 :
                            (long)((nowTicks - _lastFrameSentTicks) * 1000.0 / Stopwatch.Frequency);

                        bool allowSend = true;
                        bool forceKeyframe = (framesThisSecond == 0 && msSinceLastSend > 1000);

                        // Окно inFlight: 8 полос в кадре. Порог 32 = до 4 полных кадров в пути через Интернет.
                        // Если ACK задержался через интернет более чем на 35 мс — плавно двигаем окно, чтобы не тормозить стрим!
                        if (inFlight > 32)
                        {
                            if (msSinceLastSend > 35)
                            {
                                _lastClientAckedFrameId = _lastSentFrameId - 8;
                            }
                            else
                            {
                                allowSend = false;
                            }
                        }

                        // Плавный Token Bucket: исключает заморозку на 800 мс в конце секунды
                        if (tokenBucket < 0 && framesThisSecond > 0 && !forceKeyframe)
                        {
                            allowSend = false;
                        }

                        if (allowSend)
                        {
                            if (_streamMode == 0)
                            {
                                var strips = _captureManager.CaptureDirtyStrips(forceAll: forceKeyframe);
                                if (strips != null && strips.Count > 0)
                                {
                                    int totalStrips = ScreenCaptureManager.StripCount;
                                    int stripH = (_captureManager?.ScaledHeight ?? ScreenHeight) / totalStrips;

                                    foreach (var stripData in strips)
                                    {
                                        if (peer.ConnectionState != ConnectionState.Connected) break;

                                        uint stripFrameId = unchecked(++_frameCounter);
                                        _lastSentFrameId = stripFrameId;
                                        _lastFrameSentTicks = nowTicks;

                                        byte stripeIdx = stripData.Length >= 1 ? stripData[0] : (byte)0;
                                        ushort stripeY = (ushort)(stripeIdx * stripH);
                                        ushort stripeHeight = (ushort)stripH;

                                        _retransmitSender.SendStripeWithXorAndCache(
                                            peer,
                                            stripeIdx,
                                            stripFrameId,
                                            stripeY,
                                            stripeHeight,
                                            stripData,
                                            ref bytesSentThisSecond,
                                            ref tokenBucket,
                                            crypto);
                                    }

                                    _netServer.TriggerUpdate();
                                    framesThisSecond++;
                                }
                            }
                            else if (_streamMode == 1)
                            {
                                // Режим 1: Текущий видеопоток (Full Frame v1) - сохраняем нетронутым!
                                long targetBytesPerFrame = Math.Max(16384, (long)((_maxBitrateKbps * 1024L / 8.0) / Math.Max(1, _targetFps)));

                                uint nextFrameId = unchecked(_frameCounter + 1);
                                var fullFrame = _captureManager.CaptureFullFrame(
                                    forceFrame: forceKeyframe,
                                    includeTelemetry: true,
                                    frameId: nextFrameId,
                                    qualityOverride: _adaptiveVideoStreamQuality);

                                if (fullFrame != null && fullFrame.Length > 0)
                                {
                                    _frameCounter = nextFrameId;
                                    _lastSentFrameId = _frameCounter;
                                    _lastFrameSentTicks = nowTicks;

                                    // Адаптивное управление качеством под бюджет пропускной способности:
                                    if (fullFrame.Length > targetBytesPerFrame * 1.25 || tokenBucket < 0)
                                    {
                                        int step = (fullFrame.Length > targetBytesPerFrame * 2.0) ? 5 : 2;
                                        _adaptiveVideoStreamQuality = Math.Max(20, _adaptiveVideoStreamQuality - step);
                                    }
                                    else if (fullFrame.Length < targetBytesPerFrame * 0.85 && tokenBucket > targetBytesPerFrame * 0.5)
                                    {
                                        _adaptiveVideoStreamQuality = Math.Min(_configuredQuality, _adaptiveVideoStreamQuality + 1);
                                    }

                                    int totalLength = fullFrame.Length;
                                    int chunkSize = PacketBuilder.MaxChunkPayloadSize;
                                    ushort totalChunks = (ushort)Math.Ceiling((double)totalLength / chunkSize);

                                    for (ushort i = 0; i < totalChunks; i++)
                                    {
                                        int offset = i * chunkSize;
                                        int length = Math.Min(chunkSize, totalLength - offset);
                                        byte[] chunkPacket = PacketBuilder.CreateFrameChunk(_frameCounter, i, totalChunks, fullFrame, offset, length);
                                        byte[] encryptedChunk = crypto.Encrypt(chunkPacket, isReliable: false);

                                        if (i > 0 && (i % 8) == 0)
                                        {
                                            Thread.SpinWait(200); // Микропауза каждые 8 чанков для защиты от переполнения сокета
                                        }

                                        peer.Send(encryptedChunk, DeliveryMethod.Unreliable);
                                        bytesSentThisSecond += encryptedChunk.Length;
                                        tokenBucket -= encryptedChunk.Length;
                                    }

                                    _netServer.TriggerUpdate();
                                    framesThisSecond++;
                                }
                            }
                            else if (_streamMode == 2)
                            {
                                // Режим 2: Копия видеопотока (Full Frame v2) с высокопроизводительным ресайзом и оптимизациями
                                long targetBytesPerFrame = Math.Max(16384, (long)((_maxBitrateKbps * 1024L / 8.0) / Math.Max(1, _targetFps)));

                                uint nextFrameId = unchecked(_frameCounter + 1);
                                var fullFrame = _captureManager.CaptureFullFrameV2(
                                    forceFrame: forceKeyframe,
                                    includeTelemetry: true,
                                    frameId: nextFrameId,
                                    qualityOverride: _adaptiveVideoStreamQualityV2);

                                if (fullFrame != null && fullFrame.Length > 0)
                                {
                                    _frameCounter = nextFrameId;
                                    _lastSentFrameId = _frameCounter;
                                    _lastFrameSentTicks = nowTicks;

                                    // Адаптивное управление качеством под бюджет пропускной способности (V2):
                                    if (fullFrame.Length > targetBytesPerFrame * 1.25 || tokenBucket < 0)
                                    {
                                        int step = (fullFrame.Length > targetBytesPerFrame * 2.0) ? 5 : 2;
                                        _adaptiveVideoStreamQualityV2 = Math.Max(20, _adaptiveVideoStreamQualityV2 - step);
                                    }
                                    else if (fullFrame.Length < targetBytesPerFrame * 0.85 && tokenBucket > targetBytesPerFrame * 0.5)
                                    {
                                        _adaptiveVideoStreamQualityV2 = Math.Min(_configuredQuality, _adaptiveVideoStreamQualityV2 + 1);
                                    }

                                    int totalLength = fullFrame.Length;
                                    int chunkSize = PacketBuilder.MaxChunkPayloadSize;
                                    ushort totalChunks = (ushort)Math.Ceiling((double)totalLength / chunkSize);

                                    for (ushort i = 0; i < totalChunks; i++)
                                    {
                                        int offset = i * chunkSize;
                                        int length = Math.Min(chunkSize, totalLength - offset);
                                        byte[] chunkPacket = PacketBuilder.CreateFrameChunk(_frameCounter, i, totalChunks, fullFrame, offset, length);
                                        byte[] encryptedChunk = crypto.Encrypt(chunkPacket, isReliable: false);

                                        if (i > 0 && (i % 8) == 0)
                                        {
                                            Thread.SpinWait(200); // Микропауза каждые 8 чанков для защиты от переполнения сокета
                                        }

                                        peer.Send(encryptedChunk, DeliveryMethod.Unreliable);
                                        bytesSentThisSecond += encryptedChunk.Length;
                                        tokenBucket -= encryptedChunk.Length;
                                    }

                                    _netServer.TriggerUpdate();
                                    framesThisSecond++;
                                }
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    OnStatusChanged?.Invoke($"[Ошибка захвата/стрима] {ex.Message}");
                }

                long elapsed = stopwatch.ElapsedMilliseconds;
                long sleepTime = frameIntervalMs - elapsed;
                if (sleepTime > 0)
                {
                    Thread.Sleep((int)sleepTime);
                }
            }
        }

        private void SendEncrypted(NetPeer peer, SessionCrypto crypto, ReadOnlySpan<byte> plaintext, DeliveryMethod deliveryMethod, bool isReliable)
        {
            try
            {
                byte[] encrypted = crypto.Encrypt(plaintext, isReliable);
                peer.Send(encrypted, deliveryMethod);
            }
            catch { }
        }

        private void ProcessIncomingPacket(NetPeer peer, NetPacketReader reader)
        {
            if (peer != _connectedPeer || reader.AvailableBytes < 1) return;

            byte firstByte = reader.PeekByte();

            // Pre-handshake: only HandshakeClientHello is allowed
            if (_sessionState == HostSessionState.AwaitingHello)
            {
                if (firstByte != (byte)PacketType.HandshakeClientHello) return;
                reader.GetByte();
                HandleClientHello(peer, reader);
                return;
            }

            // Once handshake is established, ONLY EncryptedEnvelope is accepted
            if (firstByte != (byte)PacketType.EncryptedEnvelope) return;
            var crypto = _sessionCrypto;
            if (crypto == null) return;

            byte[] envelopeBytes = reader.GetRemainingBytes();
            if (!crypto.TryDecrypt(envelopeBytes, out byte[] plaintext) || plaintext.Length < 1)
                return;

            var innerReader = new NetDataReader(plaintext);
            var packetType = (PacketType)innerReader.GetByte();

            // Until authenticated, ONLY AuthRequest is accepted inside encrypted channel
            if (_sessionState != HostSessionState.Authenticated)
            {
                if (packetType == PacketType.AuthRequest && _sessionState == HostSessionState.AwaitingAuth)
                {
                    HandleAuthRequest(peer, crypto, innerReader);
                }
                return;
            }

            switch (packetType)
            {
                case PacketType.InputEvent:
                    if (!_isViewOnlySession)
                    {
                        HandleInputEvent(innerReader);
                    }
                    break;

                case PacketType.Clipboard:
                    if (!_isViewOnlySession && innerReader.AvailableBytes >= 4)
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

                case PacketType.Ping:
                    if (innerReader.AvailableBytes >= 8)
                    {
                        long ticks = innerReader.GetLong();
                        SendEncrypted(peer, crypto, PacketBuilder.CreatePong(ticks), DeliveryMethod.Unreliable, isReliable: false);
                    }
                    break;

                case PacketType.FrameAck:
                    if (innerReader.AvailableBytes >= 4)
                    {
                        uint ackFrameId = innerReader.GetUInt();
                        if (ackFrameId > _lastClientAckedFrameId)
                        {
                            _lastClientAckedFrameId = ackFrameId;
                        }
                    }
                    break;

                case PacketType.PictureLossIndication:
                    _captureManager?.ResetForceFrame();
                    _lastClientAckedFrameId = _lastSentFrameId;
                    break;

                case PacketType.StreamSettings:
                    if (innerReader.AvailableBytes >= 12)
                    {
                        float scale = innerReader.GetFloat();
                        int fps = innerReader.GetInt();
                        int quality = innerReader.GetInt();
                        int bitrate = 0;
                        if (innerReader.AvailableBytes >= 4)
                        {
                            bitrate = innerReader.GetInt();
                        }
                        SetStreamSettings(scale, fps, quality, bitrate);
                    }
                    break;

                case PacketType.StreamMode:
                    if (innerReader.AvailableBytes >= 1)
                    {
                        _streamMode = innerReader.GetByte();
                        string modeName = _streamMode switch
                        {
                            0 => "⚡ Турбо-MJPEG (Полосы)",
                            1 => "🎬 Видеопоток (Full Frame v1)",
                            2 => "🚀 Видеопоток v2 (Оптимизированный)",
                            _ => $"Режим {_streamMode}"
                        };
                        OnStatusChanged?.Invoke($"[Режим стрима изменен] {modeName}");
                    }
                    break;

                case PacketType.VideoNack:
                    if (innerReader.AvailableBytes >= 6)
                    {
                        uint nackFrameId = innerReader.GetUInt();
                        ushort count = innerReader.GetUShort();
                        if (count > 0 && count <= 512 && innerReader.AvailableBytes >= count * 2)
                        {
                            ushort[] missingIndices = new ushort[count];
                            for (int i = 0; i < count; i++)
                            {
                                missingIndices[i] = innerReader.GetUShort();
                            }
                            _retransmitSender.HandleNackRequest(peer, nackFrameId, missingIndices, crypto);
                        }
                    }
                    break;

                case PacketType.SwitchMonitor:
                    if (innerReader.AvailableBytes >= 1 && _captureManager != null)
                    {
                        byte targetIdx = innerReader.GetByte();
                        if (_captureManager.SwitchMonitor(targetIdx))
                        {
                            OnStatusChanged?.Invoke($"[Монитор] Переключен на монитор #{targetIdx + 1} ({_captureManager.ScreenWidth}x{_captureManager.ScreenHeight})");
                            SendEncrypted(peer, crypto, PacketBuilder.CreateScreenInfo(
                                _captureManager.ScreenWidth,
                                _captureManager.ScreenHeight,
                                (byte)_captureManager.TotalMonitors,
                                (byte)_captureManager.CurrentMonitorIndex),
                                DeliveryMethod.ReliableOrdered,
                                isReliable: true);
                        }
                    }
                    break;

                case PacketType.AudioControl:
                    if (innerReader.AvailableBytes >= 1)
                    {
                        bool enableAudio = innerReader.GetByte() == 1;
                        _isAudioStreamingEnabled = enableAudio;
                        _audioCapture?.SetStreamingEnabled(enableAudio);
                        OnStatusChanged?.Invoke($"[Звук] {(enableAudio ? "Включен клиентом" : "Выключен клиентом (передача остановлена)")}");
                    }
                    break;
            }
        }

        private void HandleClientHello(NetPeer peer, NetPacketReader reader)
        {
            if (reader.AvailableBytes < 96) return;

            byte[] clientEphPub = new byte[32];
            byte[] clientNonce = new byte[32];
            byte[] clientIdPub = new byte[32];
            reader.GetBytes(clientEphPub, 32);
            reader.GetBytes(clientNonce, 32);
            reader.GetBytes(clientIdPub, 32);

            try
            {
                var serverEph = EphemeralKeyPair.Generate();
                byte[] serverNonce = new byte[32];
                RandomNumberGenerator.Fill(serverNonce);

                byte[] sharedSecret = serverEph.ComputeSharedSecret(clientEphPub);
                SessionCrypto crypto;
                try
                {
                    crypto = SessionCrypto.CreateFromHandshake(isHost: true, sharedSecret, clientNonce, serverNonce);
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(sharedSecret);
                }

                byte[] transcript = SessionCrypto.BuildHandshakeTranscript(clientEphPub, serverEph.PublicKeyBytes, clientNonce, serverNonce);
                byte[] signature = _identity.Sign(transcript);

                lock (_authLock)
                {
                    _sessionCrypto?.Dispose();
                    _sessionCrypto = crypto;
                    _pendingClientIdentityPub = clientIdPub;
                    _pendingClientNonce = clientNonce;
                    _pendingServerNonce = serverNonce;
                    _sessionState = HostSessionState.AwaitingAuth;
                }

                byte[] serverHello = PacketBuilder.CreateHandshakeServerHello(
                    _identity.PublicKeyBytes,
                    serverEph.PublicKeyBytes,
                    serverNonce,
                    signature);
                peer.Send(serverHello, DeliveryMethod.ReliableOrdered);
                OnStatusChanged?.Invoke($"🔐 Рукопожатие X25519 завершено (SAS: {crypto.SasDigits}). Ожидание авторизации...");
            }
            catch (Exception ex)
            {
                OnStatusChanged?.Invoke($"❌ Ошибка рукопожатия: {ex.Message}");
                peer.Disconnect();
            }
        }

        private void HandleAuthRequest(NetPeer peer, SessionCrypto crypto, NetDataReader reader)
        {
            if (reader.AvailableBytes < 4) return;
            var mode = (AuthMode)reader.GetByte();
            ushort pwdLen = reader.GetUShort();
            if (pwdLen > 512 || reader.AvailableBytes < pwdLen + 1) return;

            string password = string.Empty;
            if (pwdLen > 0)
            {
                byte[] pwdBytes = new byte[pwdLen];
                reader.GetBytes(pwdBytes, pwdLen);
                password = Encoding.UTF8.GetString(pwdBytes);
                CryptographicOperations.ZeroMemory(pwdBytes);
            }

            byte sigLen = reader.GetByte();
            byte[] clientSig = Array.Empty<byte>();
            if (sigLen > 0)
            {
                if (reader.AvailableBytes < sigLen) return;
                clientSig = new byte[sigLen];
                reader.GetBytes(clientSig, sigLen);
            }

            byte[]? clientPub = _pendingClientIdentityPub;
            byte[]? clientNonce = _pendingClientNonce;
            byte[]? serverNonce = _pendingServerNonce;
            if (clientPub == null || clientNonce == null || serverNonce == null) return;

            string clientId = DeviceIdentity.DeriveVibeId(clientPub);
            string remoteIp = peer.Address.ToString();

            // Verify client identity signature over ("VibeDesk-Auth-v1" || serverNonce || clientNonce)
            bool sigValid = false;
            if (clientSig.Length == DeviceIdentity.SignatureSize)
            {
                byte[] prefix = Encoding.UTF8.GetBytes("VibeDesk-Auth-v1");
                byte[] authMsg = new byte[prefix.Length + 32 + 32];
                prefix.CopyTo(authMsg.AsSpan(0));
                serverNonce.CopyTo(authMsg.AsSpan(prefix.Length));
                clientNonce.CopyTo(authMsg.AsSpan(prefix.Length + 32));
                sigValid = DeviceIdentity.Verify(clientPub, authMsg, clientSig);
            }

            if (!sigValid)
            {
                SendEncrypted(peer, crypto, PacketBuilder.CreateAuthResult(AuthStatus.Rejected, false), DeliveryMethod.ReliableOrdered, true);
                OnStatusChanged?.Invoke($"⛔ Отклонено подключение от {DeviceIdentity.FormatVibeId(clientId)}: недействительная подпись клиента.");
                peer.Disconnect();
                return;
            }

            _ = Task.Run(async () =>
            {
                try
                {
                    // 1. Trusted Key (TOFU) fast path
                    if (mode == AuthMode.TrustedKey)
                    {
                        if (_securityStore.IsTrusted(clientPub, out var trusted) && trusted != null)
                        {
                            ApproveAuthenticatedSession(peer, crypto, clientId, trusted.ViewOnly);
                            return;
                        }
                        // Fallback: ask interactive approval if password is not enabled, or notify client password is required if enabled
                        if (_securityStore.PasswordEnabled && !_rateLimiter.IsPasswordLoginTemporarilyDisabled)
                        {
                            SendEncrypted(peer, crypto, PacketBuilder.CreateAuthResult(AuthStatus.PasswordRequired, false), DeliveryMethod.ReliableOrdered, true);
                            return;
                        }
                    }

                    // 2. Password authentication (inside encrypted tunnel, with Argon2id + Rate Limiting & Lockout)
                    if (mode == AuthMode.Password)
                    {
                        if (_rateLimiter.IsPasswordLoginTemporarilyDisabled)
                        {
                            SendEncrypted(peer, crypto, PacketBuilder.CreateAuthResult(AuthStatus.PasswordTemporarilyDisabled, false, 1800), DeliveryMethod.ReliableOrdered, true);
                            return;
                        }

                        if (!_securityStore.PasswordEnabled)
                        {
                            SendEncrypted(peer, crypto, PacketBuilder.CreateAuthResult(AuthStatus.Rejected, false), DeliveryMethod.ReliableOrdered, true);
                            return;
                        }

                        bool matches = _securityStore.VerifyPassword(password);
                        var attemptResult = _rateLimiter.RecordPasswordAttempt(remoteIp, Convert.ToBase64String(clientPub), matches);

                        if (attemptResult.RequiredDelay > TimeSpan.Zero)
                        {
                            await Task.Delay(attemptResult.RequiredDelay);
                        }

                        if (attemptResult.DistributedBruteforceTriggered)
                        {
                            OnSecurityAlert?.Invoke("⚠️ Обнаружен распределённый перебор пароля! Вход по паролю временно отключён на 30 минут.");
                        }

                        if (attemptResult.Outcome == PasswordAttemptOutcome.Success)
                        {
                            ApproveAuthenticatedSession(peer, crypto, clientId, viewOnly: false);
                            return;
                        }

                        AuthStatus failStatus = attemptResult.Outcome switch
                        {
                            PasswordAttemptOutcome.LockedOut => AuthStatus.LockedOut,
                            PasswordAttemptOutcome.PasswordLoginTemporarilyDisabled => AuthStatus.PasswordTemporarilyDisabled,
                            _ => AuthStatus.InvalidPassword
                        };
                        int retrySec = attemptResult.LockedUntilUtc.HasValue
                            ? Math.Max(1, (int)(attemptResult.LockedUntilUtc.Value - DateTime.UtcNow).TotalSeconds)
                            : 0;

                        SendEncrypted(peer, crypto, PacketBuilder.CreateAuthResult(failStatus, false, retrySec), DeliveryMethod.ReliableOrdered, true);
                        OnStatusChanged?.Invoke($"🔒 Неудачная попытка входа по паролю от {DeviceIdentity.FormatVibeId(clientId)} ({remoteIp}): {failStatus}");
                        return;
                    }

                    // 3. Interactive user approval (default for friends, 30s timeout)
                    lock (_authLock)
                    {
                        if (_sessionState != HostSessionState.AwaitingAuth || _connectedPeer != peer) return;
                        _sessionState = HostSessionState.AwaitingUserApproval;
                    }

                    var handler = AuthorizationHandler;
                    if (handler == null)
                    {
                        SendEncrypted(peer, crypto, PacketBuilder.CreateAuthResult(AuthStatus.Rejected, false), DeliveryMethod.ReliableOrdered, true);
                        peer.Disconnect();
                        return;
                    }

                    var prompt = new HostAuthPrompt
                    {
                        ClientId = clientId,
                        ClientPublicKey = clientPub,
                        ClientFingerprint = DeviceIdentity.ComputeFingerprint(clientPub),
                        SasDisplay = crypto.SasDisplay,
                        RemoteEndPoint = peer.Address.ToString()
                    };

                    var decisionTask = handler(prompt);
                    var timeoutTask = Task.Delay(TimeSpan.FromSeconds(30));
                    var completed = await Task.WhenAny(decisionTask, timeoutTask);

                    if (_connectedPeer != peer || _sessionCrypto != crypto) return;

                    if (completed != decisionTask)
                    {
                        SendEncrypted(peer, crypto, PacketBuilder.CreateAuthResult(AuthStatus.Timeout, false), DeliveryMethod.ReliableOrdered, true);
                        OnStatusChanged?.Invoke($"⏱️ Таймаут подтверждения подключения от {DeviceIdentity.FormatVibeId(clientId)}.");
                        peer.Disconnect();
                        return;
                    }

                    var decision = await decisionTask;
                    if (!decision.Approved)
                    {
                        SendEncrypted(peer, crypto, PacketBuilder.CreateAuthResult(AuthStatus.Rejected, false), DeliveryMethod.ReliableOrdered, true);
                        OnStatusChanged?.Invoke($"🚫 Пользователь отклонил подключение от {DeviceIdentity.FormatVibeId(clientId)}.");
                        peer.Disconnect();
                        return;
                    }

                    if (decision.TrustDevice)
                    {
                        _securityStore.AddOrUpdateTrustedDevice(clientPub, DeviceIdentity.FormatVibeId(clientId), decision.ViewOnly);
                    }

                    ApproveAuthenticatedSession(peer, crypto, clientId, decision.ViewOnly);
                }
                catch
                {
                    try { peer.Disconnect(); } catch { }
                }
            });
        }

        private void ApproveAuthenticatedSession(NetPeer peer, SessionCrypto crypto, string clientId, bool viewOnly)
        {
            lock (_authLock)
            {
                if (_connectedPeer != peer || _sessionCrypto != crypto) return;
                _sessionState = HostSessionState.Authenticated;
                _isViewOnlySession = viewOnly;
                _authenticatedClientId = clientId;
            }

            SendEncrypted(peer, crypto, PacketBuilder.CreateAuthResult(AuthStatus.Approved, viewOnly), DeliveryMethod.ReliableOrdered, true);

            int totalMons = _captureManager?.TotalMonitors ?? MonitorHelper.GetMonitorCount();
            int curMon = _captureManager?.CurrentMonitorIndex ?? 0;
            SendEncrypted(peer, crypto, PacketBuilder.CreateScreenInfo(ScreenWidth, ScreenHeight, (byte)totalMons, (byte)curMon), DeliveryMethod.ReliableOrdered, true);

            string modeStr = viewOnly ? "Только просмотр" : "Полное управление";
            OnStatusChanged?.Invoke($"⚡ Защищённый сеанс открыт для {DeviceIdentity.FormatVibeId(clientId)} ({modeStr})");
            OnSessionAuthenticated?.Invoke(clientId, crypto.SasDisplay, viewOnly);
            OnClientConnected?.Invoke(peer);
        }

        public void UpdateInterfaceIndex(int ifIndex)
        {
            InterfaceIndex = ifIndex;
            if (_netServer.IsRunning)
            {
                StunResolver.ApplySocketOptions(_netServer, ifIndex);
            }
        }

        private void HandleInputEvent(NetDataReader reader)
        {
            if (reader.AvailableBytes < 1) return;
            var inputType = (InputEventType)reader.GetByte();

            switch (inputType)
            {
                case InputEventType.MouseMove:
                    if (reader.AvailableBytes >= 4)
                    {
                        ushort rawX = reader.GetUShort();
                        ushort rawY = reader.GetUShort();
                        double normX = rawX / 65535.0;
                        double normY = rawY / 65535.0;
                        InputSimulator.SendMouseMove(normX, normY);
                    }
                    break;

                case InputEventType.MouseRelative:
                    if (reader.AvailableBytes >= 4)
                    {
                        short dx = reader.GetShort();
                        short dy = reader.GetShort();
                        InputSimulator.SendMouseRelative(dx, dy);
                    }
                    break;

                case InputEventType.MouseDown:
                    if (reader.AvailableBytes >= 1)
                    {
                        var btn = (VibeMouseButton)reader.GetByte();
                        InputSimulator.SendMouseButton(btn, true);
                    }
                    break;

                case InputEventType.MouseUp:
                    if (reader.AvailableBytes >= 1)
                    {
                        var btn = (VibeMouseButton)reader.GetByte();
                        InputSimulator.SendMouseButton(btn, false);
                    }
                    break;

                case InputEventType.MouseWheel:
                    if (reader.AvailableBytes >= 2)
                    {
                        short delta = reader.GetShort();
                        InputSimulator.SendMouseWheel(delta);
                    }
                    break;

                case InputEventType.KeyDown:
                    if (reader.AvailableBytes >= 3)
                    {
                        ushort vk = reader.GetUShort();
                        reader.GetByte(); // isDown flag
                        InputSimulator.SendKey(vk, true);
                    }
                    break;

                case InputEventType.KeyUp:
                    if (reader.AvailableBytes >= 3)
                    {
                        ushort vk = reader.GetUShort();
                        reader.GetByte();
                        InputSimulator.SendKey(vk, false);
                    }
                    break;
            }
        }

        /// <summary>
        /// Initiates a reverse LiteNetLib connection from this host socket toward a waiting client
        /// when asymmetric NAT or firewalls block the client's outgoing connection requests.
        /// </summary>
        public NetPeer? InitiateReverseConnect(IPEndPoint target)
        {
            if (!_netServer.IsRunning || HasClient || _sessionState != HostSessionState.Disconnected) return null;
            if (target.AddressFamily == AddressFamily.InterNetworkV6 && !_netServer.IPv6Enabled) return null;

            var norm = StunResolver.NormalizeEndPoint(target);
            if (norm.Port <= 0 || norm.Port > 65535) return null;

            try
            {
                var peer = _netServer.Connect(norm, ConnectionKey);
                if (peer != null)
                {
                    _reversePeers[peer] = 1;
                }
                return peer;
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// Disconnects any unfinished reverse connection attempts without disturbing an active session.
        /// </summary>
        public void ClearReverseConnectPeers()
        {
            foreach (var p in _reversePeers.Keys)
            {
                if (!ReferenceEquals(p, _connectedPeer))
                {
                    try { _netServer.DisconnectPeerForce(p); } catch { }
                }
            }
            _reversePeers.Clear();
        }

        /// <summary>
        /// Sends UDP NAT hole-punch packets toward a connecting client endpoint.
        /// Fans across neighboring ports only when symmetric NAT or port stepping is indicated.
        /// </summary>
        public void PunchNat(IPEndPoint target, int portStep = 0, bool isSymmetric = false)
        {
            if (!_netServer.IsRunning) return;

            byte[] punch = PacketBuilder.CreatePunch(DeviceId);
            bool expand = isSymmetric || portStep != 0;
            int radius = expand ? 2 : 0;
            StunResolver.SendPunchBurst(_netServer, target, punch, expand ? portStep : 0, radius);
        }

        public void SendClipboard(string text)
        {
            var peer = _connectedPeer;
            var crypto = _sessionCrypto;
            if (peer != null &&
                peer.ConnectionState == ConnectionState.Connected &&
                _sessionState == HostSessionState.Authenticated &&
                crypto != null)
            {
                byte[] packet = PacketBuilder.CreateClipboard(text);
                SendEncrypted(peer, crypto, packet, DeliveryMethod.ReliableOrdered, isReliable: true);
            }
        }

        public void Dispose()
        {
            Stop();
        }
    }
}
