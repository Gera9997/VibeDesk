using System;
using System.IO;

namespace VibeDesk.Infrastructure
{
    /// <summary>
    /// Centralized resolution for program installation paths and persistent user data/cache directories.
    /// Keeps binaries cleanly separated from writable user state (AppData / portable Data folder).
    /// </summary>
    public static class AppPaths
    {
        public const string AppUserModelId = "Gera9997.VibeDesk";
        public const string AppFolderName = "VibeDesk";

        private static readonly object _ioLock = new();

        /// <summary>
        /// Directory where VibeDesk.exe and VibeWatchdog.exe reside (e.g. C:\Program Files\VibeDesk\).
        /// </summary>
        public static string InstallDirectory
        {
            get
            {
                string? exeDir = Path.GetDirectoryName(Environment.ProcessPath);
                if (!string.IsNullOrWhiteSpace(exeDir)) return exeDir;
                return AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            }
        }

        public static string VibeDeskExePath => Path.Combine(InstallDirectory, "VibeDesk.exe");
        public static string WatchdogExePath => Path.Combine(InstallDirectory, "VibeWatchdog.exe");
        public static string UninstallerExePath => Path.Combine(InstallDirectory, "unins000.exe");

        /// <summary>
        /// True when VibeDesk is installed (Program Files or Inno Setup uninstaller present next to binary).
        /// </summary>
        public static bool IsInstalledApp
        {
            get
            {
                if (File.Exists(UninstallerExePath)) return true;

                string dir = InstallDirectory.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
                string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
                string pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;

                return (!string.IsNullOrEmpty(pf) && dir.StartsWith(pf, StringComparison.OrdinalIgnoreCase)) ||
                       (!string.IsNullOrEmpty(pf86) && dir.StartsWith(pf86, StringComparison.OrdinalIgnoreCase));
            }
        }

        /// <summary>
        /// Optional portable mode when Data\ or portable.flag sits next to the executable (outside Program Files).
        /// </summary>
        public static bool IsPortableMode
        {
            get
            {
                if (IsInstalledApp) return false;
                string portableData = Path.Combine(InstallDirectory, "Data");
                string portableFlag = Path.Combine(InstallDirectory, "portable.flag");
                return Directory.Exists(portableData) || File.Exists(portableFlag);
            }
        }

        /// <summary>
        /// Persistent writable user data directory (%AppData%\VibeDesk or portable Data folder).
        /// Survives app updates, reinstalls, and executable relocations.
        /// </summary>
        public static string DataDirectory => IsPortableMode
            ? Path.Combine(InstallDirectory, "Data")
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), AppFolderName);

        public static string CacheDirectory => Path.Combine(DataDirectory, "cache");
        public static string ThumbnailsDirectory => Path.Combine(DataDirectory, "thumbnails");
        public static string UpdatesDirectory => Path.Combine(CacheDirectory, "updates");
        public static string LogsDirectory => Path.Combine(DataDirectory, "logs");

        public static string IdentityFilePath => Path.Combine(DataDirectory, "identity.dat");
        public static string SecurityFilePath => Path.Combine(DataDirectory, "security.dat");
        public static string RecentFilePath => Path.Combine(DataDirectory, "recent.json");
        public static string SettingsFilePath => Path.Combine(DataDirectory, "settings.json");

        public static void EnsureDirectories()
        {
            Directory.CreateDirectory(DataDirectory);
            Directory.CreateDirectory(CacheDirectory);
            Directory.CreateDirectory(ThumbnailsDirectory);
            Directory.CreateDirectory(UpdatesDirectory);
            Directory.CreateDirectory(LogsDirectory);
        }

        /// <summary>
        /// Writes UTF-8 text atomically via temp + backup replacement so recent connections and settings
        /// never get truncated or lost across abrupt exits or updates.
        /// </summary>
        public static void WriteAllTextAtomic(string targetPath, string content)
        {
            string? dir = Path.GetDirectoryName(targetPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            string tmpPath = targetPath + ".tmp";
            string bakPath = targetPath + ".bak";

            lock (_ioLock)
            {
                File.WriteAllText(tmpPath, content);
                if (File.Exists(targetPath))
                {
                    try
                    {
                        File.Replace(tmpPath, targetPath, bakPath, ignoreMetadataErrors: true);
                        return;
                    }
                    catch
                    {
                        // Fallback if target is on a filesystem that rejects File.Replace
                    }
                }
                File.Move(tmpPath, targetPath, overwrite: true);
            }
        }

        /// <summary>
        /// Reads text from targetPath, falling back to .bak if primary file is missing or corrupted.
        /// </summary>
        public static string? ReadAllTextWithBackup(string targetPath)
        {
            if (File.Exists(targetPath))
            {
                string text = File.ReadAllText(targetPath);
                if (!string.IsNullOrWhiteSpace(text)) return text;
            }

            string bakPath = targetPath + ".bak";
            if (File.Exists(bakPath))
            {
                string bakText = File.ReadAllText(bakPath);
                if (!string.IsNullOrWhiteSpace(bakText)) return bakText;
            }

            return null;
        }
    }
}
