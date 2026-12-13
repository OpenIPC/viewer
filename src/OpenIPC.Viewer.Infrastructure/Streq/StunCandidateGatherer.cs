using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using OpenIPC.Viewer.Core.Streq;

namespace OpenIPC.Viewer.Infrastructure.Streq;

/// <summary>
/// Pure-managed RFC 5389 STUN binding probe and local host-candidate gatherer for client-side P2P
/// hole-punching (Stream D / CLOUD-30).
/// </summary>
public static class StunCandidateGatherer
{
    private const uint MagicCookie = 0x2112A442;
    private const ushort BindingRequest = 0x0001;
    private const ushort BindingSuccessResponse = 0x0101;
    private const ushort AttrMappedAddress = 0x0001;
    private const ushort AttrXorMappedAddress = 0x0020;

    /// <summary>
    /// Allocates an ephemeral local UDP port that can be primed via STUN and then handed to
    /// <c>wireguard-go</c> so both share the same NAT mapping.
    /// </summary>
    public static int AllocateFreeUdpPort()
    {
        using var udp = new UdpClient(new IPEndPoint(IPAddress.Any, 0));
        return ((IPEndPoint)udp.Client.LocalEndPoint!).Port;
    }

    /// <summary>
    /// Enumerates local non-loopback IPv4 host candidates on <paramref name="listenPort"/>,
    /// excluding link-local and Streq overlay (<c>10.80.0.0/12</c>) addresses.
    /// </summary>
    public static IReadOnlyList<StreqCandidate> GatherHostCandidates(int listenPort)
    {
        if (listenPort <= 0 || listenPort > 65535)
            return [];

        var result = new List<StreqCandidate>();
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up)
                    continue;
                if (ni.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
                    continue;

                foreach (var uni in ni.GetIPProperties().UnicastAddresses)
                {
                    var ip = uni.Address;
                    if (ip.AddressFamily != AddressFamily.InterNetwork)
                        continue;

                    var bytes = ip.GetAddressBytes();
                    if (bytes[0] == 127) continue; // loopback
                    if (bytes[0] == 169 && bytes[1] == 254) continue; // link-local
                    if (bytes[0] == 10 && bytes[1] >= 80 && bytes[1] <= 95) continue; // Streq overlay 10.80.0.0/12

                    result.Add(new StreqCandidate("Host", $"{ip}:{listenPort}", 200));
                }
            }
        }
        catch (NetworkInformationException)
        {
            // Platform restrictions on enumerating interfaces — host candidates are optional.
        }

        return result;
    }

    /// <summary>
    /// Sends an RFC 5389 STUN Binding Request from <paramref name="listenPort"/> to the first
    /// answering server in <paramref name="stunServers"/> (formatted as <c>host:port</c> or
    /// <c>stun:host:port</c> / <c>turn:host:port</c>).
    /// </summary>
    public static async Task<StreqCandidate?> GatherReflexiveAsync(
        IReadOnlyList<string> stunServers,
        int listenPort,
        CancellationToken ct,
        TimeSpan? timeoutPerServer = null)
    {
        if (stunServers.Count == 0 || listenPort <= 0 || listenPort > 65535)
            return null;

        var perServer = timeoutPerServer ?? TimeSpan.FromSeconds(2);

        try
        {
            using var udp = new UdpClient();
            udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            udp.Client.Bind(new IPEndPoint(IPAddress.Any, listenPort));

            foreach (var raw in stunServers)
            {
                if (!TryParseHostPort(raw, out var host, out var port))
                    continue;

                IPAddress[] addrs;
                try { addrs = await Dns.GetHostAddressesAsync(host, AddressFamily.InterNetwork, ct).ConfigureAwait(false); }
                catch { continue; }
                if (addrs.Length == 0)
                    continue;

                var txId = RandomNumberGenerator.GetBytes(12);
                var req = BuildBindingRequest(txId);
                var remote = new IPEndPoint(addrs[0], port);

                try
                {
                    await udp.SendAsync(req, remote, ct).ConfigureAwait(false);
                    using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    linked.CancelAfter(perServer);
                    var received = await udp.ReceiveAsync(linked.Token).ConfigureAwait(false);
                    if (TryParseBindingResponse(received.Buffer, txId, out var mapped))
                        return new StreqCandidate("ServerReflexive", $"{mapped.Address}:{mapped.Port}", 100);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    // Timeout on this STUN server — try the next one.
                }
                catch (SocketException)
                {
                    // Unreachable STUN server — try the next one.
                }
            }
        }
        catch (SocketException)
        {
            // Port busy or socket restricted — caller falls back to host candidates / hub relay.
        }

        return null;
    }

    internal static byte[] BuildBindingRequest(ReadOnlySpan<byte> transactionId)
    {
        if (transactionId.Length != 12)
            throw new ArgumentException("STUN transaction ID must be 12 bytes.", nameof(transactionId));

        var packet = new byte[20];
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(0, 2), BindingRequest);
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(2, 2), 0);
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(4, 4), MagicCookie);
        transactionId.CopyTo(packet.AsSpan(8, 12));
        return packet;
    }

    internal static bool TryParseBindingResponse(
        ReadOnlySpan<byte> packet,
        ReadOnlySpan<byte> expectedTxId,
        out IPEndPoint endpoint)
    {
        endpoint = null!;
        if (packet.Length < 20 || expectedTxId.Length != 12)
            return false;

        var msgType = BinaryPrimitives.ReadUInt16BigEndian(packet[0..2]);
        var msgLen = BinaryPrimitives.ReadUInt16BigEndian(packet[2..4]);
        var cookie = BinaryPrimitives.ReadUInt32BigEndian(packet[4..8]);
        if (msgType != BindingSuccessResponse || cookie != MagicCookie)
            return false;
        if (!packet[8..20].SequenceEqual(expectedTxId))
            return false;
        if (20 + msgLen > packet.Length)
            return false;

        IPEndPoint? mappedFallback = null;
        var pos = 20;
        var end = 20 + msgLen;
        while (pos + 4 <= end)
        {
            var attrType = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(pos, 2));
            var attrLen = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(pos + 2, 2));
            pos += 4;
            if (pos + attrLen > end)
                break;

            var val = packet.Slice(pos, attrLen);
            if (attrType == AttrXorMappedAddress && TryDecodeAddress(val, xor: true, expectedTxId, out var xorEp))
            {
                endpoint = xorEp;
                return true;
            }
            if (attrType == AttrMappedAddress && mappedFallback is null
                && TryDecodeAddress(val, xor: false, expectedTxId, out var mapEp))
            {
                mappedFallback = mapEp;
            }

            // Attributes are padded to 4-byte boundaries.
            pos += (attrLen + 3) & ~3;
        }

        if (mappedFallback is not null)
        {
            endpoint = mappedFallback;
            return true;
        }

        return false;
    }

    private static bool TryDecodeAddress(
        ReadOnlySpan<byte> val,
        bool xor,
        ReadOnlySpan<byte> txId,
        out IPEndPoint endpoint)
    {
        endpoint = null!;
        if (val.Length < 8)
            return false;

        var family = val[1];
        var port = BinaryPrimitives.ReadUInt16BigEndian(val.Slice(2, 2));
        if (xor)
            port ^= (ushort)(MagicCookie >> 16);

        if (family == 0x01 && val.Length >= 8) // IPv4
        {
            Span<byte> ipBytes = stackalloc byte[4];
            val.Slice(4, 4).CopyTo(ipBytes);
            if (xor)
            {
                Span<byte> cookieBytes = stackalloc byte[4];
                BinaryPrimitives.WriteUInt32BigEndian(cookieBytes, MagicCookie);
                for (var i = 0; i < 4; i++)
                    ipBytes[i] ^= cookieBytes[i];
            }
            endpoint = new IPEndPoint(new IPAddress(ipBytes), port);
            return true;
        }

        if (family == 0x02 && val.Length >= 20) // IPv6
        {
            Span<byte> ipBytes = stackalloc byte[16];
            val.Slice(4, 16).CopyTo(ipBytes);
            if (xor)
            {
                Span<byte> mask = stackalloc byte[16];
                BinaryPrimitives.WriteUInt32BigEndian(mask[..4], MagicCookie);
                txId.CopyTo(mask[4..16]);
                for (var i = 0; i < 16; i++)
                    ipBytes[i] ^= mask[i];
            }
            endpoint = new IPEndPoint(new IPAddress(ipBytes), port);
            return true;
        }

        return false;
    }

    internal static bool TryParseHostPort(string raw, out string host, out int port)
    {
        host = "";
        port = 3478;
        if (string.IsNullOrWhiteSpace(raw))
            return false;

        var s = raw.Trim();
        foreach (var prefix in new[] { "stun:", "stuns:", "turn:", "turns:" })
        {
            if (s.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                s = s[prefix.Length..];
                break;
            }
        }

        var query = s.IndexOf('?');
        if (query >= 0)
            s = s[..query];

        var colon = s.LastIndexOf(':');
        if (colon > 0 && int.TryParse(s[(colon + 1)..], out var parsed) && parsed is > 0 and <= 65535)
        {
            host = s[..colon].Trim('[', ']');
            port = parsed;
            return !string.IsNullOrWhiteSpace(host);
        }

        host = s.Trim('[', ']');
        return !string.IsNullOrWhiteSpace(host);
    }
}
