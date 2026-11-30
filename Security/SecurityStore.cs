using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Parameters;

namespace VibeDesk.Security
{
    public sealed class TrustedDevice
    {
        public string DeviceId { get; set; } = string.Empty;
        public string PublicKeyBase64 { get; set; } = string.Empty;
        public string Alias { get; set; } = string.Empty;
        public bool ViewOnly { get; set; }
        public DateTime AddedAtUtc { get; set; } = DateTime.UtcNow;
    }

    public sealed class SecurityConfigData
    {
        public bool PasswordEnabled { get; set; }
        public string PasswordHashBase64 { get; set; } = string.Empty;
        public string PasswordSaltBase64 { get; set; } = string.Empty;
        public int Argon2MemoryKb { get; set; } = 32768;
        public int Argon2Iterations { get; set; } = 3;
        public List<TrustedDevice> TrustedDevices { get; set; } = new();
        public string CustomSignalingHost { get; set; } = string.Empty;
        public int CustomSignalingPort { get; set; } = 8883;
        public bool CustomSignalingUseTls { get; set; } = true;
    }

    /// <summary>
    /// DPAPI-encrypted storage for unattended password (Argon2id), TOFU trusted keys, and signaling config.
    /// </summary>
    public sealed class SecurityStore
    {
        public const int MinPasswordLength = 10;
        public const int SaltSize = 16;
        public const int HashSize = 32;

        private readonly object _lock = new();
        private readonly string _filePath;
        private SecurityConfigData _data;

        public static string DefaultStorePath => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "VibeDesk", "security.dat");

        public SecurityStore(string? filePath = null, bool loadImmediately = true)
        {
            _filePath = string.IsNullOrWhiteSpace(filePath) ? DefaultStorePath : filePath;
            _data = new SecurityConfigData();
            if (loadImmediately)
            {
                Load();
            }
        }

        public bool PasswordEnabled
        {
            get { lock (_lock) return _data.PasswordEnabled && !string.IsNullOrEmpty(_data.PasswordHashBase64); }
        }

        public string CustomSignalingHost
        {
            get { lock (_lock) return _data.CustomSignalingHost; }
        }

        public int CustomSignalingPort
        {
            get { lock (_lock) return _data.CustomSignalingPort; }
        }

        public bool CustomSignalingUseTls
        {
            get { lock (_lock) return _data.CustomSignalingUseTls; }
        }

        public void SetCustomSignaling(string? host, int port = 8883, bool useTls = true)
        {
            lock (_lock)
            {
                _data.CustomSignalingHost = (host ?? string.Empty).Trim();
                _data.CustomSignalingPort = port > 0 && port <= 65535 ? port : 8883;
                _data.CustomSignalingUseTls = useTls;
                Save();
            }
        }

        public void SetPassword(string password, int memoryKb = 32768, int iterations = 3)
        {
            if (string.IsNullOrEmpty(password) || password.Length < MinPasswordLength)
                throw new ArgumentException($"Пароль должен содержать не менее {MinPasswordLength} символов.", nameof(password));

            byte[] salt = new byte[SaltSize];
            RandomNumberGenerator.Fill(salt);
            byte[] hash = HashPasswordArgon2id(password, salt, memoryKb, iterations);

            lock (_lock)
            {
                _data.PasswordEnabled = true;
                _data.PasswordSaltBase64 = Convert.ToBase64String(salt);
                _data.PasswordHashBase64 = Convert.ToBase64String(hash);
                _data.Argon2MemoryKb = memoryKb;
                _data.Argon2Iterations = iterations;
                Save();
            }
        }

        public void ClearPassword()
        {
            lock (_lock)
            {
                _data.PasswordEnabled = false;
                _data.PasswordSaltBase64 = string.Empty;
                _data.PasswordHashBase64 = string.Empty;
                Save();
            }
        }

        public bool VerifyPassword(string? password)
        {
            if (string.IsNullOrEmpty(password)) return false;

            byte[] salt;
            byte[] expectedHash;
            int memKb;
            int iters;

            lock (_lock)
            {
                if (!_data.PasswordEnabled ||
                    string.IsNullOrEmpty(_data.PasswordSaltBase64) ||
                    string.IsNullOrEmpty(_data.PasswordHashBase64))
                {
                    return false;
                }

                salt = Convert.FromBase64String(_data.PasswordSaltBase64);
                expectedHash = Convert.FromBase64String(_data.PasswordHashBase64);
                memKb = _data.Argon2MemoryKb > 0 ? _data.Argon2MemoryKb : 32768;
                iters = _data.Argon2Iterations > 0 ? _data.Argon2Iterations : 3;
            }

            byte[] actualHash = HashPasswordArgon2id(password, salt, memKb, iters);
            try
            {
                return CryptographicOperations.FixedTimeEquals(actualHash, expectedHash);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(actualHash);
            }
        }

        public static byte[] HashPasswordArgon2id(string password, byte[] salt, int memoryKb = 32768, int iterations = 3)
        {
            byte[] pwdBytes = Encoding.UTF8.GetBytes(password);
            try
            {
                var builder = new Argon2Parameters.Builder(Argon2Parameters.Argon2id)
                    .WithSalt(salt)
                    .WithParallelism(1)
                    .WithMemoryAsKB(memoryKb)
                    .WithIterations(iterations);

                var gen = new Argon2BytesGenerator();
                gen.Init(builder.Build());
                byte[] output = new byte[HashSize];
                gen.GenerateBytes(pwdBytes, output);
                return output;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(pwdBytes);
            }
        }

        public IReadOnlyList<TrustedDevice> GetTrustedDevices()
        {
            lock (_lock)
            {
                return _data.TrustedDevices
                    .Select(d => new TrustedDevice
                    {
                        DeviceId = d.DeviceId,
                        PublicKeyBase64 = d.PublicKeyBase64,
                        Alias = d.Alias,
                        ViewOnly = d.ViewOnly,
                        AddedAtUtc = d.AddedAtUtc
                    })
                    .ToList();
            }
        }

        public void AddOrUpdateTrustedDevice(ReadOnlySpan<byte> publicKey, string? alias = null, bool viewOnly = false)
        {
            if (publicKey.Length != DeviceIdentity.PublicKeySize)
                throw new ArgumentException("Invalid Ed25519 public key length.", nameof(publicKey));

            string pubB64 = Convert.ToBase64String(publicKey);
            string deviceId = DeviceIdentity.DeriveVibeId(publicKey);

            lock (_lock)
            {
                var existing = _data.TrustedDevices.FirstOrDefault(d => d.PublicKeyBase64 == pubB64);
                if (existing != null)
                {
                    existing.DeviceId = deviceId;
                    if (!string.IsNullOrWhiteSpace(alias)) existing.Alias = alias.Trim();
                    existing.ViewOnly = viewOnly;
                }
                else
                {
                    _data.TrustedDevices.Add(new TrustedDevice
                    {
                        DeviceId = deviceId,
                        PublicKeyBase64 = pubB64,
                        Alias = string.IsNullOrWhiteSpace(alias) ? DeviceIdentity.FormatVibeId(deviceId) : alias.Trim(),
                        ViewOnly = viewOnly,
                        AddedAtUtc = DateTime.UtcNow
                    });
                }
                Save();
            }
        }

        public bool RemoveTrustedDevice(string publicKeyBase64)
        {
            lock (_lock)
            {
                int removed = _data.TrustedDevices.RemoveAll(d => d.PublicKeyBase64 == publicKeyBase64);
                if (removed > 0)
                {
                    Save();
                    return true;
                }
                return false;
            }
        }

        public bool IsTrusted(ReadOnlySpan<byte> publicKey, out TrustedDevice? device)
        {
            device = null;
            if (publicKey.Length != DeviceIdentity.PublicKeySize) return false;
            string pubB64 = Convert.ToBase64String(publicKey);

            lock (_lock)
            {
                var found = _data.TrustedDevices.FirstOrDefault(d => d.PublicKeyBase64 == pubB64);
                if (found == null) return false;

                device = new TrustedDevice
                {
                    DeviceId = found.DeviceId,
                    PublicKeyBase64 = found.PublicKeyBase64,
                    Alias = found.Alias,
                    ViewOnly = found.ViewOnly,
                    AddedAtUtc = found.AddedAtUtc
                };
                return true;
            }
        }

        public bool IsTrustedBase64(string? publicKeyBase64)
        {
            if (string.IsNullOrWhiteSpace(publicKeyBase64)) return false;
            try
            {
                byte[] key = Convert.FromBase64String(publicKeyBase64);
                return IsTrusted(key, out _);
            }
            catch
            {
                return false;
            }
        }

        private void Load()
        {
            try
            {
                string? json = DpapiStorage.LoadProtectedText(_filePath);
                if (!string.IsNullOrWhiteSpace(json))
                {
                    var loaded = JsonSerializer.Deserialize<SecurityConfigData>(json);
                    if (loaded != null)
                    {
                        _data = loaded;
                        _data.TrustedDevices ??= new List<TrustedDevice>();
                    }
                }
            }
            catch
            {
                _data = new SecurityConfigData();
            }
        }

        private void Save()
        {
            try
            {
                string json = JsonSerializer.Serialize(_data, new JsonSerializerOptions { WriteIndented = true });
                DpapiStorage.SaveProtectedText(_filePath, json);
            }
            catch
            {
                // Ignore disk save errors in restricted/test environments
            }
        }
    }
}
