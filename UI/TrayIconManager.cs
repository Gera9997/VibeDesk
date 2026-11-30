using System;
using System.IO;
using System.Windows;
using VibeDesk.Security;

namespace VibeDesk.UI
{
    /// <summary>
    /// Manages the Windows system tray icon and context menu so VibeDesk stays reachable
    /// in the background when minimized/closed to tray.
    /// </summary>
    public sealed class TrayIconManager : IDisposable
    {
        private readonly System.Windows.Forms.NotifyIcon _notifyIcon;
        private readonly System.Drawing.Icon? _trayIcon;
        private readonly System.Windows.Forms.ToolStripMenuItem _idItem;
        private bool _disposed;

        public TrayIconManager(
            string vibeId,
            Action onShowWindow,
            Action onCopyId,
            Action onExitApp)
        {
            _trayIcon = LoadAppIcon();

            var menu = new System.Windows.Forms.ContextMenuStrip();
            var openItem = new System.Windows.Forms.ToolStripMenuItem("Открыть VibeDesk");
            openItem.Font = new System.Drawing.Font(openItem.Font, System.Drawing.FontStyle.Bold);
            openItem.Click += (_, _) => onShowWindow();

            _idItem = new System.Windows.Forms.ToolStripMenuItem($"ID: {DeviceIdentity.FormatVibeId(vibeId)} (копировать)");
            _idItem.Click += (_, _) => onCopyId();

            var exitItem = new System.Windows.Forms.ToolStripMenuItem("Выход");
            exitItem.Click += (_, _) => onExitApp();

            menu.Items.Add(openItem);
            menu.Items.Add(_idItem);
            menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
            menu.Items.Add(exitItem);

            _notifyIcon = new System.Windows.Forms.NotifyIcon
            {
                Icon = _trayIcon ?? System.Drawing.SystemIcons.Application,
                Text = $"VibeDesk ({DeviceIdentity.FormatVibeId(vibeId)})",
                ContextMenuStrip = menu,
                Visible = true
            };

            _notifyIcon.MouseClick += (_, e) =>
            {
                if (e.Button == System.Windows.Forms.MouseButtons.Left)
                {
                    onShowWindow();
                }
            };
            _notifyIcon.DoubleClick += (_, _) => onShowWindow();
        }

        public void ShowBalloon(string title, string text)
        {
            if (_disposed) return;
            try
            {
                _notifyIcon.ShowBalloonTip(2500, title, text, System.Windows.Forms.ToolTipIcon.Info);
            }
            catch { }
        }

        private static System.Drawing.Icon? LoadAppIcon()
        {
            try
            {
                var res = Application.GetResourceStream(new Uri("pack://application:,,,/Assets/icon.ico"));
                if (res != null)
                {
                    using Stream s = res.Stream;
                    return new System.Drawing.Icon(s);
                }
            }
            catch { }

            try
            {
                string? exe = Environment.ProcessPath;
                if (!string.IsNullOrEmpty(exe) && File.Exists(exe))
                {
                    return System.Drawing.Icon.ExtractAssociatedIcon(exe);
                }
            }
            catch { }

            return null;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try
            {
                _notifyIcon.Visible = false;
                _notifyIcon.ContextMenuStrip?.Dispose();
                _notifyIcon.Dispose();
                _trayIcon?.Dispose();
            }
            catch { }
        }
    }
}
