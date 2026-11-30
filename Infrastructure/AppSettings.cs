using System;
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
    /// Persists user preferences in settings.json and manages Windows startup registration.
    /// </summary>
    public sealed class AppSettings
    {
        private const string RunRegistryKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string RunValueName = "VibeDesk";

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
                using var key = Registry.CurrentUser.OpenSubKey(RunRegistryKey, writable: true)
                    ?? Registry.CurrentUser.CreateSubKey(RunRegistryKey, writable: true);

                if (key == null) return false;

                if (enabled)
                {
                    string exeToRun = File.Exists(AppPaths.WatchdogExePath)
                        ? AppPaths.WatchdogExePath
                        : AppPaths.VibeDeskExePath;
                    key.SetValue(RunValueName, $"\"{exeToRun}\" --minimized");
                }
                else
                {
                    key.DeleteValue(RunValueName, throwOnMissingValue: false);
                }
                return true;
            }
            catch
            {
                return false;
            }
        }
    }
}
