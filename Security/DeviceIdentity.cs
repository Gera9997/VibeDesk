using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;

namespace VibeDesk.Security
{
    /// <summary>
    /// Persistent Ed25519 device identity and cryptographic Vibe ID derivation.
    /// Vibe ID is derived from SHA-256(PublicKey) as 9 unambiguous Base32 characters (XXX-XXX-XXX).
    /// </summary>
    public sealed class DeviceIdentity
    {
        // 32 unambiguous characters (digits 2-9 + uppercase letters excluding I, O)
        private const string Base32Alphabet = "23456789ABCDEFGHJKLMNPQRSTUVWXYZ";
        public const int VibeIdLength = 9;
        public const int PublicKeySize = 32;
        public const int PrivateSeedSize = 32;
        public const int SignatureSize = 64;

        private readonly Ed25519PrivateKeyParameters _privateKey;
        private readonly Ed25519PublicKeyParameters _publicKey;
        private readonly byte[] _publicKeyBytes;

        public string VibeId { get; }
        public string FormattedVibeId => FormatVibeId(VibeId);
        public string PublicKeyBase64 => Convert.ToBase64String(_publicKeyBytes);
        public string Fingerprint => ComputeFingerprint(_publicKeyBytes);

        public ReadOnlySpan<byte> PublicKeyBytes => _publicKeyBytes;
        public byte[] GetPublicKeyCopy() => (byte[])_publicKeyBytes.Clone();

        public DeviceIdentity(byte[] privateSeed)
        {
            if (privateSeed == null || privateSeed.Length != PrivateSeedSize)
                throw new ArgumentException($"Ed25519 private seed must be {PrivateSeedSize} bytes.", nameof(privateSeed));

            _privateKey = new Ed25519PrivateKeyParameters(privateSeed, 0);
            _publicKey = _privateKey.GeneratePublicKey();
            _publicKeyBytes = _publicKey.GetEncoded();
            VibeId = DeriveVibeId(_publicKeyBytes);
        }

        public static DeviceIdentity GenerateNew()
        {
            byte[] seed = new byte[PrivateSeedSize];
            RandomNumberGenerator.Fill(seed);
            try
            {
                return new DeviceIdentity(seed);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(seed);
            }
        }

        public static string DefaultIdentityPath => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "VibeDesk", "identity.dat");

        public static DeviceIdentity LoadOrCreate(string? filePath = null)
        {
            string path = string.IsNullOrWhiteSpace(filePath) ? DefaultIdentityPath : filePath;
            try
            {
                byte[]? seed = DpapiStorage.LoadProtectedBytes(path);
                if (seed != null && seed.Length == PrivateSeedSize)
                {
                    try
                    {
                        return new DeviceIdentity(seed);
                    }
                    finally
                    {
                        CryptographicOperations.ZeroMemory(seed);
                    }
                }
            }
            catch
            {
                // Regenerate identity if DPAPI blob is corrupted or unreadable
            }

            byte[] newSeed = new byte[PrivateSeedSize];
            RandomNumberGenerator.Fill(newSeed);
            try
            {
                DpapiStorage.SaveProtectedBytes(path, newSeed);
                return new DeviceIdentity(newSeed);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(newSeed);
            }
        }

        public byte[] Sign(ReadOnlySpan<byte> message)
        {
            var signer = new Ed25519Signer();
            signer.Init(true, _privateKey);
            byte[] msg = message.ToArray();
            signer.BlockUpdate(msg, 0, msg.Length);
            return signer.GenerateSignature();
        }

        public static bool Verify(ReadOnlySpan<byte> publicKey, ReadOnlySpan<byte> message, ReadOnlySpan<byte> signature)
        {
            if (publicKey.Length != PublicKeySize || signature.Length != SignatureSize)
                return false;

            try
            {
                var pub = new Ed25519PublicKeyParameters(publicKey.ToArray(), 0);
                var verifier = new Ed25519Signer();
                verifier.Init(false, pub);
                byte[] msg = message.ToArray();
                verifier.BlockUpdate(msg, 0, msg.Length);
                return verifier.VerifySignature(signature.ToArray());
            }
            catch
            {
                return false;
            }
        }

        public static string DeriveVibeId(ReadOnlySpan<byte> publicKey)
        {
            if (publicKey.Length != PublicKeySize)
                throw new ArgumentException($"Public key must be {PublicKeySize} bytes.", nameof(publicKey));

            Span<byte> hash = stackalloc byte[32];
            SHA256.HashData(publicKey, hash);

            // Extract 9 x 5-bit symbols (45 bits -> >3.5e13 combinations)
            Span<char> chars = stackalloc char[VibeIdLength];
            int bitBuffer = 0;
            int bitsInBuffer = 0;
            int hashIdx = 0;

            for (int i = 0; i < VibeIdLength; i++)
            {
                while (bitsInBuffer < 5)
                {
                    bitBuffer = (bitBuffer << 8) | hash[hashIdx++];
                    bitsInBuffer += 8;
                }
                int shift = bitsInBuffer - 5;
                int index = (bitBuffer >> shift) & 0x1F;
                bitsInBuffer -= 5;
                chars[i] = Base32Alphabet[index];
            }

            return new string(chars);
        }

        public static string NormalizeVibeId(string? id)
        {
            if (string.IsNullOrWhiteSpace(id)) return string.Empty;
            var sb = new StringBuilder(id.Length);
            foreach (char c in id)
            {
                if (c == ' ' || c == '-' || c == '_') continue;
                sb.Append(char.ToUpperInvariant(c));
            }
            return sb.ToString();
        }

        public static string FormatVibeId(string? id)
        {
            string norm = NormalizeVibeId(id);
            if (norm.Length == 9)
                return $"{norm.Substring(0, 3)}-{norm.Substring(3, 3)}-{norm.Substring(6, 3)}";
            if (norm.Length == 6)
                return $"{norm.Substring(0, 3)} {norm.Substring(3, 3)}";
            return norm;
        }

        public static bool IsValidVibeId(string? id)
        {
            string norm = NormalizeVibeId(id);
            if (norm.Length == 9)
            {
                foreach (char c in norm)
                {
                    if (!Base32Alphabet.Contains(c)) return false;
                }
                return true;
            }
            return false;
        }

        public static string ComputeFingerprint(ReadOnlySpan<byte> publicKey)
        {
            if (publicKey.IsEmpty) return string.Empty;
            Span<byte> hash = stackalloc byte[32];
            SHA256.HashData(publicKey, hash);
            return $"{hash[0]:X2}:{hash[1]:X2}:{hash[2]:X2}:{hash[3]:X2}:{hash[4]:X2}:{hash[5]:X2}";
        }
    }
}
