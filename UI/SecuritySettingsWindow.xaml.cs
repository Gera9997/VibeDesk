using System;
using System.Diagnostics;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using VibeDesk.Infrastructure;
using VibeDesk.Security;

namespace VibeDesk.UI
{
    public partial class SecuritySettingsWindow : Window
    {
        private sealed class TrustedViewItem
        {
            public string PublicKeyBase64 { get; init; } = string.Empty;
            public string DisplayTitle { get; init; } = string.Empty;
            public string DisplaySub { get; init; } = string.Empty;
        }

        private readonly DeviceIdentity _identity;
        private readonly SecurityStore _store;
        private readonly AppSettings _appSettings;
        private readonly Action? _onSignalingChanged;

        public SecuritySettingsWindow(
            DeviceIdentity identity,
            SecurityStore store,
            Action? onSignalingChanged = null,
            AppSettings? appSettings = null)
        {
            InitializeComponent();
            _identity = identity;
            _store = store;
            _onSignalingChanged = onSignalingChanged;
            _appSettings = appSettings ?? new AppSettings();

            TxtIdentityInfo.Text = $"Vibe ID: {_identity.FormattedVibeId}";
            TxtFingerprint.Text = $"Отпечаток: {_identity.Fingerprint}";

            TxtBrokerHost.Text = _store.CustomSignalingHost;
            TxtBrokerPort.Text = _store.CustomSignalingPort.ToString();

            ChkAutoStart.IsChecked = AppSettings.IsAutoStartEnabled();
            ChkMinimizeToTray.IsChecked = _appSettings.Data.MinimizeToTrayOnClose;

            RefreshState();
        }

        private void RefreshState()
        {
            TxtPasswordStatus.Text = _store.PasswordEnabled ? "Включён (Argon2id)" : "Выключен";
            BtnClearPassword.IsEnabled = _store.PasswordEnabled;

            var items = _store.GetTrustedDevices()
                .Select(d => new TrustedViewItem
                {
                    PublicKeyBase64 = d.PublicKeyBase64,
                    DisplayTitle = $"{DeviceIdentity.FormatVibeId(d.DeviceId)} ({d.Alias})",
                    DisplaySub = (d.ViewOnly ? "Только просмотр" : "Полное управление") + $" • Добавлен {d.AddedAtUtc.ToLocalTime():dd.MM.yyyy HH:mm}"
                })
                .ToList();

            ListTrusted.ItemsSource = items;
            TxtNoTrusted.Visibility = items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ButtonState == MouseButtonState.Pressed) DragMove();
        }

        private void BtnSavePassword_Click(object sender, RoutedEventArgs e)
        {
            string pwd = PwdNewPassword.Password;
            if (string.IsNullOrEmpty(pwd) || pwd.Length < SecurityStore.MinPasswordLength)
            {
                VibeMessageBox.Show(this, $"Пароль должен содержать минимум {SecurityStore.MinPasswordLength} символов.", "Безопасность", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            _store.SetPassword(pwd);
            PwdNewPassword.Clear();
            RefreshState();
            VibeMessageBox.Show(this, "Постоянный пароль сохранён (хэш Argon2id защищён Windows DPAPI).", "Безопасность", MessageBoxButton.OK, MessageBoxImage.Information);
        }

        private void BtnClearPassword_Click(object sender, RoutedEventArgs e)
        {
            _store.ClearPassword();
            RefreshState();
            VibeMessageBox.Show(this, "Доступ по постоянному паролю отключён.", "Безопасность", MessageBoxButton.OK, MessageBoxImage.Information);
        }

        private void BtnRemoveTrusted_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn && btn.Tag is string pubB64)
            {
                _store.RemoveTrustedDevice(pubB64);
                RefreshState();
            }
        }

        private void BtnSaveSignaling_Click(object sender, RoutedEventArgs e)
        {
            int port = 8883;
            if (!string.IsNullOrWhiteSpace(TxtBrokerPort.Text) && (!int.TryParse(TxtBrokerPort.Text.Trim(), out port) || port <= 0 || port > 65535))
            {
                VibeMessageBox.Show(this, "Укажите корректный порт (1–65535).", "Безопасность", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            _store.SetCustomSignaling(TxtBrokerHost.Text.Trim(), port, useTls: true);
            _onSignalingChanged?.Invoke();
            VibeMessageBox.Show(this, "Настройки сервера сигналинга сохранены.", "Безопасность", MessageBoxButton.OK, MessageBoxImage.Information);
        }

        private void ChkAutoStart_Click(object sender, RoutedEventArgs e)
        {
            bool enabled = ChkAutoStart.IsChecked == true;
            if (!AppSettings.SetAutoStartEnabled(enabled))
            {
                ChkAutoStart.IsChecked = !enabled;
                VibeMessageBox.Show(this, "Не удалось обновить настройку автозапуска в реестре Windows.", "Система", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private void ChkMinimizeToTray_Click(object sender, RoutedEventArgs e)
        {
            _appSettings.Data.MinimizeToTrayOnClose = ChkMinimizeToTray.IsChecked == true;
            _appSettings.Save();
        }

        private void BtnOpenDataFolder_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                AppPaths.EnsureDirectories();
                Process.Start(new ProcessStartInfo
                {
                    FileName = AppPaths.DataDirectory,
                    UseShellExecute = true
                });
            }
            catch { }
        }

        private void BtnClose_Click(object sender, RoutedEventArgs e)
        {
            Close();
        }
    }
}
