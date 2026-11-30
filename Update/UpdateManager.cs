using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using VibeDesk.Security;

namespace VibeDesk.Update
{
    public class UpdateInfo
    {
        public bool HasUpdate { get; set; }
        public string LatestVersion { get; set; } = "";
        public string DownloadUrl { get; set; } = "";
        public string ChecksumsUrl { get; set; } = "";
        public string ChecksumsSigUrl { get; set; } = "";
        public long FileSizeBytes { get; set; }
        public string ReleaseNotes { get; set; } = "";
        public string ErrorMessage { get; set; } = "";
    }

    public static class UpdateVerifier
    {
        public static string ComputeSha256Hex(string filePath)
        {
            using var stream = File.OpenRead(filePath);
            byte[] hash = SHA256.HashData(stream);
            return Convert.ToHexString(hash).ToLowerInvariant();
        }

        public static bool VerifyManifestChecksum(string manifestContent, string targetFileName, string actualSha256Hex)
        {
            if (string.IsNullOrWhiteSpace(manifestContent) || string.IsNullOrWhiteSpace(actualSha256Hex))
                return false;

            string normActual = actualSha256Hex.Trim().ToLowerInvariant();
            string[] lines = manifestContent.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (string rawLine in lines)
            {
                string line = rawLine.Trim();
                if (string.IsNullOrEmpty(line)) continue;

                // Supports standard "sha256sum" format: "<64-hex>  <filename>" or "<64-hex> *<filename>"
                int spaceIdx = line.IndexOfAny(new[] { ' ', '\t' });
                if (spaceIdx <= 0) continue;

                string expectedHash = line.Substring(0, spaceIdx).Trim().ToLowerInvariant();
                string fileNamePart = line.Substring(spaceIdx).Trim().TrimStart('*');
                if (fileNamePart.EndsWith(targetFileName, StringComparison.OrdinalIgnoreCase) ||
                    Path.GetFileName(fileNamePart).Equals(targetFileName, StringComparison.OrdinalIgnoreCase))
                {
                    return expectedHash.Length == 64 &&
                           CryptographicOperations.FixedTimeEquals(
                               Encoding.ASCII.GetBytes(expectedHash),
                               Encoding.ASCII.GetBytes(normActual));
                }
            }
            return false;
        }

        public static bool VerifyReleaseSignature(byte[] manifestBytes, byte[] signatureBytes, ReadOnlySpan<byte> trustedPublicKey)
        {
            return DeviceIdentity.Verify(trustedPublicKey, manifestBytes, signatureBytes);
        }
    }

    public class UpdateManager
    {
        public const string DefaultOwner = "Gera9997";
        public const string DefaultRepo = "VibeDesk";

        private readonly string _owner;
        private readonly string _repo;
        private static readonly HttpClient _apiClient = new()
        {
            Timeout = TimeSpan.FromSeconds(20)
        };
        private static readonly HttpClient _downloadClient = new()
        {
            Timeout = TimeSpan.FromMinutes(15) // Generous 15 minutes for 160MB download
        };

        static UpdateManager()
        {
            _apiClient.DefaultRequestHeaders.Add("User-Agent", "VibeDesk-AutoUpdater");
            _downloadClient.DefaultRequestHeaders.Add("User-Agent", "VibeDesk-AutoUpdater");
        }

        public UpdateManager(string owner = DefaultOwner, string repo = DefaultRepo)
        {
            _owner = owner;
            _repo = repo;
        }

        public static void CleanupLeftoverBackup()
        {
            try
            {
                string? currentExe = Process.GetCurrentProcess().MainModule?.FileName ?? Environment.ProcessPath;
                if (!string.IsNullOrEmpty(currentExe))
                {
                    string backup = currentExe + ".bak";
                    if (File.Exists(backup))
                    {
                        File.Delete(backup);
                    }
                }
            }
            catch { }
        }

        public async Task<UpdateInfo> CheckForUpdateAsync(CancellationToken cancellationToken = default)
        {
            string url = $"https://api.github.com/repos/{_owner}/{_repo}/releases/latest";
            Exception? lastEx = null;

            for (int attempt = 1; attempt <= 3; attempt++)
            {
                try
                {
                    using var response = await _apiClient.GetAsync(url, cancellationToken);

                    if (!response.IsSuccessStatusCode)
                    {
                        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
                        {
                            return new UpdateInfo
                            {
                                HasUpdate = false,
                                ErrorMessage = "Релизы на GitHub пока не найдены."
                            };
                        }

                        return new UpdateInfo
                        {
                            HasUpdate = false,
                            ErrorMessage = $"GitHub API ответил с ошибкой: {(int)response.StatusCode} {response.ReasonPhrase}"
                        };
                    }

                    string json = await response.Content.ReadAsStringAsync(cancellationToken);
                    using var doc = JsonDocument.Parse(json);
                    var root = doc.RootElement;

                    string tagName = root.TryGetProperty("tag_name", out var tagProp) ? tagProp.GetString() ?? "" : "";
                    string body = root.TryGetProperty("body", out var bodyProp) ? bodyProp.GetString() ?? "" : "";

                    string downloadUrl = "";
                    string checksumsUrl = "";
                    string checksumsSigUrl = "";
                    long sizeBytes = 0;

                    if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var asset in assets.EnumerateArray())
                        {
                            string name = asset.TryGetProperty("name", out var nameProp) ? nameProp.GetString() ?? "" : "";
                            string assetUrl = asset.TryGetProperty("browser_download_url", out var urlProp) ? urlProp.GetString() ?? "" : "";

                            if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && string.IsNullOrEmpty(downloadUrl))
                            {
                                downloadUrl = assetUrl;
                                sizeBytes = asset.TryGetProperty("size", out var sizeProp) ? sizeProp.GetInt64() : 0;
                            }
                            else if (name.Equals("checksums.sha256", StringComparison.OrdinalIgnoreCase))
                            {
                                checksumsUrl = assetUrl;
                            }
                            else if (name.Equals("checksums.sha256.sig", StringComparison.OrdinalIgnoreCase))
                            {
                                checksumsSigUrl = assetUrl;
                            }
                        }
                    }

                    bool hasUpdate = AppVersion.IsNewer(tagName);

                    return new UpdateInfo
                    {
                        HasUpdate = hasUpdate,
                        LatestVersion = tagName,
                        DownloadUrl = downloadUrl,
                        ChecksumsUrl = checksumsUrl,
                        ChecksumsSigUrl = checksumsSigUrl,
                        FileSizeBytes = sizeBytes,
                        ReleaseNotes = body
                    };
                }
                catch (Exception ex)
                {
                    lastEx = ex;
                    if (attempt < 3)
                    {
                        await Task.Delay(1000, cancellationToken);
                    }
                }
            }

            return new UpdateInfo
            {
                HasUpdate = false,
                ErrorMessage = $"Ошибка проверки обновлений: {lastEx?.Message}"
            };
        }

        /// <summary>
        /// Optional embedded Ed25519 developer public key (32 bytes Base64) for signed release verification.
        /// </summary>
        public static string TrustedReleasePublicKeyBase64 { get; set; } = "";

        public async Task<bool> DownloadAndApplyUpdateAsync(
            string downloadUrl,
            IProgress<(long received, long total, int percent)>? progress = null,
            CancellationToken cancellationToken = default,
            string? checksumsUrl = null,
            string? checksumsSigUrl = null)
        {
            if (string.IsNullOrWhiteSpace(downloadUrl))
                throw new ArgumentException("Ссылка на скачивание пуста.", nameof(downloadUrl));

            string? currentExe = Process.GetCurrentProcess().MainModule?.FileName ?? Environment.ProcessPath;
            if (string.IsNullOrEmpty(currentExe))
                throw new InvalidOperationException("Не удалось определить путь к запущенному исполняемому файлу.");

            string currentDir = Path.GetDirectoryName(currentExe)!;
            string updateFilePath = Path.Combine(currentDir, "VibeDesk_update.exe");

            // Clean up any stale partial downloads or updater scripts
            try { if (File.Exists(updateFilePath)) File.Delete(updateFilePath); } catch { }
            try { string staleUpdater = Path.Combine(currentDir, "VibeDesk_updater.cmd"); if (File.Exists(staleUpdater)) File.Delete(staleUpdater); } catch { }

            // Candidate URLs: Direct GitHub, and fast mirror proxies (bypasses ISP blocks on objects.githubusercontent.com)
            var candidateUrls = new List<string>
            {
                downloadUrl,
                $"https://gh-proxy.com/{downloadUrl}",
                $"https://ghproxy.net/{downloadUrl}"
            };

            Exception? lastError = null;

            foreach (var url in candidateUrls)
            {
                try
                {
                    using var response = await _downloadClient.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
                    if (!response.IsSuccessStatusCode)
                    {
                        continue;
                    }

                    long totalBytes = response.Content.Headers.ContentLength ?? -1L;

                    using (var stream = await response.Content.ReadAsStreamAsync(cancellationToken))
                    using (var fileStream = new FileStream(updateFilePath, FileMode.Create, FileAccess.Write, FileShare.None, 128 * 1024, useAsync: true))
                    {
                        byte[] buffer = new byte[128 * 1024];
                        long totalRead = 0;
                        int read;

                        while ((read = await stream.ReadAsync(buffer, 0, buffer.Length, cancellationToken)) > 0)
                        {
                            await fileStream.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                            totalRead += read;

                            if (totalBytes > 0)
                            {
                                int percent = (int)((totalRead * 100) / totalBytes);
                                progress?.Report((totalRead, totalBytes, percent));
                            }
                            else
                            {
                                progress?.Report((totalRead, -1, 0));
                            }
                        }
                    }

                    // Verify file integrity (must be at least 15 MB)
                    var fileInfo = new FileInfo(updateFilePath);
                    if (!fileInfo.Exists || fileInfo.Length < 15 * 1024 * 1024)
                    {
                        try { if (File.Exists(updateFilePath)) File.Delete(updateFilePath); } catch { }
                        continue;
                    }

                    // Verify SHA-256 checksum & optional Ed25519 signature if provided in release
                    await VerifyDownloadedUpdateAsync(updateFilePath, downloadUrl, checksumsUrl, checksumsSigUrl, cancellationToken);

                    // File downloaded and verified completely. Now apply update and restart!
                    ApplyUpdateAndRestart(updateFilePath, currentExe);
                    return true;
                }
                catch (Exception ex)
                {
                    lastError = ex;
                    try { if (File.Exists(updateFilePath)) File.Delete(updateFilePath); } catch { }
                }
            }

            throw new IOException($"Не удалось загрузить файл обновления (проверены прямой сервер и зеркала): {lastError?.Message}", lastError);
        }

        private static async Task VerifyDownloadedUpdateAsync(
            string updateFilePath,
            string downloadUrl,
            string? checksumsUrl,
            string? checksumsSigUrl,
            CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(checksumsUrl))
            {
                if (!string.IsNullOrWhiteSpace(TrustedReleasePublicKeyBase64))
                    throw new SecurityException("В релизе отсутствует checksums.sha256 для проверки подписи обновления.");
                return;
            }

            byte[] manifestBytes = await DownloadSmallAssetAsync(checksumsUrl, cancellationToken);

            if (!string.IsNullOrWhiteSpace(TrustedReleasePublicKeyBase64))
            {
                if (string.IsNullOrWhiteSpace(checksumsSigUrl))
                    throw new SecurityException("В релизе отсутствует цифровая подпись checksums.sha256.sig.");

                byte[] sigBytes = await DownloadSmallAssetAsync(checksumsSigUrl, cancellationToken);
                byte[] pubKey = Convert.FromBase64String(TrustedReleasePublicKeyBase64);
                if (!UpdateVerifier.VerifyReleaseSignature(manifestBytes, sigBytes, pubKey))
                    throw new SecurityException("Цифровая подпись файла обновлений недействительна!");
            }

            string manifestText = Encoding.UTF8.GetString(manifestBytes);
            string actualSha256 = UpdateVerifier.ComputeSha256Hex(updateFilePath);
            string targetFileName = Path.GetFileName(new Uri(downloadUrl).AbsolutePath);
            if (string.IsNullOrWhiteSpace(targetFileName)) targetFileName = "VibeDesk.exe";

            if (!UpdateVerifier.VerifyManifestChecksum(manifestText, targetFileName, actualSha256))
            {
                try { File.Delete(updateFilePath); } catch { }
                throw new SecurityException("Контрольная сумма SHA-256 скачанного обновления не совпадает с checksums.sha256!");
            }
        }

        private static async Task<byte[]> DownloadSmallAssetAsync(string url, CancellationToken cancellationToken)
        {
            var candidates = new[] { url, $"https://gh-proxy.com/{url}", $"https://ghproxy.net/{url}" };
            foreach (var candidate in candidates)
            {
                try
                {
                    using var resp = await _apiClient.GetAsync(candidate, cancellationToken);
                    if (resp.IsSuccessStatusCode)
                        return await resp.Content.ReadAsByteArrayAsync(cancellationToken);
                }
                catch { }
            }
            throw new IOException($"Не удалось скачать файл проверки целостности: {url}");
        }

        private static void ApplyUpdateAndRestart(string newFilePath, string currentExe)
        {
            string backupPath = currentExe + ".bak";

            try
            {
                // 1. Remove old backup if present
                try { if (File.Exists(backupPath)) File.Delete(backupPath); } catch { }

                // 2. Rename running exe to backup (Windows NTFS allows renaming a running executable!)
                File.Move(currentExe, backupPath, overwrite: true);

                // 3. Move newly downloaded update file into place as currentExe (instant, same volume, full Unicode support!)
                File.Move(newFilePath, currentExe, overwrite: true);

                // 4. Start the updated executable!
                Process.Start(new ProcessStartInfo
                {
                    FileName = currentExe,
                    UseShellExecute = true,
                    WorkingDirectory = Path.GetDirectoryName(currentExe)
                });

                // 5. Exit immediately so the new instance runs clean
                Environment.Exit(0);
            }
            catch (Exception ex)
            {
                // Fallback: If direct move failed, use PowerShell with full Unicode support
                try
                {
                    int pid = Environment.ProcessId;
                    string psCmd = $"Start-Sleep -Seconds 1; Wait-Process -Id {pid} -Timeout 5 -ErrorAction SilentlyContinue; Move-Item -LiteralPath '{newFilePath}' -Destination '{currentExe}' -Force; Start-Process -FilePath '{currentExe}'";
                    Process.Start(new ProcessStartInfo
                    {
                        FileName = "powershell.exe",
                        Arguments = $"-NoProfile -NonInteractive -WindowStyle Hidden -Command \"{psCmd}\"",
                        CreateNoWindow = true,
                        UseShellExecute = false
                    });
                    Environment.Exit(0);
                }
                catch
                {
                    throw new IOException($"Не удалось применить обновление: {ex.Message}", ex);
                }
            }
        }
    }
}
