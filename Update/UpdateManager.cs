using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using VibeDesk.Infrastructure;
using VibeDesk.Security;

namespace VibeDesk.Update
{
    public class UpdateInfo
    {
        public bool HasUpdate { get; set; }
        public string LatestVersion { get; set; } = "";
        public string DownloadUrl { get; set; } = "";
        public string InstallerUrl { get; set; } = "";
        public string ChecksumsUrl { get; set; } = "";
        public string ChecksumsSigUrl { get; set; } = "";
        public long FileSizeBytes { get; set; }
        public long InstallerSizeBytes { get; set; }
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

        private static readonly HttpClient _apiClient = CreateHttpClient(TimeSpan.FromSeconds(15), allowAutoRedirect: true);
        private static readonly HttpClient _noRedirectClient = CreateHttpClient(TimeSpan.FromSeconds(10), allowAutoRedirect: false);
        private static readonly HttpClient _downloadClient = CreateHttpClient(TimeSpan.FromMinutes(15), allowAutoRedirect: true);

        private static HttpClient CreateHttpClient(TimeSpan timeout, bool allowAutoRedirect)
        {
            var handler = new SocketsHttpHandler
            {
                AutomaticDecompression = DecompressionMethods.All,
                AllowAutoRedirect = allowAutoRedirect,
                PooledConnectionLifetime = TimeSpan.FromMinutes(2)
            };
            var client = new HttpClient(handler) { Timeout = timeout };
            client.DefaultRequestHeaders.Add("User-Agent", "VibeDesk-AutoUpdater");
            client.DefaultRequestHeaders.Add("Accept", "application/vnd.github+json");
            return client;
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

            try
            {
                if (Directory.Exists(AppPaths.UpdatesDirectory))
                {
                    foreach (var file in Directory.GetFiles(AppPaths.UpdatesDirectory, "*.exe"))
                    {
                        try { File.Delete(file); } catch { }
                    }
                }
            }
            catch { }
        }

        public async Task<UpdateInfo> CheckForUpdateAsync(CancellationToken cancellationToken = default)
        {
            string apiUrl = $"https://api.github.com/repos/{_owner}/{_repo}/releases/latest";
            string[] apiCandidates = new[]
            {
                apiUrl,
                $"https://gh-proxy.com/{apiUrl}",
                $"https://ghproxy.net/{apiUrl}"
            };

            Exception? lastEx = null;
            string? lastErrorMsg = null;

            foreach (string url in apiCandidates)
            {
                for (int attempt = 1; attempt <= 2; attempt++)
                {
                    try
                    {
                        using var request = new HttpRequestMessage(HttpMethod.Get, url);
                        request.Version = HttpVersion.Version11;
                        using var response = await _apiClient.SendAsync(request, cancellationToken);

                        if (!response.IsSuccessStatusCode)
                        {
                            if (response.StatusCode == HttpStatusCode.NotFound)
                            {
                                lastErrorMsg = "Релизы на GitHub пока не найдены.";
                                break;
                            }
                            lastErrorMsg = $"GitHub API ответил с ошибкой: {(int)response.StatusCode} {response.ReasonPhrase}";
                            continue;
                        }

                        string json = await response.Content.ReadAsStringAsync(cancellationToken);
                        if (string.IsNullOrWhiteSpace(json) || json.IndexOf('\0') >= 0)
                        {
                            throw new InvalidDataException("Получен повреждённый ответ от сервера обновлений (содержит нулевые байты).");
                        }

                        return ParseReleaseJson(json);
                    }
                    catch (Exception ex)
                    {
                        lastEx = ex;
                        if (attempt < 2)
                        {
                            await Task.Delay(500, cancellationToken);
                        }
                    }
                }
            }

            // Fallback: inspect redirect of https://github.com/<owner>/<repo>/releases/latest
            try
            {
                var redirectInfo = await CheckLatestViaWebRedirectAsync(cancellationToken);
                if (redirectInfo != null) return redirectInfo;
            }
            catch (Exception ex)
            {
                lastEx ??= ex;
            }

            return new UpdateInfo
            {
                HasUpdate = false,
                ErrorMessage = lastErrorMsg ?? $"Ошибка проверки обновлений: {lastEx?.Message}"
            };
        }

        private UpdateInfo ParseReleaseJson(string json)
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            string tagName = root.TryGetProperty("tag_name", out var tagProp) ? tagProp.GetString() ?? "" : "";
            string body = root.TryGetProperty("body", out var bodyProp) ? bodyProp.GetString() ?? "" : "";

            string downloadUrl = "";
            string installerUrl = "";
            string checksumsUrl = "";
            string checksumsSigUrl = "";
            long sizeBytes = 0;
            long installerSizeBytes = 0;

            if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
            {
                foreach (var asset in assets.EnumerateArray())
                {
                    string name = asset.TryGetProperty("name", out var nameProp) ? nameProp.GetString() ?? "" : "";
                    string assetUrl = asset.TryGetProperty("browser_download_url", out var urlProp) ? urlProp.GetString() ?? "" : "";
                    long assetSize = asset.TryGetProperty("size", out var sizeProp) ? sizeProp.GetInt64() : 0;

                    if (name.StartsWith("VibeDeskSetup", StringComparison.OrdinalIgnoreCase) &&
                        name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                    {
                        installerUrl = assetUrl;
                        installerSizeBytes = assetSize;
                    }
                    else if (name.Equals("VibeDesk.exe", StringComparison.OrdinalIgnoreCase))
                    {
                        downloadUrl = assetUrl;
                        sizeBytes = assetSize;
                    }
                    else if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) &&
                             !name.StartsWith("VibeWatchdog", StringComparison.OrdinalIgnoreCase) &&
                             string.IsNullOrEmpty(downloadUrl))
                    {
                        downloadUrl = assetUrl;
                        sizeBytes = assetSize;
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

            if (string.IsNullOrEmpty(downloadUrl) && !string.IsNullOrEmpty(installerUrl))
            {
                downloadUrl = installerUrl;
                sizeBytes = installerSizeBytes;
            }

            return new UpdateInfo
            {
                HasUpdate = AppVersion.IsNewer(tagName),
                LatestVersion = tagName,
                DownloadUrl = downloadUrl,
                InstallerUrl = installerUrl,
                ChecksumsUrl = checksumsUrl,
                ChecksumsSigUrl = checksumsSigUrl,
                FileSizeBytes = sizeBytes,
                InstallerSizeBytes = installerSizeBytes,
                ReleaseNotes = body
            };
        }

        private async Task<UpdateInfo?> CheckLatestViaWebRedirectAsync(CancellationToken cancellationToken)
        {
            string latestWebUrl = $"https://github.com/{_owner}/{_repo}/releases/latest";
            string[] candidates = new[] { latestWebUrl, $"https://gh-proxy.com/{latestWebUrl}" };

            foreach (string url in candidates)
            {
                try
                {
                    using var req = new HttpRequestMessage(HttpMethod.Get, url);
                    req.Version = HttpVersion.Version11;
                    using var resp = await _noRedirectClient.SendAsync(req, cancellationToken);
                    if ((int)resp.StatusCode is >= 300 and < 400 && resp.Headers.Location != null)
                    {
                        string loc = resp.Headers.Location.ToString();
                        int tagIdx = loc.LastIndexOf("/tag/", StringComparison.OrdinalIgnoreCase);
                        if (tagIdx >= 0)
                        {
                            string tagName = loc[(tagIdx + 5)..].Trim('/');
                            if (!string.IsNullOrWhiteSpace(tagName))
                            {
                                string baseRelease = $"https://github.com/{_owner}/{_repo}/releases/download/{tagName}";
                                return new UpdateInfo
                                {
                                    HasUpdate = AppVersion.IsNewer(tagName),
                                    LatestVersion = tagName,
                                    DownloadUrl = $"{baseRelease}/VibeDesk.exe",
                                    InstallerUrl = $"{baseRelease}/VibeDeskSetup.exe",
                                    ChecksumsUrl = $"{baseRelease}/checksums.sha256"
                                };
                            }
                        }
                    }
                }
                catch { }
            }

            return null;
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
            string? checksumsSigUrl = null,
            string? installerUrl = null,
            Action? onBeforeExit = null)
        {
            bool useInstaller = AppPaths.IsInstalledApp && !string.IsNullOrWhiteSpace(installerUrl);
            string effectiveUrl = useInstaller ? installerUrl! : downloadUrl;

            if (string.IsNullOrWhiteSpace(effectiveUrl))
                throw new ArgumentException("Ссылка на скачивание пуста.", nameof(downloadUrl));

            string? currentExe = Process.GetCurrentProcess().MainModule?.FileName ?? Environment.ProcessPath;
            if (string.IsNullOrEmpty(currentExe))
                throw new InvalidOperationException("Не удалось определить путь к запущенному исполняемому файлу.");

            string currentDir = Path.GetDirectoryName(currentExe)!;
            string updateFilePath = useInstaller
                ? Path.Combine(AppPaths.UpdatesDirectory, "VibeDeskSetup_update.exe")
                : Path.Combine(currentDir, "VibeDesk_update.exe");

            Directory.CreateDirectory(Path.GetDirectoryName(updateFilePath)!);

            // Clean up any stale partial downloads or updater scripts
            try { if (File.Exists(updateFilePath)) File.Delete(updateFilePath); } catch { }
            try { string staleUpdater = Path.Combine(currentDir, "VibeDesk_updater.cmd"); if (File.Exists(staleUpdater)) File.Delete(staleUpdater); } catch { }

            var candidateUrls = new List<string>
            {
                effectiveUrl,
                $"https://gh-proxy.com/{effectiveUrl}",
                $"https://ghproxy.net/{effectiveUrl}"
            };

            Exception? lastError = null;
            bool downloadedAndVerified = false;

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
                    await VerifyDownloadedUpdateAsync(updateFilePath, effectiveUrl, checksumsUrl, checksumsSigUrl, cancellationToken);
                    downloadedAndVerified = true;
                    break;
                }
                catch (Exception ex)
                {
                    lastError = ex;
                    try { if (File.Exists(updateFilePath)) File.Delete(updateFilePath); } catch { }
                }
            }

            if (!downloadedAndVerified)
            {
                throw new IOException($"Не удалось загрузить файл обновления (проверены прямой сервер и зеркала): {lastError?.Message}", lastError);
            }

            if (useInstaller)
            {
                RunSilentInstallerAndExit(updateFilePath, onBeforeExit);
            }
            else
            {
                ApplyUpdateAndRestart(updateFilePath, currentExe, onBeforeExit);
            }
            return true;
        }

        private static void InvokeOnBeforeExit(Action? onBeforeExit)
        {
            try { onBeforeExit?.Invoke(); } catch { }
        }

        private static void RunSilentInstallerAndExit(string installerPath, Action? onBeforeExit)
        {
            string installDir = AppPaths.InstallDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string setupLog = Path.Combine(AppPaths.LogsDirectory, $"setup_update_{DateTime.Now:yyyyMMdd_HHmmss}.log");
            try { Directory.CreateDirectory(AppPaths.LogsDirectory); } catch { }

            // Pass exact target directory and log path; avoid /SUPPRESSMSGBOXES so real errors aren't swallowed silently,
            // and avoid /RESTARTAPPLICATIONS because Inno's [Run] launches the updated app after closing.
            var psi = new ProcessStartInfo
            {
                FileName = installerPath,
                Arguments = $"/SILENT /CLOSEAPPLICATIONS /DIR=\"{installDir}\" /LOG=\"{setupLog}\"",
                UseShellExecute = true,
                WorkingDirectory = Path.GetDirectoryName(installerPath)
            };

            var proc = Process.Start(psi) ?? throw new IOException("Не удалось запустить установщик обновления.");

            InvokeOnBeforeExit(onBeforeExit);
            Environment.Exit(0);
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
                    using var req = new HttpRequestMessage(HttpMethod.Get, candidate);
                    req.Version = HttpVersion.Version11;
                    using var resp = await _apiClient.SendAsync(req, cancellationToken);
                    if (resp.IsSuccessStatusCode)
                        return await resp.Content.ReadAsByteArrayAsync(cancellationToken);
                }
                catch { }
            }
            throw new IOException($"Не удалось скачать файл проверки целостности: {url}");
        }

        internal static void TryReplaceExecutableInPlace(string newFilePath, string currentExe, string backupPath)
        {
            bool movedOldToBackup = false;
            try
            {
                try { if (File.Exists(backupPath)) File.Delete(backupPath); } catch { }

                File.Move(currentExe, backupPath, overwrite: true);
                movedOldToBackup = true;

                Exception? lastMoveEx = null;
                for (int attempt = 0; attempt < 12; attempt++)
                {
                    try
                    {
                        File.Move(newFilePath, currentExe, overwrite: true);
                        return;
                    }
                    catch (IOException ioEx) when (attempt < 11)
                    {
                        lastMoveEx = ioEx;
                        Thread.Sleep(250);
                    }
                }

                throw lastMoveEx ?? new IOException("Не удалось переместить загруженный файл обновления.");
            }
            catch
            {
                if (movedOldToBackup && !File.Exists(currentExe) && File.Exists(backupPath))
                {
                    try { File.Move(backupPath, currentExe, overwrite: true); } catch { }
                }
                throw;
            }
        }

        internal static string BuildPowerShellUpdateEncodedCommand(
            int pidToWait,
            string sourcePath,
            string targetPath,
            string backupPath)
        {
            string b64Src = Convert.ToBase64String(Encoding.UTF8.GetBytes(sourcePath));
            string b64Dst = Convert.ToBase64String(Encoding.UTF8.GetBytes(targetPath));
            string b64Bak = Convert.ToBase64String(Encoding.UTF8.GetBytes(backupPath));

            string script = $@"
$pidToWait = {pidToWait}
$src = [System.Text.Encoding]::UTF8.GetString([System.Convert]::FromBase64String('{b64Src}'))
$dst = [System.Text.Encoding]::UTF8.GetString([System.Convert]::FromBase64String('{b64Dst}'))
$bak = [System.Text.Encoding]::UTF8.GetString([System.Convert]::FromBase64String('{b64Bak}'))
try {{ Wait-Process -Id $pidToWait -Timeout 10 -ErrorAction SilentlyContinue }} catch {{}}
$moved = $false
for ($i = 0; $i -lt 24; $i++) {{
    try {{
        if (Test-Path -LiteralPath $dst) {{ Move-Item -LiteralPath $dst -Destination $bak -Force -ErrorAction Stop }}
        Move-Item -LiteralPath $src -Destination $dst -Force -ErrorAction Stop
        $moved = $true
        break
    }} catch {{
        if ((Test-Path -LiteralPath $bak) -and (-not (Test-Path -LiteralPath $dst))) {{
            try {{ Move-Item -LiteralPath $bak -Destination $dst -Force -ErrorAction SilentlyContinue }} catch {{}}
        }}
        Start-Sleep -Milliseconds 500
    }}
}}
if (-not $moved -and -not (Test-Path -LiteralPath $dst) -and (Test-Path -LiteralPath $bak)) {{
    try {{ Move-Item -LiteralPath $bak -Destination $dst -Force -ErrorAction SilentlyContinue }} catch {{}}
}}
if (Test-Path -LiteralPath $dst) {{
    Start-Process -FilePath $dst -ArgumentList ""--wait-pid=$PID"" -WorkingDirectory (Split-Path -LiteralPath $dst)
}}
";
            return Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
        }

        private static void ApplyUpdateAndRestart(string newFilePath, string currentExe, Action? onBeforeExit)
        {
            string backupPath = currentExe + ".bak";
            int currentPid = Environment.ProcessId;

            try
            {
                TryReplaceExecutableInPlace(newFilePath, currentExe, backupPath);

                // Release single-instance mutex BEFORE launching updated instance so it never self-terminates.
                InvokeOnBeforeExit(onBeforeExit);

                Process.Start(new ProcessStartInfo
                {
                    FileName = currentExe,
                    Arguments = $"--wait-pid={currentPid}",
                    UseShellExecute = true,
                    WorkingDirectory = Path.GetDirectoryName(currentExe)
                });

                Environment.Exit(0);
            }
            catch (Exception ex)
            {
                // Fallback: out-of-process PowerShell retry (elevated if target directory denied write access).
                try
                {
                    bool needsElevation = ex is UnauthorizedAccessException;
                    string encodedCmd = BuildPowerShellUpdateEncodedCommand(currentPid, newFilePath, currentExe, backupPath);

                    var psi = new ProcessStartInfo
                    {
                        FileName = "powershell.exe",
                        Arguments = $"-NoProfile -NonInteractive -WindowStyle Hidden -EncodedCommand {encodedCmd}",
                        UseShellExecute = needsElevation,
                        CreateNoWindow = !needsElevation,
                        WindowStyle = ProcessWindowStyle.Hidden
                    };
                    if (needsElevation)
                    {
                        psi.Verb = "runas";
                    }

                    Process.Start(psi);
                    InvokeOnBeforeExit(onBeforeExit);
                    Environment.Exit(0);
                }
                catch (Exception fallbackEx)
                {
                    throw new IOException($"Не удалось применить обновление ({ex.Message}): {fallbackEx.Message}", ex);
                }
            }
        }
    }
}
