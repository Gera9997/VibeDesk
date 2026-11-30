using System;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using VibeDesk.Network;
using VibeDesk.Network.P2P;
using VibeDesk.Network.Protocol;
using VibeDesk.Security;
using VibeDesk.Update;

namespace VibeDesk.Tests
{
    [TestClass]
    public class SecurityTests
    {
        [TestMethod]
        public void TestDeviceIdentitySignVerifyAndBase32VibeId()
        {
            var id1 = DeviceIdentity.GenerateNew();
            var id2 = DeviceIdentity.GenerateNew();

            Assert.AreEqual(9, id1.VibeId.Length);
            Assert.IsTrue(DeviceIdentity.IsValidVibeId(id1.VibeId));
            Assert.IsTrue(DeviceIdentity.IsValidVibeId(id1.FormattedVibeId));
            Assert.AreEqual(11, id1.FormattedVibeId.Length); // XXX-XXX-XXX
            Assert.AreNotEqual(id1.VibeId, id2.VibeId);
            Assert.AreEqual(id1.VibeId, DeviceIdentity.DeriveVibeId(id1.PublicKeyBytes));

            byte[] msg = Encoding.UTF8.GetBytes("VibeDesk-Auth-Message");
            byte[] sig = id1.Sign(msg);
            Assert.AreEqual(DeviceIdentity.SignatureSize, sig.Length);
            Assert.IsTrue(DeviceIdentity.Verify(id1.PublicKeyBytes, msg, sig));

            // Tampered message & wrong public key must fail
            byte[] tampered = Encoding.UTF8.GetBytes("VibeDesk-Auth-MessagX");
            Assert.IsFalse(DeviceIdentity.Verify(id1.PublicKeyBytes, tampered, sig));
            Assert.IsFalse(DeviceIdentity.Verify(id2.PublicKeyBytes, msg, sig));
        }

        [TestMethod]
        public void TestDpapiStorageRoundtripAndPersistence()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "VibeDeskTests_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            try
            {
                string idPath = Path.Combine(tempDir, "identity.dat");
                var created = DeviceIdentity.LoadOrCreate(idPath);
                var reloaded = DeviceIdentity.LoadOrCreate(idPath);

                Assert.AreEqual(created.VibeId, reloaded.VibeId);
                Assert.AreEqual(created.PublicKeyBase64, reloaded.PublicKeyBase64);

                byte[] rawDisk = File.ReadAllBytes(idPath);
                CollectionAssert.AreNotEqual(created.GetPublicKeyCopy(), rawDisk);
            }
            finally
            {
                Directory.Delete(tempDir, true);
            }
        }

        [TestMethod]
        public void TestSecurityStoreArgon2PasswordAndTrustedDevices()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "VibeDeskStoreTests_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            try
            {
                string storePath = Path.Combine(tempDir, "security.dat");
                var store = new SecurityStore(storePath, loadImmediately: false);

                // Enforce >= 10 char password
                Assert.ThrowsException<ArgumentException>(() => store.SetPassword("short123", memoryKb: 1024, iterations: 1));

                store.SetPassword("StrongPass!2026", memoryKb: 1024, iterations: 1);
                Assert.IsTrue(store.PasswordEnabled);
                Assert.IsTrue(store.VerifyPassword("StrongPass!2026"));
                Assert.IsFalse(store.VerifyPassword("WrongPass!2026"));

                // Verify persistence via DPAPI reload
                var storeReloaded = new SecurityStore(storePath, loadImmediately: true);
                Assert.IsTrue(storeReloaded.PasswordEnabled);
                Assert.IsTrue(storeReloaded.VerifyPassword("StrongPass!2026"));

                var peerIdentity = DeviceIdentity.GenerateNew();
                storeReloaded.AddOrUpdateTrustedDevice(peerIdentity.PublicKeyBytes, "My Laptop", viewOnly: true);
                Assert.IsTrue(storeReloaded.IsTrusted(peerIdentity.PublicKeyBytes, out var trusted));
                Assert.IsNotNull(trusted);
                Assert.AreEqual(peerIdentity.VibeId, trusted.DeviceId);
                Assert.IsTrue(trusted.ViewOnly);

                Assert.IsTrue(storeReloaded.RemoveTrustedDevice(peerIdentity.PublicKeyBase64));
                Assert.IsFalse(storeReloaded.IsTrusted(peerIdentity.PublicKeyBytes, out _));

                storeReloaded.ClearPassword();
                Assert.IsFalse(storeReloaded.PasswordEnabled);
                Assert.IsFalse(storeReloaded.VerifyPassword("StrongPass!2026"));
            }
            finally
            {
                Directory.Delete(tempDir, true);
            }
        }

        [TestMethod]
        public void TestSecurityRateLimiterSignalingPunchAndLockout()
        {
            DateTime now = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
            var limiter = new SecurityRateLimiter(() => now);

            // Max 2 per client/min, max 5 global/min
            Assert.IsTrue(limiter.TryAllowSignalingRequest("clientA"));
            Assert.IsTrue(limiter.TryAllowSignalingRequest("clientA"));
            Assert.IsFalse(limiter.TryAllowSignalingRequest("clientA"), "3rd request in 1 min from same client must fail");

            Assert.IsTrue(limiter.TryAllowSignalingRequest("clientB"));
            Assert.IsTrue(limiter.TryAllowSignalingRequest("clientB"));
            Assert.IsTrue(limiter.TryAllowSignalingRequest("clientC")); // 5th global request
            Assert.IsFalse(limiter.TryAllowSignalingRequest("clientD"), "6th global request in 1 min must fail");

            now = now.AddSeconds(61);
            Assert.IsTrue(limiter.TryAllowSignalingRequest("clientA"), "Window reset after 61s");

            // Concurrent punch limit (max 2)
            Assert.IsTrue(limiter.TryAcquirePunchSlot());
            Assert.IsTrue(limiter.TryAcquirePunchSlot());
            Assert.IsFalse(limiter.TryAcquirePunchSlot());
            limiter.ReleasePunchSlot();
            Assert.IsTrue(limiter.TryAcquirePunchSlot());
            limiter.ReleasePunchSlot();
            limiter.ReleasePunchSlot();

            // Per-source lockout after 5 failures (delays 1s / 5s)
            for (int i = 1; i <= 3; i++)
            {
                var r = limiter.RecordPasswordAttempt("10.0.0.1", "key1", false);
                Assert.AreEqual(PasswordAttemptOutcome.InvalidPassword, r.Outcome);
                Assert.AreEqual(TimeSpan.FromSeconds(1), r.RequiredDelay);
            }
            var r4 = limiter.RecordPasswordAttempt("10.0.0.1", "key1", false);
            Assert.AreEqual(TimeSpan.FromSeconds(5), r4.RequiredDelay);
            var r5 = limiter.RecordPasswordAttempt("10.0.0.1", "key1", false);
            Assert.AreEqual(PasswordAttemptOutcome.LockedOut, r5.Outcome);

            // Even matching password is locked out for 15 minutes
            var lockedTry = limiter.RecordPasswordAttempt("10.0.0.1", "key1", true);
            Assert.AreEqual(PasswordAttemptOutcome.LockedOut, lockedTry.Outcome);

            now = now.AddMinutes(16);
            var unlockedTry = limiter.RecordPasswordAttempt("10.0.0.1", "key1", true);
            Assert.AreEqual(PasswordAttemptOutcome.Success, unlockedTry.Outcome);

            // Distributed brute-force across distinct sources (10 failures in 10 min -> 30 min global disable)
            for (int i = 0; i < 10; i++)
            {
                var res = limiter.RecordPasswordAttempt($"10.0.1.{i}", $"key_{i}", false);
                if (i == 9)
                {
                    Assert.AreEqual(PasswordAttemptOutcome.PasswordLoginTemporarilyDisabled, res.Outcome);
                    Assert.IsTrue(res.DistributedBruteforceTriggered);
                }
            }
            Assert.IsTrue(limiter.IsPasswordLoginTemporarilyDisabled);
            now = now.AddMinutes(31);
            Assert.IsFalse(limiter.IsPasswordLoginTemporarilyDisabled);
        }

        [TestMethod]
        public void TestSessionCryptoX25519AesGcmAndReplayProtection()
        {
            var hostEph = EphemeralKeyPair.Generate();
            var clientEph = EphemeralKeyPair.Generate();
            byte[] clientNonce = RandomNumberGenerator.GetBytes(32);
            byte[] serverNonce = RandomNumberGenerator.GetBytes(32);

            byte[] hostSecret = hostEph.ComputeSharedSecret(clientEph.PublicKeyBytes);
            byte[] clientSecret = clientEph.ComputeSharedSecret(hostEph.PublicKeyBytes);
            CollectionAssert.AreEqual(hostSecret, clientSecret);

            using var hostCrypto = SessionCrypto.CreateFromHandshake(true, hostSecret, clientNonce, serverNonce);
            using var clientCrypto = SessionCrypto.CreateFromHandshake(false, clientSecret, clientNonce, serverNonce);

            // SAS must match
            Assert.AreEqual(hostCrypto.SasDigits, clientCrypto.SasDigits);
            Assert.AreEqual(hostCrypto.SasEmojisText, clientCrypto.SasEmojisText);

            // Reliable encryption & strict monotonic replay rejection
            byte[] msg1 = Encoding.UTF8.GetBytes("ReliableSecretPayload");
            byte[] env1 = hostCrypto.Encrypt(msg1, isReliable: true);
            Assert.AreEqual((byte)PacketType.EncryptedEnvelope, env1[0]);
            Assert.IsTrue(clientCrypto.TryDecrypt(env1, out byte[] dec1));
            CollectionAssert.AreEqual(msg1, dec1);

            // Replay exact packet must fail
            Assert.IsFalse(clientCrypto.TryDecrypt(env1, out _), "Replayed reliable packet must be rejected");

            // Tampered ciphertext must fail authentication and not advance replay window
            byte[] env2 = hostCrypto.Encrypt(msg1, isReliable: true);
            byte[] tampered = (byte[])env2.Clone();
            tampered[tampered.Length - 1] ^= 0xFF;
            Assert.IsFalse(clientCrypto.TryDecrypt(tampered, out _), "Tampered AEAD packet must be rejected");
            Assert.IsTrue(clientCrypto.TryDecrypt(env2, out byte[] dec2), "Valid packet after forged attempt must succeed");
            CollectionAssert.AreEqual(msg1, dec2);

            // Unreliable out-of-order within 128 window vs duplicate vs outside window
            var uPackets = new byte[140][];
            for (int i = 0; i < 140; i++)
            {
                uPackets[i] = hostCrypto.Encrypt(BitConverter.GetBytes(i), isReliable: false);
            }
            // Receive newest packet first (counter 140)
            Assert.IsTrue(clientCrypto.TryDecrypt(uPackets[139], out _));
            // Out-of-order within window (counter 130, diff=10) succeeds once, then replay rejected
            Assert.IsTrue(clientCrypto.TryDecrypt(uPackets[129], out _));
            Assert.IsFalse(clientCrypto.TryDecrypt(uPackets[129], out _));
            // Outside 128 window (counter 1, diff=139) rejected
            Assert.IsFalse(clientCrypto.TryDecrypt(uPackets[0], out _));

            // Check MTU safety: 960 payload + 14 VideoHeader + 26 EncryptedEnvelope = 1000 <= 1200
            Assert.AreEqual(960, PacketBuilder.MaxChunkPayloadSize);
            Assert.IsTrue(PacketBuilder.MaxChunkPayloadSize + ProtocolConstants.VideoHeaderSize + SessionCrypto.TotalOverhead <= 1050);
        }

        [TestMethod]
        public void TestStunTransactionIdSpoofProtection()
        {
            byte[] req = StunResolver.CreateBindingRequest();
            byte[] resp = new byte[32];
            resp[0] = 0x01; resp[1] = 0x01;
            resp[4] = 0x21; resp[5] = 0x12; resp[6] = 0xA4; resp[7] = 0x42;
            Buffer.BlockCopy(req, 8, resp, 8, 12);
            resp[20] = 0x00; resp[21] = 0x20;
            resp[22] = 0x00; resp[23] = 0x08;
            resp[24] = 0x00; resp[25] = 0x01;
            ushort portXor = 15890 ^ 0x2112;
            resp[26] = (byte)(portXor >> 8); resp[27] = (byte)(portXor & 0xFF);
            resp[28] = (byte)(8 ^ 0x21); resp[29] = (byte)(8 ^ 0x12); resp[30] = (byte)(8 ^ 0xA4); resp[31] = (byte)(8 ^ 0x42);

            Assert.IsNotNull(StunResolver.ParseResponse(resp, req.AsSpan(8, 12)));

            // Spoofed/mismatched TransactionId must return null
            resp[10] ^= 0xFF;
            Assert.IsNull(StunResolver.ParseResponse(resp, req.AsSpan(8, 12)));
        }

        [TestMethod]
        public void TestLanDiscoverySignedResponseVerification()
        {
            var hostId = DeviceIdentity.GenerateNew();
            string nonce = Convert.ToBase64String(RandomNumberGenerator.GetBytes(16));
            string response = LanDiscovery.CreateSignedResponse(hostId, 15890, nonce);

            Assert.IsTrue(LanDiscovery.TryVerifyResponse(response, hostId.VibeId, nonce, out int port, out byte[]? pubKey));
            Assert.AreEqual(15890, port);
            Assert.IsNotNull(pubKey);
            CollectionAssert.AreEqual(hostId.GetPublicKeyCopy(), pubKey);

            // Wrong nonce, wrong target ID, or tampered port must fail
            Assert.IsFalse(LanDiscovery.TryVerifyResponse(response, hostId.VibeId, "wrong_nonce", out _, out _));
            Assert.IsFalse(LanDiscovery.TryVerifyResponse(response, "222333444", nonce, out _, out _));
            Assert.IsFalse(LanDiscovery.TryVerifyResponse(response.Replace(":15890:", ":15999:"), hostId.VibeId, nonce, out _, out _));
        }

        [TestMethod]
        public void TestP2PSignalingEndpointSignatureVerification()
        {
            var hostIdentity = DeviceIdentity.GenerateNew();
            var info = new PeerEndpointInfo
            {
                DeviceId = hostIdentity.VibeId,
                LocalIp = "192.168.1.50",
                LocalPort = 15890,
                PublicIp = "203.0.113.5",
                PublicPort = 15890,
                RequestId = Guid.NewGuid().ToString("N")
            };

            P2PSignaling.SignEndpointInfo(info, hostIdentity);
            Assert.IsTrue(P2PSignaling.VerifyEndpointInfo(info, hostIdentity.VibeId));

            // Impersonating another ID fails
            Assert.IsFalse(P2PSignaling.VerifyEndpointInfo(info, "999999999"));

            // Spoofing IP without valid signature fails
            info.PublicIp = "198.51.100.99";
            Assert.IsFalse(P2PSignaling.VerifyEndpointInfo(info, hostIdentity.VibeId));

            // Replay of stale timestamp (>120s) fails
            P2PSignaling.SignEndpointInfo(info, hostIdentity);
            info.TimestampUnix -= 300;
            Assert.IsFalse(P2PSignaling.VerifyEndpointInfo(info, hostIdentity.VibeId));
        }

        [TestMethod]
        public void TestUpdateVerifierSha256AndEd25519Manifest()
        {
            var releaseSigner = DeviceIdentity.GenerateNew();
            string tempFile = Path.Combine(Path.GetTempPath(), "VibeDeskUpdateTest_" + Guid.NewGuid().ToString("N") + ".exe");
            File.WriteAllBytes(tempFile, Encoding.UTF8.GetBytes("FakeVibeDeskBinaryPayload_v1.7.3"));
            try
            {
                string sha = UpdateVerifier.ComputeSha256Hex(tempFile);
                string manifestText = $"{sha}  VibeDesk.exe\n";
                byte[] manifestBytes = Encoding.UTF8.GetBytes(manifestText);
                byte[] manifestSig = releaseSigner.Sign(manifestBytes);

                Assert.IsTrue(UpdateVerifier.VerifyManifestChecksum(manifestText, "VibeDesk.exe", sha));
                Assert.IsFalse(UpdateVerifier.VerifyManifestChecksum(manifestText, "VibeDesk.exe", "0000" + sha[4..]));
                Assert.IsTrue(UpdateVerifier.VerifyReleaseSignature(manifestBytes, manifestSig, releaseSigner.PublicKeyBytes));

                // Wrong signer key fails
                var attacker = DeviceIdentity.GenerateNew();
                Assert.IsFalse(UpdateVerifier.VerifyReleaseSignature(manifestBytes, manifestSig, attacker.PublicKeyBytes));
            }
            finally
            {
                File.Delete(tempFile);
            }
        }

        [TestMethod]
        public async Task TestHostMitmRejectionAndPasswordAuthAndHijackProtection()
        {
            var hostIdentity = DeviceIdentity.GenerateNew();
            var clientIdentity = DeviceIdentity.GenerateNew();
            string tempDir = Path.Combine(Path.GetTempPath(), "VibeDeskE2E_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);

            try
            {
                var store = new SecurityStore(Path.Combine(tempDir, "security.dat"), loadImmediately: false);
                store.SetPassword("SuperSecret!2026", memoryKb: 1024, iterations: 1);
                var rateLimiter = new SecurityRateLimiter();

                int port = 15892;
                using var host = new VibeHost(port, hostIdentity, store, rateLimiter);
                bool approvedCalled = false;
                host.AuthorizationHandler = req =>
                {
                    approvedCalled = true;
                    return Task.FromResult(new HostAuthDecision { Approved = true, ViewOnly = true });
                };
                Assert.IsTrue(host.Start(targetFps: 15, jpegQuality: 50, scale: 0.5f));

                // 1. MitM check: client expects a different host VibeId -> must abort before auth
                using (var wrongClient = new VibeClient(clientIdentity))
                {
                    string? mitmWarning = null;
                    wrongClient.OnMitmWarning += w => mitmWarning = w;
                    wrongClient.ExpectedHostVibeId = "222222222";
                    wrongClient.Connect("127.0.0.1", port);
                    bool hs = await wrongClient.WaitForHandshakeAsync(3000);
                    Assert.IsFalse(hs, "Handshake must abort on Vibe ID mismatch");
                    Assert.IsNotNull(mitmWarning);
                }

                // 2. Password auth + active session hijack protection
                using var authClient = new VibeClient(clientIdentity);
                authClient.ExpectedHostVibeId = hostIdentity.VibeId;
                authClient.Connect("127.0.0.1", port);
                Assert.IsTrue(await authClient.WaitForHandshakeAsync(4000));

                // Wrong password rejected
                var wrongPwdRes = await authClient.AuthenticateAsync(AuthMode.Password, "WrongPassword123", 5000);
                Assert.AreEqual(AuthStatus.InvalidPassword, wrongPwdRes.Status);

                // Correct password approved
                var goodPwdRes = await authClient.AuthenticateAsync(AuthMode.Password, "SuperSecret!2026", 5000);
                Assert.AreEqual(AuthStatus.Approved, goodPwdRes.Status);
                Assert.IsFalse(approvedCalled, "Password auth should bypass interactive modal");
                Assert.IsTrue(host.HasClient);

                // 3. Second attacker client from same IP (127.0.0.1) MUST NOT hijack active session!
                var attackerIdentity = DeviceIdentity.GenerateNew();
                using var attackerClient = new VibeClient(attackerIdentity);
                attackerClient.ExpectedHostVibeId = hostIdentity.VibeId;
                attackerClient.Connect("127.0.0.1", port);
                await Task.Delay(500);
                Assert.IsTrue(authClient.IsConnected, "Legitimate active session must remain connected and un-hijacked");
                Assert.IsFalse(attackerClient.IsConnected, "Attacker connection must be rejected while session active");
            }
            finally
            {
                Directory.Delete(tempDir, true);
            }
        }

        [TestMethod]
        public async Task TestTrustedDeviceFastAuthViewOnlyAndInteractiveRejection()
        {
            var hostIdentity = DeviceIdentity.GenerateNew();
            var trustedClientIdentity = DeviceIdentity.GenerateNew();
            var strangerIdentity = DeviceIdentity.GenerateNew();
            string tempDir = Path.Combine(Path.GetTempPath(), "VibeDeskTrustE2E_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);

            try
            {
                var store = new SecurityStore(Path.Combine(tempDir, "security.dat"), loadImmediately: false);
                store.AddOrUpdateTrustedDevice(trustedClientIdentity.PublicKeyBytes, "TrustedPC", viewOnly: true);

                int port = 15893;
                using var host = new VibeHost(port, hostIdentity, store, new SecurityRateLimiter());
                host.AuthorizationHandler = _ => Task.FromResult(new HostAuthDecision { Approved = false });
                Assert.IsTrue(host.Start(targetFps: 15, jpegQuality: 50, scale: 0.5f));

                // 1. Trusted client auto-approves without interactive handler and gets ViewOnly = true
                using (var trustedClient = new VibeClient(trustedClientIdentity))
                {
                    trustedClient.ExpectedHostVibeId = hostIdentity.VibeId;
                    trustedClient.Connect("127.0.0.1", port);
                    Assert.IsTrue(await trustedClient.WaitForHandshakeAsync(4000));

                    var res = await trustedClient.AuthenticateAsync(AuthMode.TrustedKey, null, 4000);
                    Assert.AreEqual(AuthStatus.Approved, res.Status);
                    Assert.IsTrue(res.ViewOnly, "Trusted device configured as ViewOnly must receive ViewOnly=true");
                    Assert.IsTrue(trustedClient.IsViewOnly);

                    // Outbound input is suppressed client-side in ViewOnly mode (must not throw)
                    trustedClient.SendMouseMove(0.5, 0.5);
                    trustedClient.SendKey(0x41, true);
                }

                await Task.Delay(300);

                // 2. Stranger interactive request gets rejected by AuthorizationHandler
                using (var stranger = new VibeClient(strangerIdentity))
                {
                    stranger.ExpectedHostVibeId = hostIdentity.VibeId;
                    stranger.Connect("127.0.0.1", port);
                    Assert.IsTrue(await stranger.WaitForHandshakeAsync(4000));

                    var res = await stranger.AuthenticateAsync(AuthMode.Interactive, null, 4000);
                    Assert.AreEqual(AuthStatus.Rejected, res.Status);
                }
            }
            finally
            {
                Directory.Delete(tempDir, true);
            }
        }

        [TestMethod]
        public void TestAppPathsAtomicWriteBackupAndAppSettingsRoundtrip()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "VibeDeskPaths_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            try
            {
                string file = Path.Combine(tempDir, "recent.json");
                VibeDesk.Infrastructure.AppPaths.WriteAllTextAtomic(file, "{\"v\":1}");
                Assert.AreEqual("{\"v\":1}", VibeDesk.Infrastructure.AppPaths.ReadAllTextWithBackup(file));

                // Second write creates .bak of v1
                VibeDesk.Infrastructure.AppPaths.WriteAllTextAtomic(file, "{\"v\":2}");
                Assert.IsTrue(File.Exists(file + ".bak"));
                Assert.AreEqual("{\"v\":2}", VibeDesk.Infrastructure.AppPaths.ReadAllTextWithBackup(file));

                // Simulate primary corruption/truncation -> backup recovers v1
                File.WriteAllText(file, "");
                Assert.AreEqual("{\"v\":1}", VibeDesk.Infrastructure.AppPaths.ReadAllTextWithBackup(file));

                string settingsPath = Path.Combine(tempDir, "settings.json");
                var settings = new VibeDesk.Infrastructure.AppSettings(settingsPath);
                settings.Data.MinimizeToTrayOnClose = false;
                settings.Data.StreamFps = 60;
                settings.Data.StreamScale = 0.5f;
                settings.Save();

                var reloaded = new VibeDesk.Infrastructure.AppSettings(settingsPath);
                Assert.IsFalse(reloaded.Data.MinimizeToTrayOnClose);
                Assert.AreEqual(60, reloaded.Data.StreamFps);
                Assert.AreEqual(0.5f, reloaded.Data.StreamScale, 0.001f);

                // Verify RecentConnection serializes cleanly without touching WPF UI properties (ThumbnailSource / StatusBrush)
                var recent = new System.Collections.Generic.List<VibeDesk.RecentConnection>
                {
                    new VibeDesk.RecentConnection
                    {
                        DeviceId = "LHPK9C7XM",
                        Alias = "Домашний ПК",
                        LastConnected = new DateTime(2026, 11, 30, 22, 20, 0),
                        IsOnline = true
                    }
                };
                string recentJson = System.Text.Json.JsonSerializer.Serialize(recent);
                var parsedRecent = System.Text.Json.JsonSerializer.Deserialize<System.Collections.Generic.List<VibeDesk.RecentConnection>>(recentJson);
                Assert.IsNotNull(parsedRecent);
                Assert.AreEqual(1, parsedRecent.Count);
                Assert.AreEqual("LHPK9C7XM", parsedRecent[0].DeviceId);
                Assert.AreEqual("Домашний ПК", parsedRecent[0].Alias);
            }
            finally
            {
                Directory.Delete(tempDir, true);
            }
        }
    }
}
