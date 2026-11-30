using System;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using Microsoft.Win32;

namespace VibeDesk.Infrastructure
{
    public sealed class AppSettingsData
    {
        public bool MinimizeToTrayOnClose { get; set; } = true;
        public bool StartMinimized { get; set; } = false;
        public float StreamScale { get; set; } = 0.75f;
        public int StreamFps { get; set; } = 25;
        public byte StreamMode { get; set; } = 0;
    }

    /// <summary>
    /// Persists user preferences in settings.json and manages elevated Windows Task Scheduler autostart
    /// (since VibeDesk requires administrator privileges, HKCU\Run is skipped by Windows UAC).
    /// </summary>
    public sealed class AppSettings
    {
        private const string RunRegistryKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string RunValueName = "VibeDesk";
        private const string TaskName = "VibeDeskAutoStart";

        private readonly string _filePath;
        public AppSettingsData Data { get; private set; } = new();

        public AppSettings(string? filePath = null)
        {
            _filePath = string.IsNullOrWhiteSpace(filePath) ? AppPaths.SettingsFilePath : filePath;
            Load();
        }

        public void Load()
        {
            try
            {
                string? json = AppPaths.ReadAllTextWithBackup(_filePath);
                if (!string.IsNullOrWhiteSpace(json))
                {
                    var loaded = JsonSerializer.Deserialize<AppSettingsData>(json);
                    if (loaded != null)
                    {
                        Data = loaded;
                    }
                }
            }
            catch
            {
                Data = new AppSettingsData();
            }
        }

        public void Save()
        {
            try
            {
                string json = JsonSerializer.Serialize(Data, new JsonSerializerOptions { WriteIndented = true });
                AppPaths.WriteAllTextAtomic(_filePath, json);
            }
            catch { }
        }

        public static bool IsAutoStartEnabled()
        {
            try
            {
                int code = RunSchtasks($"/Query /TN \"{TaskName}\"");
                if (code == 0) return true;
            }
            catch { }

            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(RunRegistryKey, writable: false);
                return key?.GetValue(RunValueName) is string val && !string.IsNullOrWhiteSpace(val);
            }
            catch
            {
                return false;
            }
        }

        public static bool SetAutoStartEnabled(bool enabled)
        {
            try
            {
                // Clean up legacy HKCU\Run entry if present
                try
                {
                    using var key = Registry.CurrentUser.OpenSubKey(RunRegistryKey, writable: true);
                    key?.DeleteValue(RunValueName, throwOnMissingValue: false);
                }
                catch { }

                if (enabled)
                {
                    string exeToRun = File.Exists(AppPaths.WatchdogExePath)
                        ? AppPaths.WatchdogExePath
                        : AppPaths.VibeDeskExePath;
                    string args = $"/Create /TN \"{TaskName}\" /TR \"\\\"{exeToRun}\\\" --minimized\" /SC ONLOGON /RL HIGHEST /F";
                    return RunSchtasks(args) == 0;
                }
                else
                {
                    int code = RunSchtasks($"/Delete /TN \"{TaskName}\" /F");
                    return code == 0 || !IsAutoStartEnabled();
                }
            }
            catch
            {
                return false;
            }
        }

        private static int RunSchtasks(string arguments)
        {
            using var proc = Process.Start(new ProcessStartInfo
            {
                FileName = "schtasks.exe",
                Arguments = arguments,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            });
            if (proc == null) return -1;
            proc.WaitForExit(5000);
            return proc.ExitCode;
        }
    }
}
