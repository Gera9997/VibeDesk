using System;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Org.BouncyCastle.Crypto.Agreement;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Security;
using VibeDesk.Network.Protocol;

namespace VibeDesk.Security
{
    public sealed class EphemeralKeyPair
    {
        public X25519PrivateKeyParameters PrivateKey { get; }
        public byte[] PublicKeyBytes { get; }

        private EphemeralKeyPair(X25519PrivateKeyParameters priv, byte[] pubBytes)
        {
            PrivateKey = priv;
            PublicKeyBytes = pubBytes;
        }

        public static EphemeralKeyPair Generate()
        {
            byte[] seed = new byte[32];
            RandomNumberGenerator.Fill(seed);
            try
            {
                var priv = new X25519PrivateKeyParameters(seed, 0);
                var pub = priv.GeneratePublicKey();
                return new EphemeralKeyPair(priv, pub.GetEncoded());
            }
            finally
            {
                CryptographicOperations.ZeroMemory(seed);
            }
        }

        public byte[] ComputeSharedSecret(ReadOnlySpan<byte> peerPublicKey)
        {
            if (peerPublicKey.Length != 32)
                throw new ArgumentException("X25519 peer public key must be 32 bytes.", nameof(peerPublicKey));

            var peerPub = new X25519PublicKeyParameters(peerPublicKey.ToArray(), 0);
            var agreement = new X25519Agreement();
            agreement.Init(PrivateKey);
            byte[] secret = new byte[agreement.AgreementSize];
            agreement.CalculateAgreement(peerPub, secret, 0);
            return secret;
        }
    }

    /// <summary>
    /// End-to-End Encrypted UDP session cipher (X25519 + HKDF-SHA256 + AES-256-GCM) with replay protection.
    /// </summary>
    public sealed class SessionCrypto : IDisposable
    {
        public const int KeySize = 32;
        public const int NonceSize = 12;
        public const int TagSize = 16;
        public const int EnvelopeHeaderSize = 10; // [1: PacketType.EncryptedEnvelope] [1: channelFlag] [8: counter]
        public const int TotalOverhead = EnvelopeHeaderSize + TagSize; // 26 bytes

        private static readonly string[] SasEmojis =
        {
            "🔑", "🛡️", "🚀", "🌟", "🔥", "⚡", "🎯", "💎",
            "🦊", "🐺", "🦅", "🦉", "🌊", "🌙", "🍀", "🎲"
        };

        private readonly bool _isHost;
        private readonly AesGcm _txAes;
        private readonly AesGcm _rxAes;
        private readonly byte[] _txPrefix; // 3 bytes
        private readonly byte[] _rxPrefix; // 3 bytes

        private long _txReliableCounter;
        private long _txUnreliableCounter;

        private readonly SlidingWindowReplayFilter _rxReliableFilter = new(strictMonotonic: true);
        private readonly SlidingWindowReplayFilter _rxUnreliableFilter = new(strictMonotonic: false);
        private readonly object _cryptoLock = new();
        private bool _disposed;

        public string SasDigits { get; }
        public string SasEmojisText { get; }
        public string SasDisplay => $"{SasDigits}  {SasEmojisText}";

        private SessionCrypto(bool isHost, byte[] hostToClientKey, byte[] clientToHostKey, byte[] sasSeed)
        {
            _isHost = isHost;
            byte[] txKey = isHost ? hostToClientKey : clientToHostKey;
            byte[] rxKey = isHost ? clientToHostKey : hostToClientKey;

            _txAes = new AesGcm(txKey, TagSize);
            _rxAes = new AesGcm(rxKey, TagSize);

            _txPrefix = isHost ? new byte[] { (byte)'V', (byte)'H', (byte)'D' } : new byte[] { (byte)'V', (byte)'C', (byte)'D' };
            _rxPrefix = isHost ? new byte[] { (byte)'V', (byte)'C', (byte)'D' } : new byte[] { (byte)'V', (byte)'H', (byte)'D' };

            uint code = BinaryPrimitives.ReadUInt32LittleEndian(sasSeed.AsSpan(0, 4)) % 10000;
            SasDigits = code.ToString("D4");
            SasEmojisText = $"{SasEmojis[sasSeed[4] & 0x0F]} {SasEmojis[sasSeed[5] & 0x0F]} {SasEmojis[sasSeed[6] & 0x0F]}";
        }

        public static byte[] BuildHandshakeTranscript(
            ReadOnlySpan<byte> clientEphemeralPub,
            ReadOnlySpan<byte> serverEphemeralPub,
            ReadOnlySpan<byte> clientNonce,
            ReadOnlySpan<byte> serverNonce)
        {
            byte[] domain = Encoding.UTF8.GetBytes("VibeDesk-Handshake-v1");
            byte[] transcript = new byte[domain.Length + 32 + 32 + 32 + 32];
            int off = 0;
            domain.CopyTo(transcript.AsSpan(off)); off += domain.Length;
            clientEphemeralPub.CopyTo(transcript.AsSpan(off)); off += 32;
            serverEphemeralPub.CopyTo(transcript.AsSpan(off)); off += 32;
            clientNonce.CopyTo(transcript.AsSpan(off)); off += 32;
            serverNonce.CopyTo(transcript.AsSpan(off));
            return transcript;
        }

        public static SessionCrypto CreateFromHandshake(
            bool isHost,
            ReadOnlySpan<byte> sharedSecret,
            ReadOnlySpan<byte> clientNonce,
            ReadOnlySpan<byte> serverNonce)
        {
            byte[] saltInput = new byte[clientNonce.Length + serverNonce.Length];
            clientNonce.CopyTo(saltInput.AsSpan(0, clientNonce.Length));
            serverNonce.CopyTo(saltInput.AsSpan(clientNonce.Length, serverNonce.Length));
            byte[] salt = SHA256.HashData(saltInput);

            byte[] info = Encoding.UTF8.GetBytes("VibeDesk-Session-v1");
            byte[] okm = HKDF.DeriveKey(HashAlgorithmName.SHA256, sharedSecret.ToArray(), 80, salt, info);

            try
            {
                byte[] h2c = okm.AsSpan(0, 32).ToArray();
                byte[] c2h = okm.AsSpan(32, 32).ToArray();
                byte[] sas = okm.AsSpan(64, 16).ToArray();
                return new SessionCrypto(isHost, h2c, c2h, sas);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(okm);
            }
        }

        public byte[] Encrypt(ReadOnlySpan<byte> plaintext, bool isReliable)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(SessionCrypto));

            byte channelFlag = isReliable ? (byte)1 : (byte)0;
            ulong counter = isReliable
                ? (ulong)System.Threading.Interlocked.Increment(ref _txReliableCounter)
                : (ulong)System.Threading.Interlocked.Increment(ref _txUnreliableCounter);

            byte[] packet = new byte[EnvelopeHeaderSize + plaintext.Length + TagSize];
            packet[0] = (byte)PacketType.EncryptedEnvelope;
            packet[1] = channelFlag;
            BinaryPrimitives.WriteUInt64LittleEndian(packet.AsSpan(2, 8), counter);

            Span<byte> nonce = stackalloc byte[NonceSize];
            _txPrefix.CopyTo(nonce);
            nonce[3] = channelFlag;
            BinaryPrimitives.WriteUInt64LittleEndian(nonce.Slice(4, 8), counter);

            ReadOnlySpan<byte> aad = packet.AsSpan(0, EnvelopeHeaderSize);
            Span<byte> ciphertext = packet.AsSpan(EnvelopeHeaderSize, plaintext.Length);
            Span<byte> tag = packet.AsSpan(EnvelopeHeaderSize + plaintext.Length, TagSize);

            lock (_cryptoLock)
            {
                if (_disposed) throw new ObjectDisposedException(nameof(SessionCrypto));
                _txAes.Encrypt(nonce, plaintext, ciphertext, tag, aad);
            }

            return packet;
        }

        public bool TryDecrypt(ReadOnlySpan<byte> envelopePacket, out byte[] plaintext)
        {
            plaintext = Array.Empty<byte>();
            if (_disposed) return false;
            if (envelopePacket.Length < TotalOverhead) return false;
            if (envelopePacket[0] != (byte)PacketType.EncryptedEnvelope) return false;

            byte channelFlag = envelopePacket[1];
            if (channelFlag > 1) return false;
            bool isReliable = channelFlag == 1;

            ulong counter = BinaryPrimitives.ReadUInt64LittleEndian(envelopePacket.Slice(2, 8));
            SlidingWindowReplayFilter filter = isReliable ? _rxReliableFilter : _rxUnreliableFilter;

            // Drop duplicates / old packets before paying AEAD decryption cost
            if (!filter.IsValidCandidate(counter))
                return false;

            int cipherLen = envelopePacket.Length - TotalOverhead;
            ReadOnlySpan<byte> aad = envelopePacket.Slice(0, EnvelopeHeaderSize);
            ReadOnlySpan<byte> ciphertext = envelopePacket.Slice(EnvelopeHeaderSize, cipherLen);
            ReadOnlySpan<byte> tag = envelopePacket.Slice(EnvelopeHeaderSize + cipherLen, TagSize);

            Span<byte> nonce = stackalloc byte[NonceSize];
            _rxPrefix.CopyTo(nonce);
            nonce[3] = channelFlag;
            BinaryPrimitives.WriteUInt64LittleEndian(nonce.Slice(4, 8), counter);

            byte[] decrypted = new byte[cipherLen];
            try
            {
                lock (_cryptoLock)
                {
                    if (_disposed) return false;
                    _rxAes.Decrypt(nonce, ciphertext, tag, decrypted, aad);
                }

                // Advance replay window only after GCM tag verifies
                if (!filter.TryAccept(counter))
                    return false;

                plaintext = decrypted;
                return true;
            }
            catch (CryptographicException)
            {
                return false;
            }
        }

        public void Dispose()
        {
            lock (_cryptoLock)
            {
                if (_disposed) return;
                _disposed = true;
                _txAes.Dispose();
                _rxAes.Dispose();
            }
        }
    }
}
