using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using VibeDesk.Security;

namespace VibeDesk.UI
{
    public partial class SessionStatusBanner : Window
    {
        private const int HotkeyId = 0x5644; // "VD"
        private const uint ModControl = 0x0002;
        private const uint ModAlt = 0x0001;
        private const uint VkPause = 0x13;
        private const int WmHotkey = 0x0312;

        [DllImport("user32.dll")]
        private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

        [DllImport("user32.dll")]
        private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

        private readonly Action _onDisconnect;
        private readonly DispatcherTimer _autoHideTimer;
        private bool _allowClose;
        private bool _isExpanded = true;
        private bool _isAnimating;
        private double _anchorCenterX;
        private HwndSource? _hwndSource;

        public SessionStatusBanner(string clientId, string sasDisplay, bool viewOnly, Action onDisconnect)
        {
            InitializeComponent();
            _onDisconnect = onDisconnect;

            string mode = viewOnly ? "Только просмотр" : "Управление";
            TxtBannerInfo.Text = $"🔒 Сеанс с {DeviceIdentity.FormatVibeId(clientId)} ({mode}) • SAS: {sasDisplay}";

            _autoHideTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
            _autoHideTimer.Tick += (_, _) =>
            {
                _autoHideTimer.Stop();
                if (_allowClose || !_isExpanded || ExpandedHost.IsMouseOver) return;
                CollapseToStrip();
            };

            Loaded += (_, _) =>
            {
                Top = 0;
                Left = (SystemParameters.PrimaryScreenWidth - ActualWidth) / 2.0;
                _anchorCenterX = Left + ActualWidth / 2.0;

                var helper = new WindowInteropHelper(this);
                _hwndSource = HwndSource.FromHwnd(helper.Handle);
                _hwndSource?.AddHook(WndProc);
                try { RegisterHotKey(helper.Handle, HotkeyId, ModControl | ModAlt, VkPause); } catch { }

                _autoHideTimer.Interval = TimeSpan.FromSeconds(5);
                _autoHideTimer.Start();
            };
        }

        private void CollapseToStrip()
        {
            if (_allowClose || !_isExpanded || _isAnimating) return;

            _isExpanded = false;
            _isAnimating = true;

            double hideOffset = -(ExpandedPanel.ActualHeight > 0 ? ExpandedPanel.ActualHeight + 14 : 70);

            var slideUp = new DoubleAnimation(0, hideOffset, TimeSpan.FromMilliseconds(320))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseInOut }
            };
            var fadeOut = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(260))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn }
            };

            slideUp.Completed += (_, _) =>
            {
                _isAnimating = false;
                if (_allowClose || _isExpanded) return;

                ExpandedHost.Visibility = Visibility.Collapsed;
                CollapsedStripHost.Opacity = 0;
                CollapsedStripHost.Visibility = Visibility.Visible;
                UpdateLayout();

                double stripWidth = CollapsedStripHost.ActualWidth > 0 ? CollapsedStripHost.ActualWidth : CollapsedStripHost.Width;
                double maxLeft = Math.Max(0, SystemParameters.PrimaryScreenWidth - stripWidth);
                Left = Math.Clamp(_anchorCenterX - stripWidth / 2.0, 0, maxLeft);
                Top = 0;

                var stripFadeIn = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180));
                CollapsedStripHost.BeginAnimation(OpacityProperty, stripFadeIn);
            };

            BannerTranslate.BeginAnimation(TranslateTransform.YProperty, slideUp);
            ExpandedPanel.BeginAnimation(OpacityProperty, fadeOut);
        }

        private void ExpandFromStrip()
        {
            if (_allowClose || _isExpanded) return;

            _autoHideTimer.Stop();
            _isExpanded = true;
            _isAnimating = true;

            CollapsedStripHost.BeginAnimation(OpacityProperty, null);
            CollapsedStripHost.Visibility = Visibility.Collapsed;
            CollapsedStripHost.Opacity = 0;

            ExpandedHost.Visibility = Visibility.Visible;
            UpdateLayout();

            double panelWidth = ExpandedHost.ActualWidth > 0 ? ExpandedHost.ActualWidth : ActualWidth;
            double maxLeft = Math.Max(0, SystemParameters.PrimaryScreenWidth - panelWidth);
            Left = Math.Clamp(_anchorCenterX - panelWidth / 2.0, 0, maxLeft);
            Top = 0;

            double startOffset = -(ExpandedPanel.ActualHeight > 0 ? ExpandedPanel.ActualHeight + 14 : 70);
            BannerTranslate.BeginAnimation(TranslateTransform.YProperty, null);
            ExpandedPanel.BeginAnimation(OpacityProperty, null);
            BannerTranslate.Y = startOffset;
            ExpandedPanel.Opacity = 0;

            var slideDown = new DoubleAnimation(startOffset, 0, TimeSpan.FromMilliseconds(260))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            var fadeIn = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(220))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };

            slideDown.Completed += (_, _) =>
            {
                _isAnimating = false;
                if (!_allowClose && _isExpanded && !ExpandedHost.IsMouseOver)
                {
                    _autoHideTimer.Interval = TimeSpan.FromSeconds(1.5);
                    _autoHideTimer.Start();
                }
            };

            BannerTranslate.BeginAnimation(TranslateTransform.YProperty, slideDown);
            ExpandedPanel.BeginAnimation(OpacityProperty, fadeIn);
        }

        private void CollapsedStripHost_MouseEnter(object sender, MouseEventArgs e)
        {
            ExpandFromStrip();
        }

        private void CollapsedStripHost_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            ExpandFromStrip();
        }

        private void ExpandedHost_MouseEnter(object sender, MouseEventArgs e)
        {
            _autoHideTimer.Stop();
        }

        private void ExpandedHost_MouseLeave(object sender, MouseEventArgs e)
        {
            if (_allowClose || !_isExpanded || _isAnimating) return;
            _autoHideTimer.Interval = TimeSpan.FromSeconds(1.5);
            _autoHideTimer.Start();
        }

        public void CloseBanner()
        {
            _allowClose = true;
            _autoHideTimer.Stop();
            try
            {
                if (_hwndSource != null)
                {
                    UnregisterHotKey(_hwndSource.Handle, HotkeyId);
                    _hwndSource.RemoveHook(WndProc);
                }
            }
            catch { }
            Close();
        }

        protected override void OnClosing(CancelEventArgs e)
        {
            // Non-closable by user accidentally pressing Alt+F4 while session is active
            if (!_allowClose)
            {
                e.Cancel = true;
            }
            base.OnClosing(e);
        }

        private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg == WmHotkey && wParam.ToInt32() == HotkeyId)
            {
                handled = true;
                _onDisconnect();
            }
            return IntPtr.Zero;
        }

        private void Banner_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ButtonState == MouseButtonState.Pressed)
            {
                DragMove();
                _anchorCenterX = Left + ActualWidth / 2.0;
            }
        }

        private void BtnDisconnect_Click(object sender, RoutedEventArgs e)
        {
            _onDisconnect();
        }
    }
}
