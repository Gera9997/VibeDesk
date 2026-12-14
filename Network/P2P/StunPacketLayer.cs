using System;
using System.Net;
using LiteNetLib.Layers;

namespace VibeDesk.Network.P2P
{
    /// <summary>
    /// LiteNetLib packet layer that transparently passes RFC 5389 STUN requests/responses
    /// through the active UDP socket without LiteNetLib header framing or dropping.
    /// </summary>
    public sealed class StunPacketLayer : PacketLayerBase
    {
        private readonly Action<IPEndPoint, byte[]> _onStunResponse;

        public StunPacketLayer(Action<IPEndPoint, byte[]> onStunResponse) : base(0)
        {
            _onStunResponse = onStunResponse ?? throw new ArgumentNullException(nameof(onStunResponse));
        }

        public override void ProcessInboundPacket(ref IPEndPoint endPoint, ref byte[] data, ref int length)
        {
            // STUN Binding Success Response: 0x01 0x01, length >= 20, RFC 5389 Magic Cookie 0x2112A442,
            // and matching a 12-byte Transaction ID we recently sent.
            if (length >= 20 &&
                data[0] == 0x01 &&
                data[1] == 0x01 &&
                data[4] == 0x21 &&
                data[5] == 0x12 &&
                data[6] == 0xA4 &&
                data[7] == 0x42 &&
                StunResolver.IsPendingTransactionId(data.AsSpan(8, 12)))
            {
                byte[] copy = new byte[length];
                Buffer.BlockCopy(data, 0, copy, 0, length);

                var normalizedEp = StunResolver.NormalizeEndPoint(endPoint);
                try
                {
                    _onStunResponse(normalizedEp, copy);
                }
                catch
                {
                    // Never crash LiteNetLib's socket receive loop
                }

                // Suppress further LiteNetLib parsing of this raw STUN packet
                length = 0;
            }
        }

        public override void ProcessOutBoundPacket(ref IPEndPoint endPoint, ref byte[] data, ref int offset, ref int length)
        {
            // LiteNetLib prepends 1 byte (PacketProperty.UnconnectedMessage = 0x09) to SendUnconnectedMessage payloads.
            // Strip that byte for outgoing RFC 5389 STUN Binding Requests so STUN servers receive raw 20-byte packets.
            if (length >= 21 &&
                data[offset] == 0x09 &&
                data[offset + 1] == 0x00 &&
                data[offset + 2] == 0x01 &&
                data[offset + 5] == 0x21 &&
                data[offset + 6] == 0x12 &&
                data[offset + 7] == 0xA4 &&
                data[offset + 8] == 0x42 &&
                StunResolver.IsPendingTransactionId(data.AsSpan(offset + 9, 12)))
            {
                offset += 1;
                length -= 1;
            }
        }
    }
}
