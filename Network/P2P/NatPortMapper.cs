using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;

namespace VibeDesk.Network.P2P
{
    public sealed record PortMapResult(bool Success, string Protocol, int MappedExternalPort, string Message);

    /// <summary>
    /// Opens UDP port mappings on home/office routers using native NAT-PMP (RFC 6886),
    /// native UPnP IGD (SSDP + SOAP), and Windows COM HNetCfg.NATUPnP as a final fallback.
    /// </summary>
    public static class NatPortMapper
    {
        private static readonly HttpClient UpnpHttp = new()
        {
            Timeout = TimeSpan.FromMilliseconds(1500)
        };

        public static async Task<PortMapResult> TryOpenUdpPortAsync(int internalPort, string localIp, CancellationToken ct = default)
        {
            if (internalPort <= 0 || internalPort > 65535 || !IPAddress.TryParse(localIp, out var localAddr) || IPAddress.IsLoopback(localAddr))
            {
                return new PortMapResult(false, "None", 0, "Некорректный локальный адрес для проброса порта");
            }

            var gatewayIp = FindGatewayForLocalIp(localAddr);

            // 1. Fast NAT-PMP check against router gateway (UDP port 5351, ~350ms)
            if (gatewayIp != null)
            {
                var pmp = await TryNatPmpAsync(gatewayIp, localAddr, internalPort, ct);
                if (pmp.Success)
                {
                    return pmp;
                }
            }

            // 2. Native UPnP IGD (SSDP M-SEARCH + SOAP AddPortMapping)
            var upnp = await TryNativeUpnpAsync(localAddr, internalPort, ct);
            if (upnp.Success)
            {
                return upnp;
            }

            // 3. Fallback to Windows COM HNetCfg.NATUPnP
            var com = await TryComUpnpAsync(localIp, internalPort);
            if (com.Success)
            {
                return com;
            }

            return new PortMapResult(false, "None", 0, "UPnP / NAT-PMP не ответили на текущем роутере");
        }

        private static IPAddress? FindGatewayForLocalIp(IPAddress localAddr)
        {
            try
            {
                foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up) continue;
                    var props = ni.GetIPProperties();
                    if (!props.UnicastAddresses.Any(u => u.Address.Equals(localAddr))) continue;

                    var gw = props.GatewayAddresses
                        .Select(g => g.Address)
                        .FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork && !IPAddress.Any.Equals(a));
                    if (gw != null) return gw;
                }
            }
            catch { }
            return null;
        }

        private static async Task<PortMapResult> TryNatPmpAsync(IPAddress gatewayIp, IPAddress localAddr, int port, CancellationToken ct)
        {
            try
            {
                using var udp = new UdpClient(new IPEndPoint(localAddr, 0));
                byte[] req = new byte[12];
                req[0] = 0; // NAT-PMP version 0
                req[1] = 1; // Map UDP
                req[4] = (byte)(port >> 8);
                req[5] = (byte)(port & 0xFF);
                req[6] = (byte)(port >> 8);
                req[7] = (byte)(port & 0xFF);
                const uint lifetime = 3600;
                req[8] = (byte)(lifetime >> 24);
                req[9] = (byte)((lifetime >> 16) & 0xFF);
                req[10] = (byte)((lifetime >> 8) & 0xFF);
                req[11] = (byte)(lifetime & 0xFF);

                var gwEp = new IPEndPoint(gatewayIp, 5351);
                await udp.SendAsync(req, req.Length, gwEp);

                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(400);

                var recv = await udp.ReceiveAsync(timeoutCts.Token);
                byte[] buf = recv.Buffer;
                if (buf.Length >= 16 && buf[0] == 0 && buf[1] == 129)
                {
                    ushort resultCode = (ushort)((buf[2] << 8) | buf[3]);
                    if (resultCode == 0)
                    {
                        int mappedPort = (buf[10] << 8) | buf[11];
                        return new PortMapResult(true, "NAT-PMP", mappedPort, $"⚡ [NAT-PMP] Порт {port} (UDP) -> внешний {mappedPort} открыт на роутере ({gatewayIp})!");
                    }
                }
            }
            catch { }

            return new PortMapResult(false, "NAT-PMP", 0, "");
        }

        private static async Task<PortMapResult> TryNativeUpnpAsync(IPAddress localAddr, int port, CancellationToken ct)
        {
            try
            {
                using var udp = new UdpClient(new IPEndPoint(localAddr, 0));
                udp.EnableBroadcast = true;

                string[] searchTargets = new[]
                {
                    "urn:schemas-upnp-org:device:InternetGatewayDevice:1",
                    "urn:schemas-upnp-org:service:WANIPConnection:1",
                    "urn:schemas-upnp-org:service:WANPPPConnection:1"
                };

                var multicastEp = new IPEndPoint(IPAddress.Parse("239.255.255.250"), 1900);
                foreach (string st in searchTargets)
                {
                    string msearch =
                        "M-SEARCH * HTTP/1.1\r\n" +
                        "HOST: 239.255.255.250:1900\r\n" +
                        "MAN: \"ssdp:discover\"\r\n" +
                        "MX: 1\r\n" +
                        $"ST: {st}\r\n\r\n";
                    byte[] bytes = Encoding.ASCII.GetBytes(msearch);
                    await udp.SendAsync(bytes, bytes.Length, multicastEp);
                }

                var seenLocations = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                using var ssdpCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                ssdpCts.CancelAfter(1000);

                while (!ssdpCts.IsCancellationRequested)
                {
                    UdpReceiveResult resp;
                    try
                    {
                        resp = await udp.ReceiveAsync(ssdpCts.Token);
                    }
                    catch
                    {
                        break;
                    }

                    string text = Encoding.UTF8.GetString(resp.Buffer);
                    string? location = ExtractHeader(text, "LOCATION");
                    if (string.IsNullOrWhiteSpace(location) || !seenLocations.Add(location))
                    {
                        continue;
                    }

                    var mapped = await TryMapViaUpnpLocationAsync(location, localAddr.ToString(), port, ct);
                    if (mapped.Success)
                    {
                        return mapped;
                    }
                }
            }
            catch { }

            return new PortMapResult(false, "UPnP", 0, "");
        }

        private static string? ExtractHeader(string httpText, string headerName)
        {
            foreach (var rawLine in httpText.Split('\n'))
            {
                string line = rawLine.Trim();
                int colon = line.IndexOf(':');
                if (colon <= 0) continue;
                if (line[..colon].Trim().Equals(headerName, StringComparison.OrdinalIgnoreCase))
                {
                    return line[(colon + 1)..].Trim();
                }
            }
            return null;
        }

        private static async Task<PortMapResult> TryMapViaUpnpLocationAsync(string locationUrl, string localIp, int port, CancellationToken ct)
        {
            try
            {
                if (!Uri.TryCreate(locationUrl, UriKind.Absolute, out var descUri))
                    return new PortMapResult(false, "UPnP", 0, "");

                using var reqCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                reqCts.CancelAfter(1500);

                string xml = await UpnpHttp.GetStringAsync(descUri, reqCts.Token);
                var doc = XDocument.Parse(xml);

                foreach (var svc in doc.Descendants().Where(e => e.Name.LocalName == "service"))
                {
                    string? serviceType = svc.Elements().FirstOrDefault(e => e.Name.LocalName == "serviceType")?.Value?.Trim();
                    string? controlUrl = svc.Elements().FirstOrDefault(e => e.Name.LocalName == "controlURL")?.Value?.Trim();

                    if (string.IsNullOrEmpty(serviceType) || string.IsNullOrEmpty(controlUrl))
                        continue;

                    if (!serviceType.Contains("WANIPConnection", StringComparison.OrdinalIgnoreCase) &&
                        !serviceType.Contains("WANPPPConnection", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var ctrlUri = Uri.TryCreate(controlUrl, UriKind.Absolute, out var abs)
                        ? abs
                        : new Uri(descUri, controlUrl);

                    if (await SendSoapAddPortMappingAsync(ctrlUri, serviceType, localIp, port, leaseSeconds: 3600, reqCts.Token) ||
                        await SendSoapAddPortMappingAsync(ctrlUri, serviceType, localIp, port, leaseSeconds: 0, reqCts.Token))
                    {
                        return new PortMapResult(true, "UPnP", port, $"⚡ [UPnP] Порт {port} (UDP) открыт на роутере!");
                    }
                }
            }
            catch { }

            return new PortMapResult(false, "UPnP", 0, "");
        }

        private static async Task<bool> SendSoapAddPortMappingAsync(
            Uri controlUri,
            string serviceType,
            string localIp,
            int port,
            int leaseSeconds,
            CancellationToken ct)
        {
            string soapBody =
                "<?xml version=\"1.0\"?>" +
                "<s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\" s:encodingStyle=\"http://schemas.xmlsoap.org/soap/encoding/\">" +
                "<s:Body>" +
                $"<u:AddPortMapping xmlns:u=\"{serviceType}\">" +
                "<NewRemoteHost></NewRemoteHost>" +
                $"<NewExternalPort>{port}</NewExternalPort>" +
                "<NewProtocol>UDP</NewProtocol>" +
                $"<NewInternalPort>{port}</NewInternalPort>" +
                $"<NewInternalClient>{localIp}</NewInternalClient>" +
                "<NewEnabled>1</NewEnabled>" +
                "<NewPortMappingDescription>VibeDesk</NewPortMappingDescription>" +
                $"<NewLeaseDuration>{leaseSeconds}</NewLeaseDuration>" +
                "</u:AddPortMapping>" +
                "</s:Body>" +
                "</s:Envelope>";

            using var content = new StringContent(soapBody, Encoding.UTF8, "text/xml");
            content.Headers.Add("SOAPAction", $"\"{serviceType}#AddPortMapping\"");

            using var resp = await UpnpHttp.PostAsync(controlUri, content, ct);
            return resp.IsSuccessStatusCode;
        }

        private static Task<PortMapResult> TryComUpnpAsync(string localIp, int port)
        {
            return Task.Run(() =>
            {
                try
                {
                    var natType = Type.GetTypeFromProgID("HNetCfg.NATUPnP");
                    if (natType != null)
                    {
                        dynamic nat = Activator.CreateInstance(natType)!;
                        dynamic mappings = nat.StaticPortMappingCollection;
                        if (mappings != null)
                        {
                            mappings.Add(port, "UDP", port, localIp, true, "VibeDesk");
                            return new PortMapResult(true, "UPnP-COM", port, $"⚡ [UPnP] Порт {port} (UDP) открыт на домашнем роутере!");
                        }
                    }
                }
                catch { }
                return new PortMapResult(false, "UPnP-COM", 0, "");
            });
        }
    }
}
