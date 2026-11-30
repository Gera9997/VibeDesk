using System;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using VibeDesk.Network;
using VibeDesk.Network.P2P;
using VibeDesk.Network.Protocol;

namespace VibeDesk.Tests
{
    [TestClass]
    public class SignalingAndConnectionTests
    {
        [TestMethod]
        public async Task TestP2PSignalingResilientExchange()
        {
            using var hostSignaling = new P2PSignaling();
            using var clientSignaling = new P2PSignaling();

            string testHostId = "T1" + Guid.NewGuid().ToString("N")[..7].ToUpperInvariant();
            var hostInfoExpected = new PeerEndpointInfo
            {
                DeviceId = testHostId,
                LocalIp = "192.168.0.15",
                LocalPort = 15890,
                PublicIp = "1.2.3.4",
                PublicPort = 15890
            };

            await hostSignaling.RegisterHostAsync(testHostId, clientReq =>
            {
                return Task.FromResult<PeerEndpointInfo?>(hostInfoExpected);
            });

            var clientInfo = new PeerEndpointInfo
            {
                DeviceId = "111222",
                LocalIp = "192.168.0.13",
                LocalPort = 15890,
                PublicIp = "5.6.7.8",
                PublicPort = 15890
            };

            var receivedHostInfo = await clientSignaling.RequestHostEndpointsAsync(testHostId, clientInfo, timeoutMs: 12000);

            Assert.IsNotNull(receivedHostInfo, "Signaling should return host endpoints");
            Assert.AreEqual(testHostId, receivedHostInfo.DeviceId);
            Assert.AreEqual("192.168.0.15", receivedHostInfo.LocalIp);
        }

        [TestMethod]
        public async Task TestP2PSignalingConcurrentAndSequentialRequests()
        {
            using var hostSignaling = new P2PSignaling();
            using var clientSignaling = new P2PSignaling();

            string testHostId = "T2" + Guid.NewGuid().ToString("N")[..7].ToUpperInvariant();
            var hostInfoExpected = new PeerEndpointInfo
            {
                DeviceId = testHostId,
                LocalIp = "192.168.1.100",
                LocalPort = 15890,
                PublicIp = "9.8.7.6",
                PublicPort = 15890
            };

            await hostSignaling.RegisterHostAsync(testHostId, clientReq =>
            {
                var resp = new PeerEndpointInfo
                {
                    DeviceId = hostInfoExpected.DeviceId,
                    RequestId = clientReq.RequestId,
                    LocalIp = hostInfoExpected.LocalIp,
                    LocalPort = hostInfoExpected.LocalPort,
                    PublicIp = hostInfoExpected.PublicIp,
                    PublicPort = hostInfoExpected.PublicPort
                };
                return Task.FromResult<PeerEndpointInfo?>(resp);
            });

            // 1. First probe request (like CheckRecentAvailabilityAsync)
            var probeInfo = new PeerEndpointInfo
            {
                DeviceId = "333444",
                LocalIp = "192.168.1.200",
                LocalPort = 15891,
                IsProbe = true
            };

            // 2. Immediate second request (like user clicking connect 100ms later)
            var connectInfo = new PeerEndpointInfo
            {
                DeviceId = "333444",
                LocalIp = "192.168.1.200",
                LocalPort = 15891,
                IsProbe = false
            };

            var probeTask = clientSignaling.RequestHostEndpointsAsync(testHostId, probeInfo, timeoutMs: 12000);
            var connectTask = clientSignaling.RequestHostEndpointsAsync(testHostId, connectInfo, timeoutMs: 12000);

            var results = await Task.WhenAll(probeTask, connectTask);

            Assert.IsNotNull(results[0], "Probe request must receive host endpoints");
            Assert.IsNotNull(results[1], "Connect request must receive host endpoints concurrently");
            Assert.AreEqual(testHostId, results[0]!.DeviceId);
            Assert.AreEqual(testHostId, results[1]!.DeviceId);
            Assert.AreEqual(probeInfo.RequestId, results[0]!.RequestId);
            Assert.AreEqual(connectInfo.RequestId, results[1]!.RequestId);
        }

        [TestMethod]
        public async Task TestP2PSignalingSignedExchangeAndDeduplication()
        {
            var hostIdentity = VibeDesk.Security.DeviceIdentity.GenerateNew();
            var clientIdentity = VibeDesk.Security.DeviceIdentity.GenerateNew();
            using var hostSignaling = new P2PSignaling(hostIdentity);
            using var clientSignaling = new P2PSignaling(clientIdentity);

            int callbackCount = 0;
            await hostSignaling.RegisterHostAsync(hostIdentity.VibeId, clientReq =>
            {
                System.Threading.Interlocked.Increment(ref callbackCount);
                return Task.FromResult<PeerEndpointInfo?>(new PeerEndpointInfo
                {
                    DeviceId = hostIdentity.VibeId,
                    LocalIp = "192.168.0.20",
                    LocalPort = 15890,
                    PublicIp = "203.0.113.10",
                    PublicPort = 15890
                });
            });

            var clientInfo = new PeerEndpointInfo
            {
                DeviceId = clientIdentity.VibeId,
                LocalIp = "192.168.0.11",
                LocalPort = 15891
            };

            var received = await clientSignaling.RequestHostEndpointsAsync(hostIdentity.VibeId, clientInfo, timeoutMs: 10000);
            Assert.IsNotNull(received, "Signed signaling across multi-broker slots must return host endpoints");
            Assert.AreEqual(hostIdentity.VibeId, received.DeviceId);
            Assert.IsTrue(P2PSignaling.VerifyEndpointInfo(received, hostIdentity.VibeId));

            // Allow any duplicate broker delivery to settle and verify callback ran only once for this RequestId
            await Task.Delay(500);
            Assert.AreEqual(1, callbackCount, "Host callback should be deduplicated per RequestId across brokers");
        }

        [TestMethod]
        public async Task TestP2PSignalingUnreachableBrokerReturnsNullWithoutThrowing()
        {
            var clientIdentity = VibeDesk.Security.DeviceIdentity.GenerateNew();
            using var signaling = new P2PSignaling(clientIdentity);
            signaling.ConfigureCustomBroker("127.0.0.1", 19999, useTls: false);

            var info = new PeerEndpointInfo
            {
                DeviceId = clientIdentity.VibeId,
                LocalIp = "127.0.0.1",
                LocalPort = 15891
            };

            var res = await signaling.RequestHostEndpointsAsync("222333444", info, timeoutMs: 2500);
            Assert.IsNull(res);
        }

        [TestMethod]
        public void TestStunPacketCreationAndParsing()
        {
            byte[] req = StunResolver.CreateBindingRequest();
            Assert.AreEqual(20, req.Length);
            Assert.AreEqual(0x01, req[1]);

            // Fake STUN XOR-MAPPED-ADDRESS response for 1.2.3.4:12345 with matching 12-byte TransactionId
            byte[] resp = new byte[32];
            resp[0] = 0x01; resp[1] = 0x01; // Binding Response
            resp[4] = 0x21; resp[5] = 0x12; resp[6] = 0xA4; resp[7] = 0x42; // Magic cookie
            Buffer.BlockCopy(req, 8, resp, 8, 12); // Matching TransactionId
            resp[20] = 0x00; resp[21] = 0x20; // XOR-MAPPED-ADDRESS
            resp[22] = 0x00; resp[23] = 0x08; // Length 8
            resp[24] = 0x00; resp[25] = 0x01; // IPv4
            ushort portXor = 12345 ^ 0x2112;
            resp[26] = (byte)(portXor >> 8); resp[27] = (byte)(portXor & 0xFF);
            resp[28] = (byte)(1 ^ 0x21); resp[29] = (byte)(2 ^ 0x12); resp[30] = (byte)(3 ^ 0xA4); resp[31] = (byte)(4 ^ 0x42);

            var ep = StunResolver.ParseResponse(resp, req.AsSpan(8, 12));
            Assert.IsNotNull(ep);
            Assert.AreEqual("1.2.3.4", ep.Address.ToString());
            Assert.AreEqual(12345, ep.Port);
        }

        [TestMethod]
        public async Task TestStunBeforeHostStart()
        {
            int testPort = 15894;
            // Test that ProbeAsync correctly binds/cleans up UDP socket without throwing
            var (ep, isSym, msg) = await StunResolver.ProbeAsync(testPort);
            if (ep != null)
            {
                Assert.IsTrue(ep.Port > 0, "STUN resolved port must be valid if reachable");
            }

            // Verify that VibeHost can immediately bind and start on the exact same port
            using var host = new VibeHost(testPort);
            bool started = host.Start();
            Assert.IsTrue(started, "Host must start successfully after STUN probe");
        }

        [TestMethod]
        public async Task TestVibeHostAndClientDirectConnection()
        {
            int testPort = 15898;
            using var host = new VibeHost(testPort);
            host.DeviceId = "777888";
            host.AuthorizationHandler = _ => Task.FromResult(new HostAuthDecision { Approved = true });
            bool hostStarted = host.Start(targetFps: 30, jpegQuality: 50, scale: 0.5f);
            Assert.IsTrue(hostStarted, "Host should start on port " + testPort);

            using var client = new VibeClient();
            var tcs = new TaskCompletionSource<bool>();
            client.OnConnected += () => tcs.TrySetResult(true);
            client.OnDisconnected += () => tcs.TrySetResult(false);

            bool initiated = client.Connect("127.0.0.1", testPort);
            Assert.IsTrue(initiated, "Client connect call should initiate");

            var timeoutTask = Task.Delay(5000);
            var completed = await Task.WhenAny(tcs.Task, timeoutTask);

            Assert.AreEqual(tcs.Task, completed, "Connection should complete before timeout");
            Assert.IsTrue(tcs.Task.Result, "Client should be connected");
            Assert.IsTrue(client.IsConnected, "client.IsConnected should be true");

            bool handshakeOk = await client.WaitForHandshakeAsync(5000);
            Assert.IsTrue(handshakeOk, "X25519 handshake should complete");
            var auth = await client.AuthenticateAsync(AuthMode.Interactive, null, 5000);
            Assert.AreEqual(AuthStatus.Approved, auth.Status, $"Expected Approved auth status, got {auth.Status}");
        }

        [TestMethod]
        public async Task TestFrameTransmissionFromHostToClient()
        {
            int testPort = 15897;
            using var host = new VibeHost(testPort);
            host.DeviceId = "777999";
            host.AuthorizationHandler = _ => Task.FromResult(new HostAuthDecision { Approved = true });
            bool hostStarted = host.Start(targetFps: 30, jpegQuality: 60, scale: 0.5f);
            Assert.IsTrue(hostStarted, "Host should start on port " + testPort);

            using var client = new VibeClient();
            var frameTcs = new TaskCompletionSource<byte[]>();
            client.OnFrameReceived += frame =>
            {
                frameTcs.TrySetResult(frame);
            };

            bool initiated = client.Connect("127.0.0.1", testPort);
            Assert.IsTrue(initiated, "Client connect call should initiate");

            Assert.IsTrue(await client.WaitForHandshakeAsync(5000), "Handshake should succeed");
            var auth = await client.AuthenticateAsync(AuthMode.Interactive, null, 5000);
            Assert.AreEqual(AuthStatus.Approved, auth.Status, "Auth should be approved");

            var timeoutTask = Task.Delay(8000);
            var completed = await Task.WhenAny(frameTcs.Task, timeoutTask);

            Assert.AreEqual(frameTcs.Task, completed, "Frame should be received within 8 seconds");
            var frameData = frameTcs.Task.Result;
            Assert.IsNotNull(frameData);
            Assert.IsTrue(frameData.Length > 0, "Frame data should not be empty");
        }

        [TestMethod]
        public async Task TestContinuousStreamingStability()
        {
            int testPort = 15896;
            using var host = new VibeHost(testPort);
            host.DeviceId = "777666";
            host.AuthorizationHandler = _ => Task.FromResult(new HostAuthDecision { Approved = true });
            host.OnStatusChanged += status =>
            {
                Console.WriteLine($"[HOST STATUS] {status}");
            };
            bool hostStarted = host.Start(targetFps: 60, jpegQuality: 70, scale: 1.0f);
            Assert.IsTrue(hostStarted, "Host should start on port " + testPort);

            using var client = new VibeClient();
            int framesReceived = 0;
            bool disconnected = false;
            string disconnectReason = "";

            client.OnFrameReceived += frame =>
            {
                framesReceived++;
            };

            client.OnDisconnected += () =>
            {
                disconnected = true;
            };

            client.OnStatusChanged += status =>
            {
                if (status.Contains("Отключено")) disconnectReason = status;
            };

            bool initiated = client.Connect("127.0.0.1", testPort);
            Assert.IsTrue(initiated, "Client connect call should initiate");

            Assert.IsTrue(await client.WaitForHandshakeAsync(5000), "Handshake should succeed");
            var auth = await client.AuthenticateAsync(AuthMode.Interactive, null, 5000);
            Assert.AreEqual(AuthStatus.Approved, auth.Status, "Auth should be approved");

            // Wait 8 seconds of streaming
            for (int i = 0; i < 8; i++)
            {
                await Task.Delay(1000);
                Console.WriteLine($"Sec {i + 1}: Frames={framesReceived}, IncomingKbps={client.IncomingKbps:F0}, Ping={client.PingMs}ms, Disconnected={disconnected}");
            }

            Console.WriteLine($"Frames received in 8s: {framesReceived}, disconnected: {disconnected} ({disconnectReason})");
            Assert.IsFalse(disconnected, $"Client should not disconnect during streaming: {disconnectReason}");
            Assert.IsTrue(framesReceived > 20, $"Expected >20 frames, got {framesReceived}");
        }

        [TestMethod]
        public void TestFrameAckPacketBuilderAndParser()
        {
            uint testFrameId = 12345;
            byte[] packet = VibeDesk.Network.Protocol.PacketBuilder.CreateFrameAck(testFrameId);

            Assert.IsNotNull(packet);
            Assert.AreEqual(5, packet.Length);
            Assert.AreEqual((byte)VibeDesk.Network.Protocol.PacketType.FrameAck, packet[0]);

            uint parsedFrameId = BitConverter.ToUInt32(packet.AsSpan(1, 4));
            Assert.AreEqual(testFrameId, parsedFrameId);
        }

        [TestMethod]
        public void TestFrameReassemblerWithIdAndSlotClearing()
        {
            var reassembler = new VibeDesk.Network.Protocol.FrameReassembler();
            uint? readyFrameId = null;
            byte[]? readyData = null;

            reassembler.OnFrameReadyWithId += (id, data) =>
            {
                readyFrameId = id;
                readyData = data;
            };

            // Create chunk for frame 42 (1 chunk total)
            byte[] payload = new byte[] { 10, 20, 30, 40 };
            byte[] chunkPacket = VibeDesk.Network.Protocol.PacketBuilder.CreateFrameChunk(42, 0, 1, payload, 0, payload.Length);

            reassembler.ProcessChunk(chunkPacket);

            Assert.AreEqual(42u, readyFrameId);
            Assert.IsNotNull(readyData);
            Assert.AreEqual(4, readyData.Length);
            Assert.AreEqual(10, readyData[0]);
            Assert.AreEqual(40, readyData[3]);
        }

        [TestMethod]
        public void TestVibePunchAndAckPacketBuilders()
        {
            string testId = "123456";
            byte[] punchPacket = VibeDesk.Network.Protocol.PacketBuilder.CreatePunch(testId);
            Assert.IsNotNull(punchPacket);
            Assert.AreEqual((byte)VibeDesk.Network.Protocol.PacketType.VibePunch, punchPacket[0]);
            int idLen = punchPacket[1];
            string parsedId = System.Text.Encoding.UTF8.GetString(punchPacket, 2, idLen);
            Assert.AreEqual(testId, parsedId);

            byte[] ackPacket = VibeDesk.Network.Protocol.PacketBuilder.CreatePunchAck(testId);
            Assert.IsNotNull(ackPacket);
            Assert.AreEqual((byte)VibeDesk.Network.Protocol.PacketType.VibePunchAck, ackPacket[0]);
            int ackLen = ackPacket[1];
            string parsedAckId = System.Text.Encoding.UTF8.GetString(ackPacket, 2, ackLen);
            Assert.AreEqual(testId, parsedAckId);
        }
    }
}
