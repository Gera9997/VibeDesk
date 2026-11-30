using System;
using System.Collections.Generic;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using VibeDesk.Security;

namespace VibeDesk.Network.P2P
{
    public static class LanDiscovery
    {
        public const int DefaultHostPort = 15890;

        /// <summary>
        /// Builds a signed VIBE_RESP payload authenticating the host's identity and port against the client's challenge nonce.
        /// </summary>
        public static string CreateSignedResponse(DeviceIdentity identity, int port, string challengeNonce)
        {
            string signedBody = $"{identity.VibeId}:{port}:{challengeNonce}";
            byte[] sig = identity.Sign(Encoding.UTF8.GetBytes(signedBody));
            return $"VIBE_RESP:{identity.VibeId}:{port}:{identity.PublicKeyBase64}:{Convert.ToBase64String(sig)}";
        }

        /// <summary>
        /// Verifies a VIBE_RESP response against expected targetId and challengeNonce.
        /// </summary>
        public static bool TryVerifyResponse(string resp, string expectedTargetId, string challengeNonce, out int port, out byte[]? hostPublicKey)
        {
            port = DefaultHostPort;
            hostPublicKey = null;
            if (string.IsNullOrWhiteSpace(resp)) return false;

            string normTarget = DeviceIdentity.NormalizeVibeId(expectedTargetId);
            var parts = resp.Split(':');
            // Signed format: VIBE_RESP:{targetId}:{port}:{pubKeyB64}:{sigB64}
            if (parts.Length < 5 || parts[0] != "VIBE_RESP")
                return false;

            if (!string.Equals(DeviceIdentity.NormalizeVibeId(parts[1]), normTarget, StringComparison.Ordinal))
                return false;

            if (!int.TryParse(parts[2], out int parsedPort) || parsedPort <= 0 || parsedPort > 65535)
                return false;

            try
            {
                byte[] pubKey = Convert.FromBase64String(parts[3]);
                byte[] sig = Convert.FromBase64String(parts[4]);

                if (pubKey.Length != DeviceIdentity.PublicKeySize || sig.Length != DeviceIdentity.SignatureSize)
                    return false;

                if (!string.Equals(DeviceIdentity.DeriveVibeId(pubKey), normTarget, StringComparison.Ordinal))
                    return false;

                string signedBody = $"{parts[1]}:{parsedPort}:{challengeNonce}";
                if (!DeviceIdentity.Verify(pubKey, Encoding.UTF8.GetBytes(signedBody), sig))
                    return false;

                port = parsedPort;
                hostPublicKey = pubKey;
                return true;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Sends UDP broadcast discovery packets on the local network with a random challenge nonce
        /// and verifies the host's Ed25519 signature before trusting the endpoint.
        /// </summary>
        public static async Task<IPEndPoint?> DiscoverHostAsync(string targetId, string? localIp = null, int timeoutMs = 1500)
        {
            if (string.IsNullOrWhiteSpace(targetId)) return null;
            targetId = DeviceIdentity.NormalizeVibeId(targetId);

            byte[] nonceBytes = new byte[16];
            RandomNumberGenerator.Fill(nonceBytes);
            string challengeNonce = Convert.ToHexString(nonceBytes);

            UdpClient udp;
            try
            {
                if (!string.IsNullOrEmpty(localIp) && IPAddress.TryParse(localIp, out var parsedLocalIp) && !IPAddress.IsLoopback(parsedLocalIp))
                {
                    udp = new UdpClient(new IPEndPoint(parsedLocalIp, 0));
                }
                else
                {
                    udp = new UdpClient();
                }
            }
            catch
            {
                udp = new UdpClient();
            }

            using (udp)
            {
                try
                {
                    udp.EnableBroadcast = true;
                    udp.Client.ReceiveTimeout = timeoutMs;

                    byte[] queryData = Encoding.UTF8.GetBytes($"VIBE_DISC:{targetId}:{challengeNonce}");

                    var targets = GetBroadcastEndpoints(DefaultHostPort, localIp);

                    // Send broadcast query multiple times
                    for (int attempt = 0; attempt < 2; attempt++)
                    {
                        foreach (var target in targets)
                        {
                            try
                            {
                                await udp.SendAsync(queryData, queryData.Length, target);
                            }
                            catch { }
                        }
                        await Task.Delay(40);
                    }

                    using var cts = new CancellationTokenSource(timeoutMs);
                    while (!cts.Token.IsCancellationRequested)
                    {
                        var receiveTask = udp.ReceiveAsync();
                        var completedTask = await Task.WhenAny(receiveTask, Task.Delay(timeoutMs, cts.Token));
                        if (completedTask != receiveTask) break;

                        var result = receiveTask.Result;
                        string resp = Encoding.UTF8.GetString(result.Buffer);

                        if (TryVerifyResponse(resp, targetId, challengeNonce, out int port, out _))
                        {
                            return new IPEndPoint(result.RemoteEndPoint.Address, port);
                        }
                    }
                }
                catch
                {
                    // Discovery timed out or network error
                }
            }

            return null;
        }

        private static List<IPEndPoint> GetBroadcastEndpoints(int port, string? localIp = null)
        {
            var list = new List<IPEndPoint>
            {
                new IPEndPoint(IPAddress.Broadcast, port) // 255.255.255.255
            };

            // If localIp is specified (e.g. 192.168.0.13), explicitly add standard /24 broadcast (192.168.0.255)
            if (!string.IsNullOrEmpty(localIp) && IPAddress.TryParse(localIp, out var parsedIp) && parsedIp.AddressFamily == AddressFamily.InterNetwork)
            {
                var bytes = parsedIp.GetAddressBytes();
                bytes[3] = 255;
                list.Add(new IPEndPoint(new IPAddress(bytes), port));
            }

            try
            {
                foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up ||
                        ni.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                        continue;

                    foreach (var u in ni.GetIPProperties().UnicastAddresses)
                    {
                        if (u.Address.AddressFamily == AddressFamily.InterNetwork && u.IPv4Mask != null)
                        {
                            var ipBytes = u.Address.GetAddressBytes();
                            var maskBytes = u.IPv4Mask.GetAddressBytes();
                            var bcastBytes = new byte[4];
                            for (int i = 0; i < 4; i++)
                            {
                                bcastBytes[i] = (byte)(ipBytes[i] | ~maskBytes[i]);
                            }
                            list.Add(new IPEndPoint(new IPAddress(bcastBytes), port));
                        }
                    }
                }
            }
            catch { }

            return list;
        }
    }
}
