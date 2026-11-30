using System;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using VibeDesk.Network;
using VibeDesk.Network.Protocol;
using VibeDesk.Security;

namespace VibeDesk.UI
{
    public partial class ConnectionApprovalWindow : Window
    {
        private readonly DispatcherTimer _timer;
        private int _secondsRemaining = 30;
        private HostAuthDecision _decision = new() { Approved = false, Status = AuthStatus.Rejected };

        public ConnectionApprovalWindow(HostAuthPrompt prompt)
        {
            InitializeComponent();

            TxtPeerSummary.Text = $"Устройство {DeviceIdentity.FormatVibeId(prompt.ClientId)} запрашивает доступ к экрану.";
            TxtPeerDetails.Text = $"Vibe ID: {DeviceIdentity.FormatVibeId(prompt.ClientId)} • Адрес: {prompt.RemoteEndPoint}";
            TxtFingerprint.Text = $"Отпечаток Ed25519: {prompt.ClientFingerprint}";
            TxtSasCode.Text = prompt.SasDisplay;

            _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _timer.Tick += (_, _) =>
            {
                _secondsRemaining--;
                TxtCountdown.Text = $"{_secondsRemaining} с";
                if (_secondsRemaining <= 0)
                {
                    _timer.Stop();
                    _decision = new HostAuthDecision { Approved = false, Status = AuthStatus.Timeout };
                    Close();
                }
            };
            _timer.Start();

            Closed += (_, _) => _timer.Stop();
            VibeAudio.PlaySoftChime();
        }

        public HostAuthDecision ShowApprovalDialog()
        {
            ShowDialog();
            return _decision;
        }

        private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ButtonState == MouseButtonState.Pressed) DragMove();
        }

        private void BtnAccept_Click(object sender, RoutedEventArgs e)
        {
            _timer.Stop();
            _decision = new HostAuthDecision
            {
                Approved = true,
                ViewOnly = ChkViewOnly.IsChecked == true,
                TrustDevice = ChkTrustDevice.IsChecked == true,
                Status = AuthStatus.Approved
            };
            Close();
        }

        private void BtnReject_Click(object sender, RoutedEventArgs e)
        {
            _timer.Stop();
            _decision = new HostAuthDecision
            {
                Approved = false,
                Status = AuthStatus.Rejected
            };
            Close();
        }
    }
}
