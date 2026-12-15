using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using VibeDesk.Input;
using VibeDesk.Native;
using VibeDesk.Infrastructure;
using VibeDesk.Network;
using VibeDesk.Network.P2P;
using VibeDesk.Network.Protocol;
using VibeDesk.Security;
using VibeDesk.UI;
using VibeDesk.Update;

namespace VibeDesk
{
    public static class ClipHelper
    {
        public static readonly DependencyProperty CornerRadiusProperty =
            DependencyProperty.RegisterAttached(
                "CornerRadius",
                typeof(double),
                typeof(ClipHelper),
                new PropertyMetadata(0.0, OnCornerRadiusChanged));

        public static double GetCornerRadius(DependencyObject obj) => (double)obj.GetValue(CornerRadiusProperty);
        public static void SetCornerRadius(DependencyObject obj, double value) => obj.SetValue(CornerRadiusProperty, value);

        private static void OnCornerRadiusChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is FrameworkElement element)
            {
                element.SizeChanged -= Element_SizeChanged;
                if ((double)e.NewValue > 0)
                {
                    element.SizeChanged += Element_SizeChanged;
                    UpdateClip(element, (double)e.NewValue);
                }
                else
                {
                    element.Clip = null;
                }
            }
        }

        private static void Element_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (sender is FrameworkElement element)
            {
                UpdateClip(element, GetCornerRadius(element));
            }
        }

        private static void UpdateClip(FrameworkElement element, double radius)
        {
            if (element.ActualWidth > 0 && element.ActualHeight > 0)
            {
                var geometry = new RectangleGeometry(new Rect(0, 0, element.ActualWidth, element.ActualHeight), radius, radius);
                geometry.Freeze();
                element.Clip = geometry;
            }
        }
    }

    // ─── Recent connections model ───────────────────────────────────────────────
    public class RecentConnection : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler? PropertyChanged;
        private bool? _isOnline;

        public string DeviceId { get; set; } = "";
        public string? Alias { get; set; }
        public DateTime LastConnected { get; set; }
        public string? LastHostIp { get; set; }
        public int LastHostPort { get; set; }

        [JsonIgnore]
        public bool? IsOnline
        {
            get => _isOnline;
            set
            {
                if (_isOnline != value)
                {
                    _isOnline = value;
                    OnPropertyChanged(nameof(IsOnline));
                    OnPropertyChanged(nameof(StatusBrush));
                    OnPropertyChanged(nameof(StatusSubtitle));
                    OnPropertyChanged(nameof(StatusToolTip));
                }
            }
        }

        [JsonIgnore]
        public Brush StatusBrush => IsOnline switch
        {
            true => new SolidColorBrush(Color.FromRgb(0x4C, 0xAF, 0x50)), // Green
            false => new SolidColorBrush(Color.FromRgb(0x66, 0x5C, 0x56)), // Muted Gray
            null => new SolidColorBrush(Color.FromRgb(0xC2, 0xA8, 0x78))   // Amber checking
        };

        [JsonIgnore]
        public string StatusToolTip => IsOnline switch
        {
            true => "Порт доступен (хост в сети)",
            false => "Недоступен (хост не в сети)",
            null => "Проверка доступности хоста..."
        };

        [JsonIgnore]
        public string FormattedId => DeviceIdentity.IsValidVibeId(DeviceId)
            ? DeviceIdentity.FormatVibeId(DeviceId)
            : DeviceId.Length == 6
                ? $"{DeviceId[..3]} {DeviceId[3..]}"
                : DeviceId;

        [JsonIgnore]
        public string DisplayName => string.IsNullOrWhiteSpace(Alias) ? FormattedId : Alias;

        public void NotifyDisplayChanged()
        {
            OnPropertyChanged(nameof(DisplayName));
            OnPropertyChanged(nameof(StatusSubtitle));
        }

        [JsonIgnore]
        public string LastConnectedStr
        {
            get
            {
                var delta = DateTime.Now - LastConnected;
                if (delta.TotalMinutes < 2) return "только что";
                if (delta.TotalHours < 1) return $"{(int)delta.TotalMinutes} мин. назад";
                if (delta.TotalDays < 1) return $"{(int)delta.TotalHours} ч. назад";
                if (delta.TotalDays < 7) return $"{(int)delta.TotalDays} дн. назад";
                return LastConnected.ToString("dd.MM.yyyy");
            }
        }

        [JsonIgnore]
        public string StatusSubtitle
        {
            get
            {
                string state = IsOnline switch
                {
                    true => "В сети",
                    false => "Не в сети",
                    null => "Проверка..."
                };
                return string.IsNullOrWhiteSpace(Alias)
                    ? $"{state} • {LastConnectedStr}"
                    : $"{FormattedId} • {state} • {LastConnectedStr}";
            }
        }

        [JsonIgnore]
        public ImageSource ThumbnailSource
        {
            get
            {
                try
                {
                    string thumbDir = AppPaths.ThumbnailsDirectory;
                    string safeId = DeviceId.Replace(':', '_').Replace('/', '_').Replace('\\', '_');
                    string thumbFile = Path.Combine(thumbDir, $"{safeId}.jpg");
                    if (!File.Exists(thumbFile))
                    {
                        thumbFile = Path.Combine(thumbDir, $"{DeviceId}.jpg");
                    }
                    if (File.Exists(thumbFile))
                    {
                        var bmp = new BitmapImage();
                        bmp.BeginInit();
                        bmp.CreateOptions = BitmapCreateOptions.IgnoreImageCache;
                        bmp.CacheOption = BitmapCacheOption.OnLoad;
                        bmp.UriSource = new Uri(thumbFile, UriKind.Absolute);
                        bmp.EndInit();
                        bmp.Freeze();
                        return bmp;
                    }
                }
                catch { }

                try
                {
                    var defaultBmp = new BitmapImage();
                    defaultBmp.BeginInit();
                    defaultBmp.CacheOption = BitmapCacheOption.OnLoad;
                    defaultBmp.UriSource = new Uri("pack://application:,,,/Assets/background.jpg");
                    defaultBmp.EndInit();
                    defaultBmp.Freeze();
                    return defaultBmp;
                }
                catch
                {
                    return null!;
                }
            }
        }

        public void NotifyThumbnailChanged()
        {
            OnPropertyChanged(nameof(ThumbnailSource));
        }

        private void OnPropertyChanged(string prop) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(prop));
    }

    public partial class MainWindow : Window
    {
        private readonly DeviceIdentity _identity;
        private readonly SecurityStore _securityStore;
        private readonly SecurityRateLimiter _rateLimiter;
        private readonly AppSettings _appSettings;
        private readonly string _myDeviceId;
        private readonly VibeHost _host;
        private readonly P2PSignaling _signaling;
        private readonly UpdateManager _updateManager = new("Gera9997", "VibeDesk");
        private readonly object _fileLogLock = new();
        private TrayIconManager? _trayManager;
        private UpdateInfo? _latestUpdateInfo;
        private SessionStatusBanner? _sessionBanner;
        private bool _isExplicitExit;
        private bool _hasShownTrayTip;

        private IPEndPoint? _myPublicEndPoint;
        private IPEndPoint? _physicalPublicEndPoint;
        private IPEndPoint? _myIpv6EndPoint;
        private StunNatReport? _stunNatReport;
        private IPAddress? _httpPublicIp;
        private int _mappedUpnpExternalPort;
        private readonly ConcurrentDictionary<string, (CancellationTokenSource Cts, Task LoopTask)> _activeHostPunches = new();
        private readonly ConcurrentDictionary<string, PeerEndpointInfo> _knownHostEndpoints = new();
        private string _myLocalIp = "127.0.0.1";
        private string _myLocalIpv6 = string.Empty;
        private int _myInterfaceIndex = -1;
        private string _lastLoggedLanSignature = string.Empty;
        private System.Threading.CancellationTokenSource? _networkChangeDebounceCts;
        private volatile bool _isInitialized;
        private int _targetFps = 25;
        private float _targetScale = 0.75f;

        // Recent connections
        private ObservableCollection<RecentConnection> _recentConnections = new();
        private static string RecentFilePath => AppPaths.RecentFilePath;

        public MainWindow() : this(startMinimized: false)
        {
        }

        public MainWindow(bool startMinimized)
        {
            InitializeComponent();
            AppPaths.EnsureDirectories();
            CleanupOldLogFiles();

            TxtAppVersion.Text = AppVersion.FullTitle;
            TxtFooterVersion.Text = $"VibeDesk {AppVersion.FullTitle}";
            UpdateManager.CleanupLeftoverBackup();

            _appSettings = new AppSettings();
            _targetScale = Math.Clamp(_appSettings.Data.StreamScale, 0.25f, 1.0f);
            _targetFps = Math.Clamp(_appSettings.Data.StreamFps, 15, 120);

            _identity = DeviceIdentity.LoadOrCreate();
            _securityStore = new SecurityStore();
            _rateLimiter = new SecurityRateLimiter();
            _myDeviceId = _identity.VibeId;
            TxtMyId.Text = _identity.FormattedVibeId;

            LoadRecentConnections();

            _trayManager = new TrayIconManager(
                _myDeviceId,
                () => Dispatcher.InvokeAsync(RestoreFromTray),
                () => Dispatcher.InvokeAsync(CopyMyIdQuietly),
                () => Dispatcher.InvokeAsync(ExitApplication));

            _host = new VibeHost(VibeHost.DefaultPort, _identity, _securityStore, _rateLimiter);
            _signaling = new P2PSignaling(_identity);
            _signaling.OnLog += log =>
            {
                Dispatcher.InvokeAsync(() => AppendLog($"[Signaling] {log}"));
            };
            if (!string.IsNullOrWhiteSpace(_securityStore.CustomSignalingHost))
            {
                _signaling.ConfigureCustomBroker(_securityStore.CustomSignalingHost, _securityStore.CustomSignalingPort, _securityStore.CustomSignalingUseTls);
            }

            _host.AuthorizationHandler = prompt =>
                Dispatcher.InvokeAsync(() => new ConnectionApprovalWindow(prompt).ShowApprovalDialog()).Task;

            _host.OnSessionAuthenticated += (clientId, sas, viewOnly) =>
            {
                Dispatcher.InvokeAsync(() =>
                {
                    _sessionBanner?.CloseBanner();
                    _sessionBanner = new SessionStatusBanner(clientId, sas, viewOnly, () => _host.ForceDisconnectClient());
                    _sessionBanner.Show();
                });
            };

            _host.OnSessionEnded += () =>
            {
                Dispatcher.InvokeAsync(() =>
                {
                    _sessionBanner?.CloseBanner();
                    _sessionBanner = null;
                });
            };

            _host.OnSecurityAlert += alert =>
            {
                Dispatcher.InvokeAsync(() =>
                {
                    AppendLog(alert);
                    VibeMessageBox.Show(this, alert, "Безопасность", MessageBoxButton.OK, MessageBoxImage.Warning);
                });
            };

            Loaded += MainWindow_Loaded;
            Closing += MainWindow_Closing;
            Closed += MainWindow_Closed;
        }

        public void RestoreFromTray()
        {
            Show();
            if (WindowState == WindowState.Minimized)
            {
                WindowState = WindowState.Normal;
            }
            Activate();
            Focus();
        }

        private void CopyMyIdQuietly()
        {
            try
            {
                Clipboard.SetText(_myDeviceId);
                _trayManager?.ShowBalloon("VibeDesk", $"Vibe ID {FormatId(_myDeviceId)} скопирован.");
            }
            catch { }
        }

        private void PrepareForExit()
        {
            _isExplicitExit = true;
            SaveRecentConnections();
            _appSettings.Save();
            _trayManager?.Dispose();
            _trayManager = null;

            _ = Task.Run(() =>
            {
                try { _host.Dispose(); } catch { }
                try { _signaling.Dispose(); } catch { }
            });

            try { (Application.Current as App)?.ReleaseInstanceLockForRestart(); } catch { }
        }

        public void ExitApplication()
        {
            PrepareForExit();
            Close();
        }

        private void MainWindow_Closing(object? sender, CancelEventArgs e)
        {
            if (!_isExplicitExit && _appSettings.Data.MinimizeToTrayOnClose)
            {
                e.Cancel = true;
                Hide();
                if (!_hasShownTrayTip)
                {
                    _hasShownTrayTip = true;
                    _trayManager?.ShowBalloon("VibeDesk работает в фоне", "Нажмите на значок в трее, чтобы открыть окно, или выберите «Выход».");
                }
            }
        }

        private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
        {
            AppendLog("=== Инициализация VibeDesk ===");
            VibeDesk.Native.Win32.PreventSleep();

            _host.DeviceId = _myDeviceId;

            // Silently apply firewall rules if already running elevated
            if (FirewallHelper.IsAdministrator())
            {
                FirewallHelper.AddFirewallRules(elevateIfNeed: false);
            }
            else
            {
                AppendLog("💡 Совет: если к этому ПК не удается подключиться, нажмите кнопку '🛡️ Брандмауэр' для открытия портов.");
            }

            // 1. Находим актуальный LAN IP (IPv4 + глобальный IPv6)
            FindRealLocalIp();

            // 2. Запускаем хост на 0.0.0.0 / [::] (чтобы не ломаться при смене Wi-Fi/роутера)
            StartLocalHost();

            // 3. Выполняем STUN на активном живом сокете хоста (держит реальный NAT-порт открытым)
            await ResolveStunAsync();

            // 4. Регистрируемся в глобальном сигналинге
            _ = InitializeSignalingAsync();

            // 5. Подписываемся на смену сети (Wi-Fi <-> Hotspot <-> VPN) и фоновый рефреш
            NetworkChange.NetworkAddressChanged += OnNetworkAddressChanged;
            _isInitialized = true;
            _ = StartPeriodicStunRefreshAsync();

            // 6. Фоновая проверка обновлений (при старте и каждые 10 минут)
            _ = CheckForUpdatesQuietlyAsync();
            _ = StartPeriodicUpdateCheckAsync();
        }

        private async Task StartPeriodicUpdateCheckAsync()
        {
            while (true)
            {
                await Task.Delay(TimeSpan.FromMinutes(10));
                try
                {
                    if (!_host.HasClient)
                    {
                        await CheckForUpdatesQuietlyAsync();
                    }
                }
                catch { }
            }
        }

        /// <summary>
        /// Периодически (каждые 45 сек) обновляет внешний IP/порт через STUN-запрос по активному сокету хоста.
        /// Если IP/порт изменился (ротация CGNAT, VPN вкл/выкл, смена сети) — обновляет _physicalPublicEndPoint.
        /// </summary>
        private async Task StartPeriodicStunRefreshAsync()
        {
            while (true)
            {
                await Task.Delay(45_000);
                try
                {
                    if (_host.HasClient) continue; // не мешаем активному сеансу

                    var report = _host.GetFreshStunReport(TimeSpan.FromSeconds(25))
                        ?? await _host.QueryStunReportOverActiveSocketAsync(timeoutMs: 1400, waitForMultiple: false);

                    if (report.PrimaryEndPoint != null)
                    {
                        ApplyHostStunReport(report, logUpdate: true);
                    }

                    // Проверяем, не сменился ли LAN IP (логируем только при реальном изменении)
                    Dispatcher.Invoke(() => FindRealLocalIp(logOnlyIfChanged: true));
                }
                catch { }
            }
        }

        private void OnNetworkAddressChanged(object? sender, EventArgs e)
        {
            if (!_isInitialized) return;

            var newCts = new System.Threading.CancellationTokenSource();
            var oldCts = System.Threading.Interlocked.Exchange(ref _networkChangeDebounceCts, newCts);
            try { oldCts?.Cancel(); oldCts?.Dispose(); } catch { }

            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(1000, newCts.Token);
                    if (newCts.Token.IsCancellationRequested) return;

                    await Dispatcher.InvokeAsync(async () =>
                    {
                        bool lanChanged = FindRealLocalIp(logOnlyIfChanged: true);
                        if (lanChanged)
                        {
                            AppendLog("🔄 Обнаружено изменение сети — обновляю маршруты, STUN и сигналинг...");
                        }

                        _host.UpdateInterfaceIndex(_myInterfaceIndex);
                        _physicalPublicEndPoint = null;
                        _myPublicEndPoint = null;
                        _myIpv6EndPoint = null;
                        _stunNatReport = null;
                        _httpPublicIp = null;
                        _mappedUpnpExternalPort = 0;

                        if (!_host.HasClient)
                        {
                            await ResolveStunAsync();
                            TryOpenUpnpPort(_host.Port);
                            _ = _signaling.RefreshConnectionsOnNetworkChangeAsync();
                        }
                    });
                }
                catch { }
            });
        }

        private void MainWindow_Closed(object? sender, EventArgs e)
        {
            try
            {
                NetworkChange.NetworkAddressChanged -= OnNetworkAddressChanged;
                _networkChangeDebounceCts?.Cancel();
                _networkChangeDebounceCts?.Dispose();
                foreach (var kv in _activeHostPunches)
                {
                    try { kv.Value.Cts.Cancel(); } catch { }
                }
                _activeHostPunches.Clear();
                SaveRecentConnections();
                _appSettings.Save();
                _trayManager?.Dispose();
                _trayManager = null;
                _sessionBanner?.CloseBanner();
                VibeDesk.Native.Win32.AllowSleep();
                Task.Run(() =>
                {
                    try { _host.Dispose(); } catch { }
                    try { _signaling.Dispose(); } catch { }
                });
            }
            catch { }
            finally
            {
                try { Application.Current?.Shutdown(0); } catch { }
                Environment.Exit(0);
            }
        }

        private static string FormatId(string id) => DeviceIdentity.FormatVibeId(id);

        private static readonly string[] VirtualAdapterKeywords =
        {
            "xray", "outline", "tap", "tun", "wintun", "utun", "docker", "vethernet",
            "wsl", "virtual", "hyper-v", "vpn", "vmware", "virtualbox", "vbox",
            "tailscale", "zerotier", "wireguard", "radmin", "hamachi", "warp",
            "cloudflare", "clash", "sing-box", "nekoray", "v2ray", "amnezia",
            "proton", "nordlynx", "mullvad", "openvpn", "softether"
        };

        private static bool IsVirtualOrTunnelAdapter(string name, string desc)
        {
            foreach (string kw in VirtualAdapterKeywords)
            {
                if (name.Contains(kw) || desc.Contains(kw))
                    return true;
            }
            return name == "wg" || name.StartsWith("wg0") || name.StartsWith("wg-");
        }

        private static bool IsDisallowedLanIpv4(IPAddress addr)
        {
            if (addr.AddressFamily != AddressFamily.InterNetwork || IPAddress.IsLoopback(addr))
                return true;

            byte[] b = addr.GetAddressBytes();
            if (b[0] == 169 && b[1] == 254) return true; // APIPA
            if (b[0] == 172 && (b[1] == 18 || b[1] == 19)) return true; // Docker bridge
            if (b[0] == 198 && (b[1] == 18 || b[1] == 19)) return true; // Fake-IP TUN (Clash/sing-box)
            return false;
        }

        private static bool IsGlobalIpv6(IPAddress addr)
        {
            if (addr.AddressFamily != AddressFamily.InterNetworkV6) return false;
            if (IPAddress.IsLoopback(addr) || addr.IsIPv6LinkLocal || addr.IsIPv6SiteLocal || addr.IsIPv6Multicast || addr.IsIPv6Teredo)
                return false;

            byte[] b = addr.GetAddressBytes();
            // Skip ULA fc00::/7
            if ((b[0] & 0xFE) == 0xFC) return false;
            return true;
        }

        private bool FindRealLocalIp(bool logOnlyIfChanged = false)
        {
            int port = _host.Port > 0 ? _host.Port : 15890;
            string prevSig = _lastLoggedLanSignature;

            try
            {
                var candidates = new List<(int Score, string AdapterName, string Ipv4, int IfIndex, string Ipv6)>();
                string? fallbackGlobalIpv6 = null;

                var interfaces = NetworkInterface.GetAllNetworkInterfaces()
                    .Where(ni => ni.OperationalStatus == OperationalStatus.Up &&
                                 ni.NetworkInterfaceType != NetworkInterfaceType.Loopback);

                foreach (var ni in interfaces)
                {
                    string name = ni.Name.ToLowerInvariant();
                    string desc = ni.Description.ToLowerInvariant();

                    if (IsVirtualOrTunnelAdapter(name, desc))
                        continue;

                    var ipProps = ni.GetIPProperties();
                    int ifIndex = 0;
                    bool hasGatewayV4 = false;

                    try
                    {
                        var ipv4Props = ipProps.GetIPv4Properties();
                        if (ipv4Props != null)
                            ifIndex = ipv4Props.Index;

                        hasGatewayV4 = ipProps.GatewayAddresses.Any(g =>
                            g.Address.AddressFamily == AddressFamily.InterNetwork &&
                            !IPAddress.Any.Equals(g.Address));
                    }
                    catch { }

                    string? nicGlobalV6 = null;
                    foreach (var ua in ipProps.UnicastAddresses)
                    {
                        if (nicGlobalV6 == null && IsGlobalIpv6(ua.Address))
                        {
                            nicGlobalV6 = StunResolver.NormalizeAddress(ua.Address).ToString();
                            fallbackGlobalIpv6 ??= nicGlobalV6;
                        }
                    }

                    bool isPhysical = ni.NetworkInterfaceType == NetworkInterfaceType.Wireless80211 ||
                                      ni.NetworkInterfaceType == NetworkInterfaceType.Ethernet;

                    foreach (var ua in ipProps.UnicastAddresses)
                    {
                        if (IsDisallowedLanIpv4(ua.Address))
                            continue;

                        byte[] b = ua.Address.GetAddressBytes();
                        bool isCgnatRange = b[0] == 100 && b[1] >= 64 && b[1] <= 127;

                        int score = 0;
                        if (isPhysical) score += 20;
                        if (hasGatewayV4) score += 40;
                        if (!isCgnatRange) score += 10;
                        if (nicGlobalV6 != null) score += 2;

                        candidates.Add((score, ni.Name, ua.Address.ToString(), ifIndex, nicGlobalV6 ?? ""));
                    }
                }

                if (candidates.Count > 0)
                {
                    var best = candidates.OrderByDescending(c => c.Score).First();
                    _myInterfaceIndex = best.IfIndex;
                    _myLocalIp = best.Ipv4;
                    _myLocalIpv6 = !string.IsNullOrEmpty(best.Ipv6) ? best.Ipv6 : (fallbackGlobalIpv6 ?? "");

                    string sig = $"{_myLocalIp}|{_myInterfaceIndex}|{_myLocalIpv6}";
                    bool changed = sig != prevSig;
                    _lastLoggedLanSignature = sig;

                    TxtLocalIp.Text = $"{_myLocalIp}:{port}";
                    if (!logOnlyIfChanged || changed)
                    {
                        string v6Note = string.IsNullOrEmpty(_myLocalIpv6) ? "" : $", IPv6: [{_myLocalIpv6}]";
                        AppendLog($"🌐 Физический LAN IP найден через '{best.AdapterName}' (ifIndex {_myInterfaceIndex}): {_myLocalIp}{v6Note}");
                    }
                    return changed;
                }
            }
            catch (Exception ex)
            {
                AppendLog($"[Сеть] Ошибка поиска LAN IP: {ex.Message}");
            }

            string fallbackSig = $"127.0.0.1|0|{_myLocalIpv6}";
            bool fallbackChanged = fallbackSig != prevSig;
            _lastLoggedLanSignature = fallbackSig;
            _myInterfaceIndex = 0;
            _myLocalIp = "127.0.0.1";
            TxtLocalIp.Text = $"127.0.0.1:{port}";
            if (!logOnlyIfChanged || fallbackChanged)
            {
                AppendLog("⚠️ Физический LAN адаптер не найден, используется 127.0.0.1");
            }
            return fallbackChanged;
        }

        private void ApplyHostStunReport(StunNatReport report, bool logUpdate)
        {
            _stunNatReport = report;
            if (report.Ipv4EndPoint != null)
            {
                var normalizedV4 = StunResolver.NormalizeEndPoint(report.Ipv4EndPoint);
                bool changed = _physicalPublicEndPoint == null || !_physicalPublicEndPoint.Equals(normalizedV4);
                _physicalPublicEndPoint = normalizedV4;
                _myPublicEndPoint = normalizedV4;
                TxtPublicEndpoint.Text = report.Ipv6EndPoint != null
                    ? $"{normalizedV4} | IPv6"
                    : $"{normalizedV4}";

                if (logUpdate && changed)
                {
                    AppendLog($"🔄 [NAT] Внешний STUN endpoint обновился: {normalizedV4} ({report.Message})");
                }
            }

            if (report.Ipv6EndPoint != null)
            {
                var normalizedV6 = StunResolver.NormalizeEndPoint(report.Ipv6EndPoint);
                bool v6Changed = _myIpv6EndPoint == null || !_myIpv6EndPoint.Equals(normalizedV6);
                _myIpv6EndPoint = normalizedV6;
                if (report.Ipv4EndPoint == null)
                {
                    _myPublicEndPoint ??= normalizedV6;
                    TxtPublicEndpoint.Text = $"{normalizedV6}";
                }
                if (logUpdate && v6Changed)
                {
                    AppendLog($"🌐 [IPv6] Внешний IPv6 endpoint: {normalizedV6}");
                }
            }
        }

        private async Task ResolveStunAsync()
        {
            TxtPublicEndpoint.Text = "STUN поиск...";
            AppendLog("🔍 Запрос STUN (Cloudflare / Google / STUN protocol) на активном сокете...");

            var httpTask = StunResolver.GetPublicIpHttpAsync(1500);
            var report = await _host.QueryStunReportOverActiveSocketAsync(timeoutMs: 1400, waitForMultiple: true);

            if (report.PrimaryEndPoint == null && _host.InterfaceIndex > 0)
            {
                AppendLog("ℹ️ [STUN] На физическом интерфейсе ответа нет, пробуем системную маршрутизацию (OS route)...");
                _host.UpdateInterfaceIndex(0);
                var fallbackReport = await _host.QueryStunReportOverActiveSocketAsync(timeoutMs: 1200, waitForMultiple: true);
                if (fallbackReport.PrimaryEndPoint != null)
                {
                    report = fallbackReport;
                    AppendLog("✅ [STUN] Системная маршрутизация сработала (ifIndex 0).");
                }
                else
                {
                    _host.UpdateInterfaceIndex(_myInterfaceIndex);
                }
            }

            var httpIp = await httpTask;
            if (httpIp != null)
            {
                _httpPublicIp = StunResolver.NormalizeAddress(httpIp);
            }

            ApplyHostStunReport(report, logUpdate: false);

            if (report.PrimaryEndPoint != null)
            {
                AppendLog($"✅ {report.Message}");
                if (_httpPublicIp != null && report.Ipv4EndPoint != null && !_httpPublicIp.Equals(report.Ipv4EndPoint.Address))
                {
                    AppendLog($"ℹ️ [Сеть] HTTP IP ({_httpPublicIp}) отличается от UDP STUN ({report.Ipv4EndPoint.Address}) — активен прокси/VPN для HTTP, UDP идет напрямую.");
                }
                return;
            }

            if (_httpPublicIp != null)
            {
                int advertisedPort = _mappedUpnpExternalPort > 0 ? _mappedUpnpExternalPort : _host.Port;
                var fallbackEp = new IPEndPoint(_httpPublicIp, advertisedPort);
                _myPublicEndPoint = fallbackEp;
                TxtPublicEndpoint.Text = $"{fallbackEp.Address}:{fallbackEp.Port}";
                AppendLog($"⚠️ STUN не ответил; внешний HTTP IP определен: {_httpPublicIp} (UDP порт {advertisedPort})");
            }
            else if (!string.IsNullOrEmpty(_myLocalIpv6))
            {
                TxtPublicEndpoint.Text = $"[{_myLocalIpv6}]";
                AppendLog($"ℹ️ IPv4 STUN/HTTP недоступны, доступен IPv6: [{_myLocalIpv6}]");
            }
            else
            {
                TxtPublicEndpoint.Text = "Локальный режим";
                AppendLog("⚠️ Не удалось определить внешний IP, работа в локальной сети.");
            }
        }

        private void TryOpenUpnpPort(int port)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    var result = await NatPortMapper.TryOpenUdpPortAsync(port, _myLocalIp);
                    if (result.Success)
                    {
                        _mappedUpnpExternalPort = result.MappedExternalPort;
                        _ = Dispatcher.InvokeAsync(() => AppendLog($"⚡ [{result.Protocol}] {result.Message}"));
                    }
                    else
                    {
                        _ = Dispatcher.InvokeAsync(() => AppendLog($"ℹ️ [NAT Map] {result.Message}"));
                    }
                }
                catch (Exception ex)
                {
                    _ = Dispatcher.InvokeAsync(() => AppendLog($"ℹ️ [NAT Map] Ошибка: {ex.Message}"));
                }
            });
        }

        private void StartLocalHost()
        {
            _host.OnStatusChanged += msg =>
            {
                Dispatcher.InvokeAsync(() =>
                {
                    TxtHostStatus.Text = _host.HasClient ? "Сеанс активен" : "Ожидание подключения...";
                    IndicatorHost.Background = _host.HasClient ? new SolidColorBrush(Color.FromRgb(0x00, 0xE5, 0xFF)) : new SolidColorBrush(Color.FromRgb(0x00, 0xC8, 0x53));
                    TxtCaptureEngine.Text = $"{_host.ActiveCaptureEngine} ({(int)(_targetScale * 100)}% / {_targetFps} FPS)";
                    AppendLog($"[Хост] {msg}");
                });
            };

            _host.InterfaceIndex = _myInterfaceIndex;
            bool started = _host.Start(_targetFps, jpegQuality: 55, scale: _targetScale, bindIp: "", maxBitrateKbps: 3500);
            if (started)
            {
                TryOpenUpnpPort(_host.Port);
                TxtCaptureEngine.Text = $"{_host.ActiveCaptureEngine} ({(int)(_targetScale * 100)}% / {_targetFps} FPS)";
                TxtHostStatus.Text = "Ожидание подключения...";
                AppendLog($"⚡ Хост слушает UDP порт {_host.Port}. Захват: {_host.ActiveCaptureEngine} ({(int)(_targetScale * 100)}% / {_targetFps} FPS)");
            }
            else
            {
                TxtHostStatus.Text = "Ошибка запуска хоста";
                IndicatorHost.Background = new SolidColorBrush(Color.FromRgb(0xD5, 0x00, 0x00));
                AppendLog($"❌ Не удалось запустить хост на порту {_host.Port}!");
            }
        }

        private void CmbResolution_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (CmbResolution == null || _host == null) return;
            _targetScale = CmbResolution.SelectedIndex switch
            {
                0 => 1.0f,   // 100%
                1 => 0.75f,  // 75%
                2 => 0.50f,  // 50%
                3 => 0.33f,  // 33%
                _ => 1.0f
            };
            _host.SetStreamSettings(_targetScale, _targetFps, 70);
            _appSettings.Data.StreamScale = _targetScale;
            _appSettings.Save();
            TxtCaptureEngine.Text = $"{_host.ActiveCaptureEngine} ({(int)(_targetScale * 100)}% / {_targetFps} FPS)";
        }

        private void CmbFps_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (CmbFps == null || _host == null) return;
            _targetFps = CmbFps.SelectedIndex switch
            {
                0 => 120, // 120 FPS
                1 => 60,  // 60 FPS
                2 => 30,  // 30 FPS
                _ => 60
            };
            _host.SetStreamSettings(_targetScale, _targetFps, 70);
            _appSettings.Data.StreamFps = _targetFps;
            _appSettings.Save();
            TxtCaptureEngine.Text = $"{_host.ActiveCaptureEngine} ({(int)(_targetScale * 100)}% / {_targetFps} FPS)";
        }

        private PeerEndpointInfo BuildHostEndpointInfo(string requestId, StunNatReport? report, IPAddress? httpIp)
        {
            var v4Ep = report?.Ipv4EndPoint ?? _physicalPublicEndPoint;
            var v6Ep = report?.Ipv6EndPoint ?? _myIpv6EndPoint;
            var effectiveHttpIp = httpIp != null ? StunResolver.NormalizeAddress(httpIp) : _httpPublicIp;

            int advertisedPort = _mappedUpnpExternalPort > 0 ? _mappedUpnpExternalPort : _host.Port;
            string stunIpStr = v4Ep != null ? StunResolver.NormalizeAddress(v4Ep.Address).ToString() : "";
            int stunPort = v4Ep?.Port ?? 0;

            string httpIpStr = effectiveHttpIp?.ToString() ?? "";
            string pubIpStr = !string.IsNullOrEmpty(httpIpStr) ? httpIpStr : stunIpStr;
            int pubPort = (!string.IsNullOrEmpty(httpIpStr) && httpIpStr != stunIpStr)
                ? advertisedPort
                : (stunPort > 0 ? stunPort : advertisedPort);

            string ipv6IpStr = v6Ep != null ? StunResolver.NormalizeAddress(v6Ep.Address).ToString() : _myLocalIpv6;
            int ipv6Port = v6Ep != null && v6Ep.Port > 0 ? v6Ep.Port : _host.Port;

            return new PeerEndpointInfo
            {
                DeviceId = _myDeviceId,
                RequestId = requestId,
                PublicIp = pubIpStr,
                PublicPort = pubPort,
                PhysicalPublicIp = stunIpStr,
                PhysicalPublicPort = stunPort,
                LocalIp = _myLocalIp,
                LocalPort = _host.Port,
                Ipv6Ip = ipv6IpStr,
                Ipv6Port = ipv6Port,
                NatIsSymmetric = report?.IsSymmetric ?? _stunNatReport?.IsSymmetric ?? false,
                NatPortStep = report?.PortStep ?? _stunNatReport?.PortStep ?? 0
            };
        }

        private async Task InitializeSignalingAsync()
        {
            AppendLog("📡 Подключение к глобальной сети VibeDesk (MQTT)...");

            try
            {
                await _signaling.RegisterHostAsync(_myDeviceId, async clientReq =>
                {
                // Disable anonymous IsProbe: respond ONLY to trusted devices or known peers with valid signed identity
                if (clientReq.IsProbe)
                {
                    string reqNormId = DeviceIdentity.NormalizeVibeId(clientReq.DeviceId);
                    bool knownPeer = _securityStore.IsTrustedBase64(clientReq.IdentityPublicKeyBase64) ||
                                     _recentConnections.Any(r => DeviceIdentity.NormalizeVibeId(r.DeviceId) == reqNormId);
                    if (!knownPeer)
                    {
                        return null;
                    }

                    var probeHttp = _httpPublicIp ?? await StunResolver.GetPublicIpHttpAsync(1500);
                    return BuildHostEndpointInfo(clientReq.RequestId, _host.LatestNatReport ?? _stunNatReport, probeHttp);
                }

                // Host MQTT Rate Limiting (max 5 req/min globally, 2 req/min per ClientId)
                if (!_rateLimiter.TryAllowSignalingRequest(clientReq.DeviceId))
                {
                    _ = Dispatcher.InvokeAsync(() => AppendLog($"🛡️ [RateLimit] Отклонён частый запрос сигналинга от ID {FormatId(clientReq.DeviceId)}."));
                    return null;
                }

                _ = Dispatcher.InvokeAsync(() =>
                {
                    AppendLog($"📩 Получен подписанный запрос на сеанс от пира ID {FormatId(clientReq.DeviceId)}");
                    AppendLog($"   -> Клиент локальный IP: {clientReq.LocalIp}:{clientReq.LocalPort}");
                    if (!string.IsNullOrEmpty(clientReq.PhysicalPublicIp))
                    {
                        AppendLog($"   -> Клиент STUN IP: {clientReq.PhysicalPublicIp}:{clientReq.PhysicalPublicPort}" +
                                  (clientReq.NatIsSymmetric ? $" (SymNAT step={clientReq.NatPortStep})" : ""));
                    }
                    AppendLog($"   -> Клиент публичный IP: {clientReq.PublicIp}:{clientReq.PublicPort}" +
                              (!string.IsNullOrEmpty(clientReq.Ipv6Ip) ? $", IPv6: [{clientReq.Ipv6Ip}]:{clientReq.Ipv6Port}" : "") +
                              (clientReq.NatIsSymmetric ? $" (SymNAT step={clientReq.NatPortStep})" : ""));
                });

                // Resolve host STUN + HTTP endpoints FIRST so responseInfo goes over MQTT before PunchNat blasts client's NAT
                StunNatReport? report = _host.GetFreshStunReport(TimeSpan.FromSeconds(30));
                IPAddress? httpIp = _httpPublicIp;

                if (report == null)
                {
                    var stunTask = _host.QueryStunReportOverActiveSocketAsync(timeoutMs: 900, waitForMultiple: true);
                    var httpTask = httpIp == null ? StunResolver.GetPublicIpHttpAsync(900) : Task.FromResult<IPAddress?>(httpIp);
                    await Task.WhenAll(stunTask, httpTask);
                    report = stunTask.Result;
                    httpIp = httpTask.Result;
                }
                else if (httpIp == null)
                {
                    httpIp = await StunResolver.GetPublicIpHttpAsync(700);
                }

                if (httpIp != null)
                {
                    _httpPublicIp = StunResolver.NormalizeAddress(httpIp);
                }

                if (report != null)
                {
                    _ = Dispatcher.InvokeAsync(() => ApplyHostStunReport(report, logUpdate: false));
                }

                // Обновляем локальный IP на случай смены сети (без дублей в логе)
                bool lanChanged = Dispatcher.Invoke(() => FindRealLocalIp(logOnlyIfChanged: true));
                if (lanChanged && !_host.HasClient)
                {
                    _host.UpdateInterfaceIndex(_myInterfaceIndex);
                }

                var responseInfo = BuildHostEndpointInfo(clientReq.RequestId, report, _httpPublicIp);

                // Логируем если обнаружен VPN (HTTP IP отличается от STUN IP)
                if (!string.IsNullOrEmpty(_httpPublicIp?.ToString()) &&
                    !string.IsNullOrEmpty(responseInfo.PhysicalPublicIp) &&
                    _httpPublicIp!.ToString() != responseInfo.PhysicalPublicIp)
                {
                    _ = Dispatcher.InvokeAsync(() => AppendLog($"ℹ️ [VPN] HTTP IP={_httpPublicIp}, UDP STUN={responseInfo.PhysicalPublicIp}. Передаём оба адреса клиенту."));
                }

                // Build deduplicated punch targets (IPv6 + STUN v4 + Public/HTTP + LAN)
                var punchTargets = new List<(IPEndPoint Endpoint, int PortStep, bool IsSymmetric)>();
                var seenTargets = new HashSet<IPEndPoint>();

                void AddPunchTarget(string ipStr, int port, int step, bool sym)
                {
                    if (!IPAddress.TryParse(ipStr, out var parsed) || port <= 0 || port > 65535)
                        return;
                    var ep = StunResolver.NormalizeEndPoint(new IPEndPoint(parsed, port));
                    bool isSymTarget = !IsPrivateIp(ep.Address) && (sym || step != 0);
                    if (seenTargets.Add(ep))
                        punchTargets.Add((ep, isSymTarget ? step : 0, isSymTarget));
                }

                AddPunchTarget(clientReq.Ipv6Ip, clientReq.Ipv6Port > 0 ? clientReq.Ipv6Port : VibeClient.DefaultClientPort, 0, false);
                AddPunchTarget(clientReq.PhysicalPublicIp, clientReq.PhysicalPublicPort, clientReq.NatPortStep, clientReq.NatIsSymmetric);
                AddPunchTarget(clientReq.PublicIp, clientReq.PublicPort, clientReq.NatPortStep, clientReq.NatIsSymmetric);
                if (clientReq.PublicPort <= 0 || clientReq.NatIsSymmetric)
                {
                    AddPunchTarget(clientReq.PublicIp, VibeClient.DefaultClientPort, 0, clientReq.NatIsSymmetric);
                }
                AddPunchTarget(clientReq.LocalIp, clientReq.LocalPort, 0, false);

                string punchClientKey = DeviceIdentity.NormalizeVibeId(clientReq.DeviceId);
                if (_activeHostPunches.TryRemove(punchClientKey, out var oldPunch))
                {
                    try { oldPunch.Cts.Cancel(); } catch { }
                    try { await Task.WhenAny(oldPunch.LoopTask, Task.Delay(150)); } catch { }
                }

                if (punchTargets.Count > 0 && _rateLimiter.TryAcquirePunchSlot())
                {
                    bool reverseMode = clientReq.ReverseConnect;
                    var punchCts = new CancellationTokenSource(TimeSpan.FromSeconds(12));
                    Task loopTask = Task.Run(async () =>
                    {
                        int reverseTick = 0;
                        try
                        {
                            // Delay slightly on normal requests so MQTT responseInfo reaches client first
                            if (!reverseMode)
                            {
                                try { await Task.Delay(350, punchCts.Token); } catch { return; }
                            }

                            while (!punchCts.Token.IsCancellationRequested && !_host.HasClient)
                            {
                                foreach (var (ep, step, sym) in punchTargets)
                                {
                                    _host.PunchNat(ep, step, sym);
                                    if (reverseMode && reverseTick == 1)
                                    {
                                        _host.InitiateReverseConnect(ep);
                                    }
                                }
                                reverseTick++;
                                try { await Task.Delay(100, punchCts.Token); } catch { break; }
                            }
                        }
                        finally
                        {
                            if (!_host.HasClient)
                            {
                                _host.ClearReverseConnectPeers();
                            }
                            _activeHostPunches.TryRemove(punchClientKey, out _);
                            _rateLimiter.ReleasePunchSlot();
                            try { punchCts.Dispose(); } catch { }
                        }
                    });
                    _activeHostPunches[punchClientKey] = (punchCts, loopTask);
                    string punchModeLabel = reverseMode ? "встречный Reverse-P2P + UDP-punch" : "встречный UDP-punch";
                    _ = Dispatcher.InvokeAsync(() => AppendLog($"🥊 [Хост] Запущен {punchModeLabel} по адресам клиента ({punchTargets.Count} эндпоинтов)..."));
                }
                else if (punchTargets.Count > 0)
                {
                    _ = Dispatcher.InvokeAsync(() => AppendLog("🛡️ [RateLimit] Достигнут лимит одновременных UDP-punch сессий."));
                }

                return responseInfo;
                });
            }
            catch (Exception ex)
            {
                AppendLog($"❌ [Signaling] Ошибка инициализации сигналинга: {ex.Message}");
            }
        }

        private async void BtnConnect_Click(object sender, RoutedEventArgs e)
        {
            string target = TxtRemoteAddress.Text.Trim();
            await ConnectToTargetAsync(target);
        }

        private List<(IPEndPoint Endpoint, int PortStep, bool IsPredictedExtra)> BuildClientCandidateEndpoints(
            PeerEndpointInfo hostInfo,
            IPEndPoint? incomingPunch,
            bool isLocal)
        {
            var result = new List<(IPEndPoint Endpoint, int PortStep, bool IsPredictedExtra)>();
            var seen = new HashSet<IPEndPoint>();

            void Add(string? ipStr, int port, int portStep, bool isPredicted = false)
            {
                if (string.IsNullOrWhiteSpace(ipStr) || port <= 0 || port > 65535) return;
                if (!IPAddress.TryParse(ipStr, out var addr)) return;
                var ep = StunResolver.NormalizeEndPoint(new IPEndPoint(addr, port));
                if (seen.Add(ep))
                {
                    result.Add((ep, portStep, isPredicted));
                }
            }

            if (incomingPunch != null)
            {
                var normPunch = StunResolver.NormalizeEndPoint(incomingPunch);
                if (seen.Add(normPunch))
                    result.Add((normPunch, 0, false));
            }

            if (isLocal && !string.IsNullOrEmpty(hostInfo.LocalIp) && hostInfo.LocalIp != "127.0.0.1")
            {
                Add(hostInfo.LocalIp, hostInfo.LocalPort, 0);
            }

            if (!string.IsNullOrEmpty(hostInfo.Ipv6Ip))
            {
                int v6Port = hostInfo.Ipv6Port > 0 ? hostInfo.Ipv6Port : VibeHost.DefaultPort;
                Add(hostInfo.Ipv6Ip, v6Port, 0);
            }

            if (!string.IsNullOrEmpty(hostInfo.PhysicalPublicIp) && hostInfo.PhysicalPublicPort > 0)
            {
                Add(hostInfo.PhysicalPublicIp, hostInfo.PhysicalPublicPort, hostInfo.NatPortStep);
            }

            if (!string.IsNullOrEmpty(hostInfo.PhysicalPublicIp))
            {
                Add(hostInfo.PhysicalPublicIp, VibeHost.DefaultPort, 0);
            }

            if (!string.IsNullOrEmpty(hostInfo.PublicIp) && hostInfo.PublicPort > 0)
            {
                Add(hostInfo.PublicIp, hostInfo.PublicPort, hostInfo.NatPortStep);
            }

            if (!string.IsNullOrEmpty(hostInfo.PublicIp))
            {
                Add(hostInfo.PublicIp, VibeHost.DefaultPort, 0);
            }

            if (hostInfo.NatIsSymmetric && hostInfo.NatPortStep != 0)
            {
                string symIp = !string.IsNullOrEmpty(hostInfo.PhysicalPublicIp) ? hostInfo.PhysicalPublicIp : hostInfo.PublicIp;
                int symBasePort = hostInfo.PhysicalPublicPort > 0 ? hostInfo.PhysicalPublicPort : hostInfo.PublicPort;
                if (!string.IsNullOrEmpty(symIp) && symBasePort > 1024 && symBasePort < 65535)
                {
                    foreach (int predictedPort in StunResolver.BuildPredictedPortTargets(symBasePort, hostInfo.NatPortStep, radius: 1).Take(4))
                    {
                        Add(symIp, predictedPort, 0, isPredicted: true);
                    }
                }
            }

            if (!isLocal && !string.IsNullOrEmpty(hostInfo.LocalIp) && hostInfo.LocalIp != "127.0.0.1")
            {
                Add(hostInfo.LocalIp, hostInfo.LocalPort, 0);
            }

            return result;
        }

        private VibeClient CreateConfiguredClient(string targetHostId, int preferredPort, int interfaceIndex, Action<IPEndPoint> onClientPunch)
        {
            var client = new VibeClient(_identity)
            {
                ExpectedHostVibeId = targetHostId,
                InterfaceIndex = interfaceIndex
            };
            client.Start(preferredPort);
            client.OnStatusChanged += status => Dispatcher.InvokeAsync(() => AppendLog($"[Клиент] {status}"));
            client.OnPunchReceived += ep =>
            {
                var norm = StunResolver.NormalizeEndPoint(ep);
                onClientPunch(norm);
                client.TryAddParallelTarget(norm);
            };
            client.OnPunchAckReceived += ep =>
            {
                var norm = StunResolver.NormalizeEndPoint(ep);
                onClientPunch(norm);
                client.TryAddParallelTarget(norm);
            };
            client.OnMitmWarning += warn => Dispatcher.InvokeAsync(() =>
                VibeMessageBox.Show(this, warn, "Предупреждение безопасности", MessageBoxButton.OK, MessageBoxImage.Error));
            return client;
        }

        private PeerEndpointInfo BuildClientEndpointInfo(VibeClient client, StunNatReport? report, IPAddress? httpIp)
        {
            int clientLocalPort = client.LocalPort > 0 ? client.LocalPort : VibeClient.DefaultClientPort;
            string cStunIp = report?.Ipv4EndPoint != null
                ? StunResolver.NormalizeAddress(report.Ipv4EndPoint.Address).ToString()
                : "";
            int cStunPort = report?.Ipv4EndPoint?.Port ?? 0;
            string cHttpStr = httpIp != null ? StunResolver.NormalizeAddress(httpIp).ToString() : "";
            string cPubIp = !string.IsNullOrEmpty(cHttpStr) ? cHttpStr : cStunIp;
            int cPubPort = (!string.IsNullOrEmpty(cHttpStr) && cHttpStr != cStunIp)
                ? clientLocalPort
                : (cStunPort > 0 ? cStunPort : clientLocalPort);
            string cV6Ip = report?.Ipv6EndPoint != null
                ? StunResolver.NormalizeAddress(report.Ipv6EndPoint.Address).ToString()
                : _myLocalIpv6;
            int cV6Port = report?.Ipv6EndPoint != null && report.Ipv6EndPoint.Port > 0
                ? report.Ipv6EndPoint.Port
                : clientLocalPort;

            return new PeerEndpointInfo
            {
                DeviceId = _myDeviceId,
                PublicIp = cPubIp,
                PublicPort = cPubPort,
                PhysicalPublicIp = cStunIp,
                PhysicalPublicPort = cStunPort,
                LocalIp = _myLocalIp,
                LocalPort = clientLocalPort,
                Ipv6Ip = cV6Ip,
                Ipv6Port = cV6Port,
                NatIsSymmetric = report?.IsSymmetric ?? false,
                NatPortStep = report?.PortStep ?? 0
            };
        }

        private static string FormatEndpointLabel(PeerEndpointInfo info)
        {
            if (!string.IsNullOrEmpty(info.PhysicalPublicIp) && info.PhysicalPublicPort > 0)
                return $"{info.PhysicalPublicIp}:{info.PhysicalPublicPort}";
            if (!string.IsNullOrEmpty(info.PublicIp) && info.PublicPort > 0)
                return $"{info.PublicIp}:{info.PublicPort}";
            return $"{info.LocalIp}:{info.LocalPort}";
        }

        private async Task<bool> RunClientPunchAndConnectAsync(
            VibeClient client,
            PeerEndpointInfo hostInfo,
            int timeoutMs,
            Func<(IPEndPoint? LastPunch, DateTime LastPunchUtc)> getClientPunchState)
        {
            bool isLocal = IsDirectLanAccessible(hostInfo);
            var (initialPunch, _) = getClientPunchState();
            var candidates = BuildClientCandidateEndpoints(hostInfo, initialPunch, isLocal);
            var raceTargets = candidates.Select(c => c.Endpoint).ToList();
            var punchOnlyTargets = candidates
                .Where(c => !c.IsPredictedExtra && (isLocal || !IsPrivateIp(c.Endpoint.Address)))
                .ToList();
            if (punchOnlyTargets.Count == 0)
            {
                punchOnlyTargets = candidates.Where(c => !c.IsPredictedExtra).ToList();
            }

            using var clientPunchCts = new CancellationTokenSource(TimeSpan.FromSeconds(Math.Max(6, (timeoutMs / 1000) + 4)));
            _ = Task.Run(async () =>
            {
                while (!clientPunchCts.Token.IsCancellationRequested && !client.IsConnected)
                {
                    foreach (var c in punchOnlyTargets)
                    {
                        bool isSym = !IsPrivateIp(c.Endpoint.Address) && (hostInfo.NatIsSymmetric || hostInfo.NatPortStep != 0 || c.PortStep != 0);
                        client.Punch(c.Endpoint, _myDeviceId, isSym ? c.PortStep : 0, isSym);
                    }
                    try { await Task.Delay(100, clientPunchCts.Token); } catch { break; }
                }
            });

            AppendLog($"🚀 Параллельный ICE/P2P поиск канала по {raceTargets.Count} адресам...");
            DateTime raceStartUtc = DateTime.UtcNow;
            bool connected = await client.ConnectParallelAsync(raceTargets, timeoutMs: timeoutMs);

            if (!connected)
            {
                var (latestPunch, latestPunchUtc) = getClientPunchState();
                if (latestPunch != null)
                {
                    var punchEp = StunResolver.NormalizeEndPoint(latestPunch);
                    if (!raceTargets.Contains(punchEp) || latestPunchUtc > raceStartUtc.AddSeconds(1))
                    {
                        AppendLog($"🎯 Подключение по входящему UDP Punch: {punchEp}...");
                        connected = await TryConnectAsync(client, punchEp.Address.ToString(), punchEp.Port, timeoutMs: 2500);
                    }
                }
            }

            clientPunchCts.Cancel();
            return connected;
        }

        private void RecordKnownHostEndpoint(string targetId, PeerEndpointInfo hostInfo)
        {
            string normId = DeviceIdentity.NormalizeVibeId(targetId);
            if (string.IsNullOrEmpty(normId)) return;

            _knownHostEndpoints[normId] = hostInfo;

            if (string.IsNullOrWhiteSpace(hostInfo.PhysicalPublicIp) || hostInfo.PhysicalPublicPort <= 0)
                return;

            _ = Dispatcher.InvokeAsync(() =>
            {
                var recent = _recentConnections.FirstOrDefault(r =>
                    DeviceIdentity.NormalizeVibeId(r.DeviceId).Equals(normId, StringComparison.OrdinalIgnoreCase));
                if (recent != null &&
                    (recent.LastHostIp != hostInfo.PhysicalPublicIp || recent.LastHostPort != hostInfo.PhysicalPublicPort))
                {
                    recent.LastHostIp = hostInfo.PhysicalPublicIp;
                    recent.LastHostPort = hostInfo.PhysicalPublicPort;
                    SaveRecentConnections();
                }
            });
        }

        private List<IPEndPoint> GetPrePunchTargetsForHost(string normId)
        {
            var targets = new List<IPEndPoint>();
            var seen = new HashSet<IPEndPoint>();

            void AddEp(string? ipStr, int port)
            {
                if (string.IsNullOrWhiteSpace(ipStr) || port <= 0 || port > 65535) return;
                if (!IPAddress.TryParse(ipStr, out var addr)) return;
                var normAddr = StunResolver.NormalizeAddress(addr);
                if (IsPrivateIp(normAddr)) return;
                var ep = new IPEndPoint(normAddr, port);
                if (seen.Add(ep)) targets.Add(ep);
            }

            if (_knownHostEndpoints.TryGetValue(normId, out var cached))
            {
                if (!string.IsNullOrEmpty(cached.Ipv6Ip))
                    AddEp(cached.Ipv6Ip, cached.Ipv6Port > 0 ? cached.Ipv6Port : VibeHost.DefaultPort);
                AddEp(cached.PhysicalPublicIp, cached.PhysicalPublicPort);
                AddEp(cached.PublicIp, cached.PublicPort);
            }

            Dispatcher.Invoke(() =>
            {
                var recent = _recentConnections.FirstOrDefault(r =>
                    DeviceIdentity.NormalizeVibeId(r.DeviceId).Equals(normId, StringComparison.OrdinalIgnoreCase));
                if (recent != null)
                {
                    AddEp(recent.LastHostIp, recent.LastHostPort);
                }
            });

            return targets;
        }

        private async Task<bool> PrePunchHostBeforeSignalingAsync(VibeClient client, string normId)
        {
            var preTargets = GetPrePunchTargetsForHost(normId);
            if (preTargets.Count == 0) return false;

            AppendLog($"🎯 [Pre-Punch] Открываем исходящий канал к известному адресу хоста ({string.Join(", ", preTargets)}) до сигналинга...");
            for (int i = 0; i < 3; i++)
            {
                foreach (var ep in preTargets)
                {
                    client.Punch(ep, _myDeviceId, portStep: 0, isSymmetric: false);
                }
                if (i < 2) await Task.Delay(30);
            }
            return true;
        }

        private async Task ConnectToTargetAsync(string target)
        {
            target = (target ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(target))
            {
                VibeMessageBox.Show(this, "Введите Vibe ID или IP:Порт для подключения.", "VibeDesk", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            if (!BtnConnect.IsEnabled) return;

            BtnConnect.IsEnabled = false;
            string normalizedId = DeviceIdentity.NormalizeVibeId(target);
            bool isCryptoId = DeviceIdentity.IsValidVibeId(normalizedId);
            AppendLog($"\n--- Запуск подключения к: {(isCryptoId ? FormatId(normalizedId) : target)} ---");

            VibeClient? activeClient = null;
            bool sessionOpened = false;

            try
            {
                string connectIp = target.Replace(" ", "");
                int connectPort = VibeHost.DefaultPort;

                // Scenario A: 9-char cryptographic Base32 Vibe ID (XXX-XXX-XXX)
                if (isCryptoId)
                {
                    target = normalizedId;
                    AppendLog($"🔎 Поиск хоста {FormatId(target)} в локальной сети (LAN) и через глобальные серверы...");

                    // 1. Обновляем локальный IP без дублирования неизменившихся логов
                    FindRealLocalIp(logOnlyIfChanged: true);

                    // Only updated by client.OnPunchReceived / client.OnPunchAckReceived (never _host)
                    IPEndPoint? clientLastPunchFrom = null;
                    DateTime clientLastPunchUtc = DateTime.MinValue;
                    int clientPunchCount = 0;

                    void RecordClientPunch(IPEndPoint ep)
                    {
                        clientLastPunchFrom = ep;
                        clientLastPunchUtc = DateTime.UtcNow;
                        Interlocked.Increment(ref clientPunchCount);
                    }

                    // 2. Сразу запускаем dual-stack клиентский сокет (STUN идет с реального живого сокета!)
                    var client = CreateConfiguredClient(target, VibeClient.DefaultClientPort, _myInterfaceIndex, RecordClientPunch);
                    activeClient = client;

                    // 3. Параллельно: LAN Broadcast + STUN + HTTP IP fallback (+ лёгкий Probe при отсутствии кэша адреса хоста)
                    var lanDiscoveryTask = LanDiscovery.DiscoverHostAsync(target, _myLocalIp, timeoutMs: 1000);
                    var clientStunTask = client.QueryStunReportOverActiveSocketAsync(timeoutMs: 1200, waitForMultiple: true);
                    var clientHttpTask = _httpPublicIp == null
                        ? StunResolver.GetPublicIpHttpAsync(1200)
                        : Task.FromResult<IPAddress?>(_httpPublicIp);
                    Task<PeerEndpointInfo?> probeHostTask = (GetPrePunchTargetsForHost(target).Count == 0 && _signaling.IsConnected)
                        ? _signaling.RequestHostEndpointsAsync(target, new PeerEndpointInfo
                        {
                            DeviceId = _myDeviceId,
                            LocalIp = _myLocalIp,
                            LocalPort = client.LocalPort > 0 ? client.LocalPort : VibeClient.DefaultClientPort,
                            IsProbe = true
                        }, timeoutMs: 1100)
                        : Task.FromResult<PeerEndpointInfo?>(null);

                    await Task.WhenAll(lanDiscoveryTask, clientStunTask, clientHttpTask, probeHostTask);

                    if (probeHostTask.Result != null)
                    {
                        RecordKnownHostEndpoint(target, probeHostTask.Result);
                    }

                    var lanEp = lanDiscoveryTask.Result;
                    if (lanEp != null)
                    {
                        AppendLog($"🛋️ Хост {FormatId(target)} обнаружен в домашней сети: {lanEp}! Мгновенное подключение...");

                        bool lanConnected = await TryConnectAsync(client, lanEp.Address.ToString(), lanEp.Port, timeoutMs: 3000);
                        if (lanConnected)
                        {
                            AppendLog($"⚡ Канал по локальной сети открыт ({lanEp})!");
                            sessionOpened = await CompleteClientAuthAndOpenSessionAsync(client, target);
                            return;
                        }
                        else
                        {
                            AppendLog($"⚠️ Хост ответил на бродкаст {lanEp}, но соединение не завершилось. Переход к глобальной сети...");
                        }
                    }
                    else
                    {
                        AppendLog("📡 В домашней сети хост не ответил на бродкаст, ожидание глобального сервера...");
                    }

                    bool usedOsRoutePreSignal = false;
                    var clientReport = clientStunTask.Result;
                    if (clientReport.PrimaryEndPoint == null && client.InterfaceIndex > 0)
                    {
                        AppendLog("ℹ️ [STUN Клиент] Повтор STUN через системную маршрутизацию (OS route)...");
                        usedOsRoutePreSignal = true;
                        client.UpdateInterfaceIndex(0);
                        clientReport = await client.QueryStunReportOverActiveSocketAsync(timeoutMs: 1000, waitForMultiple: true);
                    }

                    if (clientReport.PrimaryEndPoint != null)
                    {
                        AppendLog($"🌐 [STUN Клиент] {clientReport.Message}");
                    }

                    var clientHttpIp = clientHttpTask.Result ?? _httpPublicIp;
                    if (clientHttpIp != null)
                    {
                        _httpPublicIp ??= StunResolver.NormalizeAddress(clientHttpIp);
                    }

                    bool phase1PrePunched = await PrePunchHostBeforeSignalingAsync(client, target);

                    var myInfo = BuildClientEndpointInfo(client, clientReport, clientHttpIp);
                    AppendLog($"📤 Запрос хосту через защищённый сигналинг (клиентский сокет: {FormatEndpointLabel(myInfo)})...");
                    var hostInfo = await _signaling.RequestHostEndpointsAsync(target, myInfo, timeoutMs: 8500);

                    if (hostInfo == null)
                    {
                        if (clientLastPunchFrom != null)
                        {
                            string punchEp = $"{clientLastPunchFrom.Address}:{clientLastPunchFrom.Port}";
                            AppendLog($"🎯 Сигнальный ответ через брокер задержался, но клиентский сокет получил встречный UDP-канал: {punchEp}! Подключение...");
                            bool punchConnected = await TryConnectAsync(client, clientLastPunchFrom.Address.ToString(), clientLastPunchFrom.Port, timeoutMs: 3500);
                            if (punchConnected)
                            {
                                sessionOpened = await CompleteClientAuthAndOpenSessionAsync(client, target);
                                return;
                            }
                        }

                        AppendLog($"❌ Хост с ID {FormatId(target)} не ответил ни в локальной сети, ни через глобальный сервер.");
                        AppendLog("   Подсказка: убедитесь, что VibeDesk запущен на удаленном ПК и нажмите на нем кнопку '🛡️ Брандмауэр'.");
                        VibeMessageBox.Show(this, $"Устройство с ID {FormatId(target)} не отвечает.\n\nУбедитесь, что VibeDesk запущен на удаленном ПК и разрешен в Брандмауэре Windows.", "VibeDesk", MessageBoxButton.OK, MessageBoxImage.Information);
                        return;
                    }

                    RecordKnownHostEndpoint(target, hostInfo);
                    AppendLog($"📥 Ответ от хоста {FormatId(target)} получен!");
                    AppendLog($"   -> Локальный IP хоста: {hostInfo.LocalIp}:{hostInfo.LocalPort}");
                    if (!string.IsNullOrEmpty(hostInfo.PhysicalPublicIp))
                    {
                        AppendLog($"   -> STUN IP хоста: {hostInfo.PhysicalPublicIp}:{hostInfo.PhysicalPublicPort}" +
                                  (hostInfo.NatIsSymmetric ? $" (SymNAT step={hostInfo.NatPortStep})" : ""));
                    }
                    if (!string.IsNullOrEmpty(hostInfo.Ipv6Ip))
                    {
                        AppendLog($"   -> IPv6 хоста: [{hostInfo.Ipv6Ip}]:{hostInfo.Ipv6Port}");
                    }
                    if (!string.IsNullOrEmpty(hostInfo.PublicIp) &&
                        (hostInfo.PublicIp != hostInfo.PhysicalPublicIp || hostInfo.PublicPort != hostInfo.PhysicalPublicPort))
                    {
                        AppendLog($"   -> Внешний IP хоста: {hostInfo.PublicIp}:{hostInfo.PublicPort}");
                    }

                    bool connected = await RunClientPunchAndConnectAsync(
                        client,
                        hostInfo,
                        timeoutMs: 6500,
                        () => (clientLastPunchFrom, clientLastPunchUtc));

                    // Phase 2: Fresh ephemeral client port (+ Pre-Punch + ReverseConnect) on active NIC,
                    // or OS route if Phase 1 already pre-punched on physical NIC and OS route offers another exit IP.
                    if (!connected)
                    {
                        int phase1Punches = Volatile.Read(ref clientPunchCount);
                        AppendLog(phase1Punches == 0
                            ? $"ℹ️ [Диагностика] На порт клиента {myInfo.LocalPort} ({FormatEndpointLabel(myInfo)}) не пришло ни одного UDP-пакета от хоста."
                            : $"ℹ️ [Диагностика] Клиент получил {phase1Punches} UDP-пакетов (последний от {clientLastPunchFrom}), но рукопожатие не завершилось.");

                        bool triedOsRoutePhase2 = false;
                        if (phase1PrePunched && !usedOsRoutePreSignal && client.InterfaceIndex > 0)
                        {
                            client.UpdateInterfaceIndex(0);
                            var osReport = await client.QueryStunReportOverActiveSocketAsync(timeoutMs: 1100, waitForMultiple: true);
                            var osInfo = BuildClientEndpointInfo(client, osReport, clientHttpIp);
                            bool osEndpointChanged =
                                (!string.IsNullOrEmpty(osInfo.PhysicalPublicIp) &&
                                 (osInfo.PhysicalPublicIp != myInfo.PhysicalPublicIp || osInfo.PhysicalPublicPort != myInfo.PhysicalPublicPort)) ||
                                (!string.IsNullOrEmpty(osInfo.Ipv6Ip) &&
                                 (osInfo.Ipv6Ip != myInfo.Ipv6Ip || osInfo.Ipv6Port != myInfo.Ipv6Port));

                            if (osEndpointChanged)
                            {
                                triedOsRoutePhase2 = true;
                                osInfo.ReverseConnect = true;
                                AppendLog($"ℹ️ [OS route + Reverse] Альтернативный маршрут: {FormatEndpointLabel(osInfo)}. Pre-punch и повтор подключения...");
                                await PrePunchHostBeforeSignalingAsync(client, target);
                                var osHostInfo = await _signaling.RequestHostEndpointsAsync(target, osInfo, timeoutMs: 4500);
                                if (osHostInfo != null) RecordKnownHostEndpoint(target, osHostInfo);
                                connected = await RunClientPunchAndConnectAsync(
                                    client,
                                    osHostInfo ?? hostInfo,
                                    timeoutMs: 5500,
                                    () => (clientLastPunchFrom, clientLastPunchUtc));
                            }
                        }

                        if (!connected && !triedOsRoutePhase2)
                        {
                            int retryIfIndex = usedOsRoutePreSignal ? 0 : _myInterfaceIndex;
                            AppendLog($"🔄 [Сеть + Reverse] Свежий эфемерный порт вместо {myInfo.LocalPort} ({FormatEndpointLabel(myInfo)}) + Pre-Punch + Reverse-P2P...");

                            clientLastPunchFrom = null;
                            clientLastPunchUtc = DateTime.MinValue;
                            clientPunchCount = 0;

                            var oldClient = client;
                            client = CreateConfiguredClient(target, preferredPort: 0, interfaceIndex: retryIfIndex, RecordClientPunch);
                            activeClient = client;
                            try { oldClient.Dispose(); } catch { }

                            var retryReport = await client.QueryStunReportOverActiveSocketAsync(timeoutMs: 1100, waitForMultiple: true);
                            if (retryReport.PrimaryEndPoint != null)
                            {
                                AppendLog($"🌐 [STUN Клиент #2] {retryReport.Message}");
                            }

                            await PrePunchHostBeforeSignalingAsync(client, target);

                            var retryInfo = BuildClientEndpointInfo(client, retryReport, clientHttpIp);
                            retryInfo.ReverseConnect = true;
                            var retryHostInfo = await _signaling.RequestHostEndpointsAsync(target, retryInfo, timeoutMs: 4500);
                            if (retryHostInfo != null) RecordKnownHostEndpoint(target, retryHostInfo);
                            connected = await RunClientPunchAndConnectAsync(
                                client,
                                retryHostInfo ?? hostInfo,
                                timeoutMs: 5500,
                                () => (clientLastPunchFrom, clientLastPunchUtc));
                        }
                    }

                    if (connected)
                    {
                        AppendLog("⚡ Прямое P2P соединение установлено!");
                        sessionOpened = await CompleteClientAuthAndOpenSessionAsync(client, target);
                    }
                    else
                    {
                        int totalPunches = Volatile.Read(ref clientPunchCount);
                        AppendLog("❌ Не удалось установить прямое соединение.");
                        AppendLog(totalPunches == 0
                            ? "   📡 На клиентский сокет не пришёл ни один встречный UDP Punch: на домашнем NAT/VPN блокируется входящий поток к клиентскому порту либо хост/офисный NAT режет исходящие/входящие."
                            : $"   📡 Клиент получил {totalPunches} UDP Punch от хоста ({clientLastPunchFrom}), но LiteNetLib handshake не прошёл — вероятна блокировка входящего трафика на стороне удалённого хоста/брандмауэра.");
                        AppendLog("   Диагностика:");
                        AppendLog("   1. Если ПК в одной квартире: проверьте, что оба в одной Wi-Fi сети.");
                        AppendLog("   2. На удаленном ПК нажмите кнопку '🛡️ Брандмауэр' для снятия блокировки Windows.");
                        AppendLog("   3. Если используется VPN/прокси или строгий корпоративный/мобильный NAT: возможна блокировка входящего UDP. Пришлите журнал с обоих ПК для проверки.");
                        VibeMessageBox.Show(this, $"Не удалось установить прямое соединение с удаленным ПК.\n\nПодробная диагностика выведена в журнале справа.", "VibeDesk", MessageBoxButton.OK, MessageBoxImage.Warning);
                    }
                    return;
                }
                else if (IPEndPoint.TryParse(connectIp, out var parsedDirect) && parsedDirect.Port > 0)
                {
                    connectIp = StunResolver.NormalizeAddress(parsedDirect.Address).ToString();
                    connectPort = parsedDirect.Port;
                    AppendLog($"🎯 Прямой режим IP: {connectIp}:{connectPort}");
                }
                else if (IPAddress.TryParse(connectIp, out var rawDirectIp))
                {
                    connectIp = StunResolver.NormalizeAddress(rawDirectIp).ToString();
                    AppendLog($"🎯 Прямой режим IP (порт по умолчанию): {connectIp}:{connectPort}");
                }
                else if (connectIp.Contains(':'))
                {
                    var parts = connectIp.Split(':');
                    connectIp = parts[0];
                    if (int.TryParse(parts[1], out int p)) connectPort = p;
                    AppendLog($"🎯 Прямой режим IP: {connectIp}:{connectPort}");
                }
                else
                {
                    AppendLog($"🎯 Прямой режим IP (порт по умолчанию): {connectIp}:{connectPort}");
                }

                if (!IsSameSubnet(_myLocalIp, connectIp) && !connectIp.StartsWith("127."))
                {
                    AppendLog($"⚠️ Внимание: введённый IP ({connectIp}) находится в другой подсети относительно вашего LAN ({_myLocalIp}). Проверьте правильность адреса!");
                }

                // Direct IP mode
                var directClient = new VibeClient(_identity);
                activeClient = directClient;
                directClient.InterfaceIndex = _myInterfaceIndex;
                directClient.Start(VibeClient.DefaultClientPort);
                directClient.OnStatusChanged += status => Dispatcher.InvokeAsync(() => AppendLog($"[Клиент] {status}"));
                directClient.OnMitmWarning += warn => Dispatcher.InvokeAsync(() =>
                    VibeMessageBox.Show(this, warn, "Предупреждение безопасности", MessageBoxButton.OK, MessageBoxImage.Error));
                bool directConnected = await TryConnectAsync(directClient, connectIp, connectPort, timeoutMs: 6000);

                if (directConnected)
                {
                    sessionOpened = await CompleteClientAuthAndOpenSessionAsync(directClient, connectIp);
                }
                else
                {
                    AppendLog($"❌ Не удалось подключиться к {connectIp}:{connectPort}.");
                    AppendLog("💡 Если ПК в одной локальной сети: нажмите на удаленном ПК кнопку '🛡️ Брандмауэр' в VibeDesk, чтобы разрешить входящие пакеты.");
                    VibeMessageBox.Show(this, $"Не удалось подключиться к {connectIp}:{connectPort}.\n\nУбедитесь, что на удаленном ПК в VibeDesk разрешен Брандмауэр.", "VibeDesk", MessageBoxButton.OK, MessageBoxImage.Warning);
                }
            }
            catch (Exception ex)
            {
                AppendLog($"❌ Ошибка: {ex.GetType().Name}: {ex.Message}\n{ex.StackTrace}");
                VibeMessageBox.Show(this, $"Ошибка: {ex.GetType().Name}: {ex.Message}", "VibeDesk", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally
            {
                if (!sessionOpened && activeClient != null)
                {
                    try { activeClient.Dispose(); } catch { }
                }
                BtnConnect.IsEnabled = true;
            }
        }

        private async Task<bool> CompleteClientAuthAndOpenSessionAsync(VibeClient client, string sessionDisplayTarget)
        {
            bool handshakeOk = await client.WaitForHandshakeAsync(5000);
            if (!handshakeOk)
            {
                client.Dispose();
                AppendLog("❌ Криптографическое рукопожатие не завершилось или было отклонено.");
                return false;
            }

            AppendLog($"🔐 Рукопожатие X25519+AES-GCM успешно (код сверки SAS: {client.SasDisplay}). Ожидание подтверждения...");
            var authOutcome = await client.AuthenticateAsync(AuthMode.TrustedKey);

            while (!authOutcome.Success &&
                   (authOutcome.Status == AuthStatus.PasswordRequired || authOutcome.Status == AuthStatus.InvalidPassword))
            {
                string? hint = authOutcome.Status == AuthStatus.InvalidPassword
                    ? "Неверный пароль. Попробуйте снова (канал зашифрован E2EE):"
                    : null;

                string? pwd = null;
                Dispatcher.Invoke(() =>
                {
                    var dlg = new PasswordPromptWindow(client.SasDisplay, hint) { Owner = this };
                    pwd = dlg.PromptPassword();
                });

                if (string.IsNullOrEmpty(pwd))
                {
                    client.Dispose();
                    AppendLog("Отмена ввода пароля.");
                    return false;
                }

                authOutcome = await client.AuthenticateAsync(AuthMode.Password, pwd);
            }

            if (!authOutcome.Success)
            {
                client.Dispose();
                string reason = authOutcome.Status switch
                {
                    AuthStatus.LockedOut => $"Слишком много неверных попыток пароля. Повторите через {Math.Max(1, authOutcome.RetryAfterSeconds / 60)} мин.",
                    AuthStatus.PasswordTemporarilyDisabled => "Вход по паролю временно отключён на удалённом ПК из-за перебора.",
                    AuthStatus.Timeout => "Владелец удалённого ПК не ответил на запрос за 30 секунд.",
                    AuthStatus.Busy => "Удалённый ПК сейчас занят другим сеансом.",
                    _ => authOutcome.ErrorMessage ?? "Подключение отклонено удалённым ПК."
                };
                AppendLog($"🚫 Авторизация не пройдена: {reason}");
                VibeMessageBox.Show(this, reason, "Доступ отклонён", MessageBoxButton.OK, MessageBoxImage.Warning);
                return false;
            }

            bool opened = false;
            Dispatcher.Invoke(() =>
            {
                try
                {
                    AddRecentConnection(sessionDisplayTarget);
                    var sessionWindow = new RemoteSessionWindow(client, sessionDisplayTarget) { Owner = this };
                    sessionWindow.Closed += (s, ev) => Dispatcher.InvokeAsync(LoadRecentConnections);
                    sessionWindow.Show();
                    opened = true;
                }
                catch (Exception winEx)
                {
                    AppendLog($"❌ Ошибка создания окна: {winEx.GetType().Name}: {winEx.Message}");
                }
            });
            return opened;
        }

        private async Task<bool> TryConnectAsync(VibeClient client, string ip, int port, int timeoutMs)
        {
            if (client.IsConnected) return true;

            client.ResetPeer();
            await Task.Delay(20);

            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            Action onConn = () => tcs.TrySetResult(true);
            Action onDis = () => tcs.TrySetResult(false);

            // Если во время ожидания прилетел живой Punch от хоста с реального порта NAT — сразу коннектимся к нему!
            Action<IPEndPoint> onPunch = ep =>
            {
                if (!client.IsConnected && (!ep.Address.ToString().Equals(ip) || ep.Port != port))
                {
                    ip = ep.Address.ToString();
                    port = ep.Port;
                    client.Connect(ep);
                }
            };

            client.OnConnected += onConn;
            client.OnDisconnected += onDis;
            client.OnPunchAckReceived += onPunch;
            client.OnPunchReceived += onPunch;

            using var punchCts = new CancellationTokenSource();

            try
            {
                bool initiated = client.Connect(ip, port);
                if (!initiated) return false;

                if (IPAddress.TryParse(ip, out var targetIp))
                {
                    var targetEp = new IPEndPoint(targetIp, port);
                    _ = Task.Run(async () =>
                    {
                        while (!punchCts.Token.IsCancellationRequested && !client.IsConnected)
                        {
                            client.Punch(targetEp, _myDeviceId);
                            try { await Task.Delay(60, punchCts.Token); } catch { break; }
                        }
                    });
                }

                var timeoutTask = Task.Delay(timeoutMs);
                var completedTask = await Task.WhenAny(tcs.Task, timeoutTask);
                return completedTask == tcs.Task && tcs.Task.Result;
            }
            catch
            {
                return false;
            }
            finally
            {
                punchCts.Cancel();
                client.OnConnected -= onConn;
                client.OnDisconnected -= onDis;
                client.OnPunchAckReceived -= onPunch;
                client.OnPunchReceived -= onPunch;
            }
        }

        private void BtnSecurity_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new SecuritySettingsWindow(_identity, _securityStore, async () =>
            {
                _signaling.ConfigureCustomBroker(
                    _securityStore.CustomSignalingHost,
                    _securityStore.CustomSignalingPort,
                    _securityStore.CustomSignalingUseTls);
                await InitializeSignalingAsync();
            }, _appSettings)
            {
                Owner = this
            };
            dlg.ShowDialog();
        }

        private void BtnFirewall_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                AppendLog("🛡️ Настройка Брандмауэра Windows для входящих подключений VibeDesk...");
                bool ok = FirewallHelper.AddFirewallRules(elevateIfNeed: true);
                if (ok)
                {
                    AppendLog("✅ Правило для входящего UDP 15890 и VibeDesk успешно добавлено в Брандмауэр Windows!");
                    VibeMessageBox.Show(this, "Порт 15890 и приложение VibeDesk успешно разрешены в Брандмауэре Windows.\n\nТеперь другие компьютеры могут беспрепятственно подключаться к этому ПК.", "VibeDesk", MessageBoxButton.OK, MessageBoxImage.Information);
                }
                else
                {
                    AppendLog("⚠️ Настройка брандмауэра отменена или не применилась.");
                }
            }
            catch (Exception ex)
            {
                AppendLog($"❌ Ошибка настройки брандмауэра: {ex.Message}");
            }
        }

        private static bool IsPrivateIp(IPAddress ip)
        {
            if (IPAddress.IsLoopback(ip)) return true;
            byte[] bytes = ip.GetAddressBytes();
            if (bytes.Length != 4) return false;
            if (bytes[0] == 10) return true;
            if (bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31) return true;
            if (bytes[0] == 192 && bytes[1] == 168) return true;
            return false;
        }

        private bool IsDirectLanAccessible(PeerEndpointInfo hostInfo)
        {
            if (string.IsNullOrEmpty(hostInfo.LocalIp) || hostInfo.LocalIp == "127.0.0.1") return false;

            // 1. If in the same private subnet (e.g. both on 192.168.0.x or 10.0.0.x), it is directly local LAN!
            if (IsSameSubnet(_myLocalIp, hostInfo.LocalIp))
            {
                return true;
            }

            // 2. If both peers share the same physical public IP, they are on the same local router
            if (!string.IsNullOrEmpty(hostInfo.PhysicalPublicIp) && _physicalPublicEndPoint != null &&
                !string.IsNullOrEmpty(_physicalPublicEndPoint.Address.ToString()) &&
                hostInfo.PhysicalPublicIp == _physicalPublicEndPoint.Address.ToString())
            {
                return true;
            }

            return false;
        }

        private static bool IsSameSubnet(string ip1, string ip2)
        {
            try
            {
                var p1 = ip1.Split('.');
                var p2 = ip2.Split('.');
                if (p1.Length == 4 && p2.Length == 4)
                {
                    return p1[0] == p2[0] && p1[1] == p2[1] && p1[2] == p2[2];
                }
            }
            catch { }
            return false;
        }

        private void CleanupOldLogFiles()
        {
            try
            {
                if (!Directory.Exists(AppPaths.LogsDirectory)) return;
                DateTime cutoff = DateTime.Now.AddDays(-7);
                foreach (var file in Directory.GetFiles(AppPaths.LogsDirectory, "vibe_*.log"))
                {
                    try
                    {
                        if (File.GetLastWriteTime(file) < cutoff)
                        {
                            File.Delete(file);
                        }
                    }
                    catch { }
                }
            }
            catch { }
        }

        private void AppendLog(string text)
        {
            if (!Dispatcher.CheckAccess())
            {
                Dispatcher.InvokeAsync(() => AppendLog(text));
                return;
            }

            string time = DateTime.Now.ToString("HH:mm:ss");
            string line = $"[{time}] {text}";
            TxtClientLog.AppendText(line + "\n");
            ScrollLogs.ScrollToEnd();

            try
            {
                string logPath = Path.Combine(AppPaths.LogsDirectory, $"vibe_{DateTime.Now:yyyy-MM-dd}.log");
                lock (_fileLogLock)
                {
                    File.AppendAllText(logPath, line + Environment.NewLine);
                }
            }
            catch { }
        }

        private void BtnCopyLogs_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                Clipboard.SetText(TxtClientLog.Text);
                VibeMessageBox.Show(this, "Журнал скопирован в буфер обмена!", "VibeDesk", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch { }
        }

        private void BtnClearLogs_Click(object sender, RoutedEventArgs e)
        {
            TxtClientLog.Clear();
        }

        private void BtnCopyId_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                Clipboard.SetText(_myDeviceId);
                VibeMessageBox.Show(this, $"Ваш Vibe ID ({FormatId(_myDeviceId)}) скопирован в буфер обмена!", "VibeDesk", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch { }
        }

        // ─── Recent connections ──────────────────────────────────────────────────

        private void LoadRecentConnections()
        {
            try
            {
                var json = AppPaths.ReadAllTextWithBackup(RecentFilePath);
                if (!string.IsNullOrWhiteSpace(json))
                {
                    var list = JsonSerializer.Deserialize<List<RecentConnection>>(json);
                    if (list != null)
                    {
                        // Исключаем собственный DeviceId (нельзя подключаться к самому себе) и пустые записи
                        var filtered = list
                            .Where(r => !string.IsNullOrWhiteSpace(r.DeviceId) &&
                                        !DeviceIdentity.NormalizeVibeId(r.DeviceId).Equals(_myDeviceId, StringComparison.OrdinalIgnoreCase))
                            .OrderByDescending(r => r.LastConnected)
                            .Take(10);
                        _recentConnections = new ObservableCollection<RecentConnection>(filtered);
                    }
                }
            }
            catch (Exception ex)
            {
                AppendLog($"⚠️ Не удалось загрузить недавние подключения: {ex.Message}");
            }

            ListRecentConnections.ItemsSource = _recentConnections;
            RefreshRecentVisibility();

            // Run availability checks in the background (LAN broadcast + MQTT signaling)
            _ = CheckRecentAvailabilityAsync();
        }

        private async Task CheckRecentAvailabilityAsync()
        {
            var items = _recentConnections.ToList();
            if (items.Count == 0) return;

            foreach (var item in items)
            {
                try
                {
                    // 1. Fast LAN Discovery probe (UDP broadcast, 500ms)
                    var lanEp = await LanDiscovery.DiscoverHostAsync(item.DeviceId, _myLocalIp, timeoutMs: 500);
                    if (lanEp != null)
                    {
                        Dispatcher.Invoke(() => item.IsOnline = true);
                        continue;
                    }

                    // 2. Global Signaling probe via MQTT if connected
                    if (_signaling != null && _signaling.IsConnected)
                    {
                        var probeClientInfo = new PeerEndpointInfo
                        {
                            DeviceId = _myDeviceId,
                            LocalIp = _myLocalIp,
                            LocalPort = VibeClient.DefaultClientPort,
                            IsProbe = true
                        };

                        var hostInfo = await _signaling.RequestHostEndpointsAsync(item.DeviceId, probeClientInfo, timeoutMs: 1500);
                        if (hostInfo != null)
                        {
                            RecordKnownHostEndpoint(item.DeviceId, hostInfo);
                        }
                        Dispatcher.Invoke(() => item.IsOnline = (hostInfo != null));
                    }
                    else
                    {
                        Dispatcher.Invoke(() => item.IsOnline = false);
                    }
                }
                catch
                {
                    Dispatcher.Invoke(() => item.IsOnline = false);
                }
            }
        }

        private void SaveRecentConnections()
        {
            try
            {
                var json = JsonSerializer.Serialize(_recentConnections.ToList(),
                    new JsonSerializerOptions { WriteIndented = true });
                AppPaths.WriteAllTextAtomic(RecentFilePath, json);
            }
            catch (Exception ex)
            {
                AppendLog($"⚠️ Не удалось сохранить недавние подключения: {ex.Message}");
            }
        }

        private void AddRecentConnection(string target)
        {
            if (string.IsNullOrWhiteSpace(target)) return;
            string cleanId = target.Trim().Replace(" ", "");

            // Не добавляем собственный компьютер в недавние
            if (cleanId.Equals(_myDeviceId, StringComparison.OrdinalIgnoreCase)) return;

            var existing = _recentConnections.FirstOrDefault(r => r.DeviceId.Equals(cleanId, StringComparison.OrdinalIgnoreCase));
            if (existing != null)
            {
                existing.LastConnected = DateTime.Now;
                existing.IsOnline = true;
                existing.NotifyThumbnailChanged();
                // Move to top
                _recentConnections.Remove(existing);
                _recentConnections.Insert(0, existing);
            }
            else
            {
                _recentConnections.Insert(0, new RecentConnection
                {
                    DeviceId = cleanId,
                    LastConnected = DateTime.Now,
                    IsOnline = true
                });
                // Keep max 10
                while (_recentConnections.Count > 10)
                    _recentConnections.RemoveAt(_recentConnections.Count - 1);
            }

            SaveRecentConnections();
            RefreshRecentVisibility();
        }

        private void MenuItemRenameRecent_Click(object sender, RoutedEventArgs e)
        {
            if (ListRecentConnections.SelectedItem is RecentConnection rc)
            {
                var dlg = new RenameRecentWindow(rc.FormattedId, rc.Alias) { Owner = this };
                if (dlg.ShowDialog() == true)
                {
                    rc.Alias = string.IsNullOrWhiteSpace(dlg.ResultAlias) ? null : dlg.ResultAlias;
                    rc.NotifyDisplayChanged();
                    SaveRecentConnections();
                }
            }
        }

        private void MenuItemRemoveRecent_Click(object sender, RoutedEventArgs e)
        {
            if (ListRecentConnections.SelectedItem is RecentConnection rc)
            {
                _recentConnections.Remove(rc);
                SaveRecentConnections();
                RefreshRecentVisibility();
            }
        }

        private void MenuItemClearAllRecent_Click(object sender, RoutedEventArgs e)
        {
            _recentConnections.Clear();
            SaveRecentConnections();
            RefreshRecentVisibility();
        }

        private void RefreshRecentVisibility()
        {
            bool hasItems = _recentConnections.Count > 0;
            PanelRecentEmpty.Visibility = hasItems ? Visibility.Collapsed : Visibility.Visible;
            ListRecentConnections.Visibility = hasItems ? Visibility.Visible : Visibility.Collapsed;
        }

        private async void ListRecentConnections_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (ListRecentConnections.SelectedItem is RecentConnection rc)
            {
                string deviceId = rc.DeviceId;
                ListRecentConnections.SelectedItem = null;
                TxtRemoteAddress.Text = deviceId;
                await ConnectToTargetAsync(deviceId);
            }
        }

        private async void ListRecentConnections_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            var dep = e.OriginalSource as DependencyObject;
            while (dep != null && dep is not ListBoxItem)
            {
                dep = VisualTreeHelper.GetParent(dep);
            }

            if (dep is ListBoxItem item && item.DataContext is RecentConnection rc)
            {
                e.Handled = true;
                ListRecentConnections.SelectedItem = null;
                TxtRemoteAddress.Text = rc.DeviceId;
                await ConnectToTargetAsync(rc.DeviceId);
            }
        }

        private async void ListRecentConnections_MouseDoubleClick(object sender, MouseButtonEventArgs e)
        {
            if (ListRecentConnections.SelectedItem is RecentConnection rc)
            {
                string deviceId = rc.DeviceId;
                ListRecentConnections.SelectedItem = null;
                TxtRemoteAddress.Text = deviceId;
                await ConnectToTargetAsync(deviceId);
            }
        }

        private async void TxtRemoteAddress_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter)
            {
                string target = TxtRemoteAddress.Text.Trim().Replace(" ", "");
                await ConnectToTargetAsync(target);
            }
        }

        private async Task CheckForUpdatesQuietlyAsync()
        {
            try
            {
                var info = await _updateManager.CheckForUpdateAsync();
                if (info.HasUpdate)
                {
                    _latestUpdateInfo = info;
                    Dispatcher.Invoke(() => ShowUpdateBanner(info));
                }
            }
            catch { }
        }

        private void ShowUpdateBanner(UpdateInfo info)
        {
            long displaySize = AppPaths.IsInstalledApp && info.InstallerSizeBytes > 0
                ? info.InstallerSizeBytes
                : info.FileSizeBytes;
            TxtUpdateNewVersion.Text = info.LatestVersion;
            TxtUpdateSize.Text = displaySize > 0 ? $"({displaySize / 1048576} МБ)" : "";
            TxtUpdateStatus.Text = "Нажмите «Обновить» для загрузки новой версии и быстрого перезапуска.";
            PbUpdateProgress.Visibility = Visibility.Collapsed;
            BtnApplyUpdate.IsEnabled = true;
            BannerUpdate.Visibility = Visibility.Visible;
            AppendLog($"🔔 [Обновление] Доступна новая версия: {info.LatestVersion} {(displaySize > 0 ? $"({displaySize / 1048576} МБ)" : "")}");
        }

        private async void BtnCheckUpdate_Click(object sender, RoutedEventArgs e)
        {
            BtnCheckUpdate.IsEnabled = false;
            AppendLog("🔍 Проверка обновлений на GitHub (Gera9997/VibeDesk)...");

            try
            {
                var info = await _updateManager.CheckForUpdateAsync();
                _latestUpdateInfo = info;

                if (info.HasUpdate)
                {
                    ShowUpdateBanner(info);
                }
                else if (!string.IsNullOrEmpty(info.ErrorMessage))
                {
                    AppendLog($"⚠️ {info.ErrorMessage}");
                    VibeMessageBox.Show(this, info.ErrorMessage, "Проверка обновлений", MessageBoxButton.OK, MessageBoxImage.Warning);
                }
                else
                {
                    AppendLog($"✅ У вас установлена актуальная версия ({AppVersion.FullTitle}).");
                    VibeMessageBox.Show(this, $"У вас установлена последняя версия ({AppVersion.FullTitle})!", "Обновления", MessageBoxButton.OK, MessageBoxImage.Information);
                }
            }
            catch (Exception ex)
            {
                AppendLog($"❌ Ошибка проверки обновлений: {ex.Message}");
                VibeMessageBox.Show(this, $"Не удалось проверить обновления: {ex.Message}", "Ошибка", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally
            {
                BtnCheckUpdate.IsEnabled = true;
            }
        }

        private async void BtnApplyUpdate_Click(object sender, RoutedEventArgs e)
        {
            if (_latestUpdateInfo == null || string.IsNullOrEmpty(_latestUpdateInfo.DownloadUrl))
            {
                VibeMessageBox.Show(this, "Ссылка на скачивание файла релиза не найдена.", "Ошибка", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            BtnApplyUpdate.IsEnabled = false;
            PbUpdateProgress.Visibility = Visibility.Visible;
            PbUpdateProgress.Value = 0;
            TxtUpdateStatus.Text = "Подготовка к загрузке...";

            AppendLog($"⬇️ Загрузка обновления {_latestUpdateInfo.LatestVersion}...");

            var progress = new Progress<(long received, long total, int percent)>(report =>
            {
                PbUpdateProgress.Value = report.percent;
                if (report.total > 0)
                {
                    TxtUpdateStatus.Text = $"Загрузка: {report.percent}% ({report.received / 1048576} МБ / {report.total / 1048576} МБ)...";
                }
                else
                {
                    TxtUpdateStatus.Text = $"Загрузка: {report.received / 1048576} МБ...";
                }
            });

            try
            {
                await _updateManager.DownloadAndApplyUpdateAsync(
                    _latestUpdateInfo.DownloadUrl,
                    progress,
                    default,
                    _latestUpdateInfo.ChecksumsUrl,
                    _latestUpdateInfo.ChecksumsSigUrl,
                    _latestUpdateInfo.InstallerUrl,
                    PrepareForExit);
            }
            catch (Exception ex)
            {
                BtnApplyUpdate.IsEnabled = true;
                PbUpdateProgress.Visibility = Visibility.Collapsed;
                TxtUpdateStatus.Text = $"Ошибка загрузки: {ex.Message}";
                AppendLog($"❌ Ошибка загрузки обновления: {ex.Message}");
                VibeMessageBox.Show(this, $"Ошибка загрузки обновления: {ex.Message}\n\nВы также можете скачать файл вручную, нажав кнопку «🌐 Скачать с сайта».", "Ошибка обновления", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void BtnManualDownload_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                string? targetUrl = _latestUpdateInfo?.DownloadUrl;
                if (string.IsNullOrEmpty(targetUrl))
                {
                    targetUrl = "https://github.com/Gera9997/VibeDesk/releases/latest";
                }

                Process.Start(new ProcessStartInfo
                {
                    FileName = targetUrl,
                    UseShellExecute = true
                });
            }
            catch (Exception ex)
            {
                VibeMessageBox.Show(this, $"Не удалось открыть браузер: {ex.Message}", "Ошибка", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private void BtnCloseUpdateBanner_Click(object sender, RoutedEventArgs e)
        {
            BannerUpdate.Visibility = Visibility.Collapsed;
        }
    }
}