using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading.Tasks;
using LiteNetLib;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using VibeDesk.Network;
using VibeDesk.Network.P2P;
using VibeDesk.Network.Protocol;
using VibeDesk.Security;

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

        [TestMethod]
        public void TestStunIpv6ParsingAndSymmetricNatAnalysis()
        {
            byte[] req = StunResolver.CreateBindingRequest();
            IPAddress expectedV6 = IPAddress.Parse("2001:db8::42");
            int expectedPort = 41234;
            byte[] addrBytes = expectedV6.GetAddressBytes();

            byte[] resp = new byte[44];
            resp[0] = 0x01; resp[1] = 0x01; // Binding Success Response
            resp[2] = 0x00; resp[3] = 0x18; // Payload length = 24
            resp[4] = 0x21; resp[5] = 0x12; resp[6] = 0xA4; resp[7] = 0x42; // Magic Cookie
            Buffer.BlockCopy(req, 8, resp, 8, 12); // Transaction ID

            resp[20] = 0x00; resp[21] = 0x20; // XOR-MAPPED-ADDRESS
            resp[22] = 0x00; resp[23] = 0x14; // Attr len = 20
            resp[24] = 0x00; resp[25] = 0x02; // Family = IPv6
            ushort portXor = (ushort)(expectedPort ^ 0x2112);
            resp[26] = (byte)(portXor >> 8);
            resp[27] = (byte)(portXor & 0xFF);
            for (int i = 0; i < 16; i++)
            {
                resp[28 + i] = (byte)(addrBytes[i] ^ resp[4 + i]);
            }

            var parsedV6 = StunResolver.ParseResponse(resp, req.AsSpan(8, 12));
            Assert.IsNotNull(parsedV6, "IPv6 STUN XOR-MAPPED-ADDRESS should parse cleanly");
            Assert.AreEqual(expectedV6, parsedV6.Address);
            Assert.AreEqual(expectedPort, parsedV6.Port);

            // Verify Symmetric NAT step analysis + port prediction
            var obs = new List<StunObservation>
            {
                new(new IPEndPoint(IPAddress.Parse("162.159.207.0"), 3478), new IPEndPoint(IPAddress.Parse("198.51.100.10"), 50000), DateTime.UtcNow),
                new(new IPEndPoint(IPAddress.Parse("142.250.150.127"), 19302), new IPEndPoint(IPAddress.Parse("198.51.100.10"), 50002), DateTime.UtcNow.AddMilliseconds(20)),
                new(new IPEndPoint(IPAddress.Parse("2606:4700:4700::1111"), 3478), new IPEndPoint(expectedV6, expectedPort), DateTime.UtcNow.AddMilliseconds(30))
            };

            var report = StunResolver.AnalyzeObservations(obs);
            Assert.IsTrue(report.IsSymmetric);
            Assert.AreEqual(2, report.PortStep);
            Assert.AreEqual(50000, report.Ipv4EndPoint?.Port);
            Assert.AreEqual(expectedPort, report.Ipv6EndPoint?.Port);
            CollectionAssert.Contains(report.PredictedPorts.ToList(), 50004);

            var fan = StunResolver.BuildPredictedPortTargets(50000, report.PortStep, radius: 2);
            CollectionAssert.Contains(fan.ToList(), 50004);
            CollectionAssert.Contains(fan.ToList(), 50001);
            CollectionAssert.Contains(fan.ToList(), 49999);
        }

        [TestMethod]
        public async Task TestStunPacketLayerInterceptsRawStunOverLiveNetManager()
        {
            using var fakeStunServer = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            int stunPort = ((IPEndPoint)fakeStunServer.Client.LocalEndPoint!).Port;

            byte[]? capturedRequest = null;
            var serverTask = Task.Run(async () =>
            {
                var recv = await fakeStunServer.ReceiveAsync();
                capturedRequest = recv.Buffer;

                byte[] resp = new byte[32];
                resp[0] = 0x01; resp[1] = 0x01;
                resp[2] = 0x00; resp[3] = 0x0C;
                resp[4] = 0x21; resp[5] = 0x12; resp[6] = 0xA4; resp[7] = 0x42;
                Buffer.BlockCopy(recv.Buffer, 8, resp, 8, 12);
                resp[20] = 0x00; resp[21] = 0x20;
                resp[22] = 0x00; resp[23] = 0x08;
                resp[24] = 0x00; resp[25] = 0x01;
                ushort portXor = 54321 ^ 0x2112;
                resp[26] = (byte)(portXor >> 8);
                resp[27] = (byte)(portXor & 0xFF);
                resp[28] = (byte)(198 ^ 0x21);
                resp[29] = (byte)(51 ^ 0x12);
                resp[30] = (byte)(100 ^ 0xA4);
                resp[31] = (byte)(77 ^ 0x42);

                await fakeStunServer.SendAsync(resp, resp.Length, recv.RemoteEndPoint);
            });

            var tracker = new ActiveStunTracker();
            var listener = new EventBasedNetListener();
            int unconnectedEvents = 0;
            listener.NetworkReceiveUnconnectedEvent += (_, _, _) => unconnectedEvents++;

            var net = new NetManager(listener, new StunPacketLayer(tracker.HandleStunPacket))
            {
                UnconnectedMessagesEnabled = true,
                IPv6Enabled = false
            };

            Assert.IsTrue(net.Start(IPAddress.Loopback, IPAddress.IPv6None, 0));
            try
            {
                byte[] stunReq = StunResolver.CreateBindingRequest();
                net.SendUnconnectedMessage(stunReq, new IPEndPoint(IPAddress.Loopback, stunPort));

                for (int i = 0; i < 60 && tracker.LatestReport == null; i++)
                {
                    net.PollEvents();
                    await Task.Delay(15);
                }

                await serverTask;
            }
            finally
            {
                net.Stop();
            }

            Assert.IsNotNull(capturedRequest, "Fake STUN server should receive raw STUN packet");
            Assert.AreEqual(20, capturedRequest.Length, "StunPacketLayer must strip LiteNetLib 0x09 prefix");
            Assert.AreEqual(0x00, capturedRequest[0]);
            Assert.AreEqual(0x01, capturedRequest[1]);

            Assert.IsNotNull(tracker.LatestReport?.Ipv4EndPoint, "ActiveStunTracker should capture STUN response from live socket");
            Assert.AreEqual("198.51.100.77", tracker.LatestReport!.Ipv4EndPoint!.Address.ToString());
            Assert.AreEqual(54321, tracker.LatestReport.Ipv4EndPoint.Port);
            Assert.AreEqual(0, unconnectedEvents, "Raw STUN response must be suppressed from LiteNetLib unconnected handler");
        }

        [TestMethod]
        public void TestSignalingBackwardsCompatibleSigningAndExtendedFields()
        {
            var identity = DeviceIdentity.GenerateNew();

            var legacyInfo = new PeerEndpointInfo
            {
                PublicIp = "203.0.113.5",
                PublicPort = 15890,
                PhysicalPublicIp = "203.0.113.5",
                PhysicalPublicPort = 15890,
                LocalIp = "192.168.1.50",
                LocalPort = 15890
            };
            P2PSignaling.SignEndpointInfo(legacyInfo, identity);
            Assert.IsTrue(P2PSignaling.VerifyEndpointInfo(legacyInfo, identity.VibeId));

            // Extended v2.0.5 fields (IPv6 + Symmetric NAT step) must sign & detect tampering cleanly
            var extendedInfo = new PeerEndpointInfo
            {
                PublicIp = "203.0.113.5",
                PublicPort = 15890,
                PhysicalPublicIp = "203.0.113.5",
                PhysicalPublicPort = 40000,
                LocalIp = "192.168.1.50",
                LocalPort = 15890,
                Ipv6Ip = "2001:db8::99",
                Ipv6Port = 15890,
                NatIsSymmetric = true,
                NatPortStep = 4
            };
            P2PSignaling.SignEndpointInfo(extendedInfo, identity);
            Assert.IsTrue(P2PSignaling.VerifyEndpointInfo(extendedInfo, identity.VibeId));

            extendedInfo.NatPortStep = 8; // Tampered symmetric NAT step must fail Ed25519 verification
            Assert.IsFalse(P2PSignaling.VerifyEndpointInfo(extendedInfo, identity.VibeId));
        }

        [TestMethod]
        public async Task TestClientConnectParallelRaceConnectsWinnerOverDeadCandidates()
        {
            int testPort = 15905;
            using var host = new VibeHost(testPort);
            host.DeviceId = "RACEHOST1";
            host.AuthorizationHandler = _ => Task.FromResult(new HostAuthDecision { Approved = true });
            Assert.IsTrue(host.Start(targetFps: 30, jpegQuality: 50, scale: 0.5f));

            using var client = new VibeClient();
            Assert.IsTrue(client.Start(0));

            var targets = new List<IPEndPoint>
            {
                new(IPAddress.Loopback, 15991),                // Dead local port
                new(IPAddress.Parse("2001:db8::1"), 15992),    // Unreachable IPv6 documentation IP
                new(IPAddress.Loopback, testPort)              // Live host
            };

            bool connected = await client.ConnectParallelAsync(targets, timeoutMs: 4500);
            Assert.IsTrue(connected, "ConnectParallelAsync should win on the live host despite dead/IPv6 candidates");
            Assert.IsTrue(await client.WaitForHandshakeAsync(4000), "X25519 handshake should complete on winning race peer");
            var auth = await client.AuthenticateAsync(AuthMode.Interactive, null, 4000);
            Assert.AreEqual(AuthStatus.Approved, auth.Status);
        }

        [TestMethod]
        public async Task TestConeNatPunchTargetsExactPortOnlyWithoutAdjacentSpillover()
        {
            using var targetSock = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            int targetPort = ((IPEndPoint)targetSock.Client.LocalEndPoint!).Port;

            // Bind adjacent port - 1 to ensure Cone NAT mode does not spray packets onto neighboring ports
            UdpClient? neighborSock = null;
            try
            {
                neighborSock = new UdpClient(new IPEndPoint(IPAddress.Loopback, targetPort - 1));
            }
            catch
            {
                // If targetPort - 1 happens to be busy, bind targetPort + 1 instead
                neighborSock = new UdpClient(new IPEndPoint(IPAddress.Loopback, targetPort + 1));
            }

            using (neighborSock)
            {
                int neighborPort = ((IPEndPoint)neighborSock.Client.LocalEndPoint!).Port;
                using var host = new VibeHost(15912);
                host.DeviceId = "CONEHOST1";
                Assert.IsTrue(host.Start(targetFps: 30, jpegQuality: 50, scale: 0.5f));

                int neighborHits = 0;
                using var cts = new System.Threading.CancellationTokenSource(1200);
                var neighborListen = Task.Run(async () =>
                {
                    try
                    {
                        while (!cts.Token.IsCancellationRequested)
                        {
                            await neighborSock.ReceiveAsync(cts.Token);
                            neighborHits++;
                        }
                    }
                    catch { }
                });

                host.PunchNat(new IPEndPoint(IPAddress.Loopback, targetPort), portStep: 0, isSymmetric: false);
                var recvTask = targetSock.ReceiveAsync();
                var done = await Task.WhenAny(recvTask, Task.Delay(1000));
                Assert.AreEqual(recvTask, done, "Exact Cone NAT target port must receive the punch packet");
                Assert.AreEqual((byte)PacketType.VibePunch, recvTask.Result.Buffer[0]);

                await Task.Delay(150);
                cts.Cancel();
                await neighborListen;
                Assert.AreEqual(0, neighborHits, $"Cone NAT punch must NOT spill onto adjacent port {neighborPort}");

                // Symmetric mode should fan out and reach the neighboring port too
                int symHits = 0;
                using var cts2 = new System.Threading.CancellationTokenSource(1200);
                var symListen = Task.Run(async () =>
                {
                    try
                    {
                        await neighborSock.ReceiveAsync(cts2.Token);
                        symHits++;
                    }
                    catch { }
                });

                host.PunchNat(new IPEndPoint(IPAddress.Loopback, targetPort), portStep: 0, isSymmetric: true);
                await Task.WhenAny(symListen, Task.Delay(600));
                cts2.Cancel();
                await symListen;
                Assert.IsTrue(symHits >= 1, "Symmetric NAT punch mode should probe adjacent ports");
            }
        }

        [TestMethod]
        public void TestApplySocketOptionsResolvesInheritedUdpSocketWithoutThrowing()
        {
            var listener = new EventBasedNetListener();
            var net = new NetManager(listener) { IPv6Enabled = true };
            Assert.IsTrue(net.Start(IPAddress.Loopback, IPAddress.IPv6Any, 0));
            try
            {
                StunResolver.ApplySocketOptions(net, 0);
                var field = typeof(LiteNetManager).GetField("_udpSocketv4", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public);
                var sock = field?.GetValue(net) as Socket;
                Assert.IsNotNull(sock);
                Assert.AreEqual(ProtocolConstants.SocketBufferSize, sock!.ReceiveBufferSize);
            }
            finally
            {
                net.Stop();
            }
        }

        [TestMethod]
        public void TestReverseConnectFlagSignedAndPreservesLegacyCanonicalPayload()
        {
            var identity = DeviceIdentity.GenerateNew();
            var legacy = new PeerEndpointInfo
            {
                DeviceId = identity.VibeId,
                RequestId = "REQ1",
                PublicIp = "203.0.113.5",
                PublicPort = 15891,
                PhysicalPublicIp = "203.0.113.5",
                PhysicalPublicPort = 15891,
                LocalIp = "192.168.1.10",
                LocalPort = 15891,
                ReverseConnect = false
            };
            string legacyPayload = P2PSignaling.BuildCanonicalPayload(legacy);
            Assert.IsFalse(legacyPayload.EndsWith("|rev"), "Legacy payload must remain identical when ReverseConnect is false");

            legacy.ReverseConnect = true;
            P2PSignaling.SignEndpointInfo(legacy, identity);
            Assert.IsTrue(P2PSignaling.VerifyEndpointInfo(legacy, identity.VibeId), "Signed ReverseConnect request must verify");

            legacy.ReverseConnect = false;
            Assert.IsFalse(P2PSignaling.VerifyEndpointInfo(legacy, identity.VibeId), "Tampering ReverseConnect flag must fail signature check");
        }

        [TestMethod]
        public async Task TestHostReverseConnectEstablishesFullEncryptedSessionToListeningClient()
        {
            int hostPort = 15915;
            int clientPort = 15916;
            using var host = new VibeHost(hostPort);
            host.AuthorizationHandler = _ => Task.FromResult(new HostAuthDecision { Approved = true });
            Assert.IsTrue(host.Start(targetFps: 30, jpegQuality: 50, scale: 0.5f));

            using var client = new VibeClient();
            client.ExpectedHostVibeId = host.Identity.VibeId;
            client.AllowReverseConnect = true;
            Assert.IsTrue(client.Start(clientPort));

            // Client does NOT call Connect() toward host — only awaits reverse connection via ConnectParallelAsync against a dead target
            var raceTask = client.ConnectParallelAsync(new[] { new IPEndPoint(IPAddress.Loopback, 15998) }, timeoutMs: 4500);

            await Task.Delay(80);
            var revPeer = host.InitiateReverseConnect(new IPEndPoint(IPAddress.Loopback, clientPort));
            Assert.IsNotNull(revPeer, "Host should initiate reverse UDP connection");

            bool connected = await raceTask;
            Assert.IsTrue(connected, "Client must accept host reverse connection while racing dead targets");
            Assert.IsTrue(await client.WaitForHandshakeAsync(4000), "X25519 + Ed25519 handshake should succeed over reverse connection");
            var auth = await client.AuthenticateAsync(AuthMode.Interactive, null, 4000);
            Assert.AreEqual(AuthStatus.Approved, auth.Status);
        }
    }
}
