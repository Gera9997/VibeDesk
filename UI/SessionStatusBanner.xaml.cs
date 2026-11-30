using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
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
        private bool _allowClose;
        private HwndSource? _hwndSource;

        public SessionStatusBanner(string clientId, string sasDisplay, bool viewOnly, Action onDisconnect)
        {
            InitializeComponent();
            _onDisconnect = onDisconnect;

            string mode = viewOnly ? "Только просмотр" : "Управление";
            TxtBannerInfo.Text = $"🔒 Сеанс с {DeviceIdentity.FormatVibeId(clientId)} ({mode}) • SAS: {sasDisplay}";

            Loaded += (_, _) =>
            {
                Left = (SystemParameters.PrimaryScreenWidth - ActualWidth) / 2.0;
                Top = 10;

                var helper = new WindowInteropHelper(this);
                _hwndSource = HwndSource.FromHwnd(helper.Handle);
                _hwndSource?.AddHook(WndProc);
                try { RegisterHotKey(helper.Handle, HotkeyId, ModControl | ModAlt, VkPause); } catch { }
            };
        }

        public void CloseBanner()
        {
            _allowClose = true;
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
            if (e.ButtonState == MouseButtonState.Pressed) DragMove();
        }

        private void BtnDisconnect_Click(object sender, RoutedEventArgs e)
        {
            _onDisconnect();
        }
    }
}
