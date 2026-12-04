using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using OpenIPC.Viewer.Core.Nvr;
using OpenIPC.Viewer.Core.Onvif.Discovery;
using OpenIPC.Viewer.Core.Settings;

namespace OpenIPC.Viewer.Devices.Discovery;

/// <summary>
/// Discovers OpenIPC NVR servers advertising <c>_nvr._tcp.local</c> via mDNS.
/// Uses the QU (unicast-response) bit so it works on Android without <c>MulticastLock</c>.
/// </summary>
public sealed class MdnsNvrDiscovery : INvrDiscovery
{
    private const string NvrService = "_nvr._tcp.local";
    private static readonly IPEndPoint MdnsGroup = new(IPAddress.Parse("224.0.0.251"), 5353);

    private readonly INetworkInterfaceProvider _nics;
    private readonly IUserSettingsAccessor _settings;
    private readonly ILogger<MdnsNvrDiscovery> _logger;

    public MdnsNvrDiscovery(
        INetworkInterfaceProvider nics,
        IUserSettingsAccessor settings,
        ILogger<MdnsNvrDiscovery> logger)
    {
        _nics = nics;
        _settings = settings;
        _logger = logger;
    }

    public async Task<IReadOnlyList<DiscoveredNvrServer>> DiscoverAsync(TimeSpan timeout, CancellationToken ct)
    {
        var bind = NetworkInterfaceSelector.ResolveBindAddress(_nics.GetCandidates(), _settings.PreferredNetworkInterface);
        var local = !string.IsNullOrWhiteSpace(bind) && IPAddress.TryParse(bind, out var parsed) ? parsed : IPAddress.Any;

        var found = new Dictionary<string, DiscoveredNvrServer>(StringComparer.OrdinalIgnoreCase);

        using var client = new UdpClient(new IPEndPoint(local, 0));
        try { client.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastTimeToLive, 255); }
        catch { /* best effort */ }

        var query = BuildPtrQuery(NvrService);
        try
        {
            await client.SendAsync(query, query.Length, MdnsGroup).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "mDNS _nvr._tcp query send failed.");
            return Array.Empty<DiscoveredNvrServer>();
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);

        while (!cts.IsCancellationRequested)
        {
            UdpReceiveResult result;
            try
            {
                result = await client.ReceiveAsync(cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "mDNS _nvr._tcp receive failed.");
                break;
            }

            try
            {
                var server = TryParseResponse(result.Buffer, result.RemoteEndPoint);
                if (server is not null)
                    found[server.BaseUrl] = server;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "mDNS _nvr._tcp response parse failed.");
            }
        }

        return found.Values
            .OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(s => s.BaseUrl, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    internal static DiscoveredNvrServer? TryParseResponse(byte[] msg, IPEndPoint from)
    {
        if (msg.Length < 12)
            return null;

        int qd = (msg[4] << 8) | msg[5];
        int an = (msg[6] << 8) | msg[7];
        int ns = (msg[8] << 8) | msg[9];
        int ar = (msg[10] << 8) | msg[11];

        var offset = 12;
        for (var i = 0; i < qd && offset < msg.Length; i++)
        {
            ReadName(msg, ref offset);
            offset += 4;
        }

        var isNvrPacket = false;
        string? ipv4 = null;
        int port = 0;
        string? instanceName = null;
        var txt = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        var total = an + ns + ar;
        for (var i = 0; i < total && offset < msg.Length; i++)
        {
            var owner = ReadName(msg, ref offset);
            if (offset + 10 > msg.Length)
                break;

            int type = (msg[offset] << 8) | msg[offset + 1];
            int rdlen = (msg[offset + 8] << 8) | msg[offset + 9];
            offset += 10;
            if (offset + rdlen > msg.Length)
                break;

            var rdata = offset;
            if (owner.Contains("_nvr._tcp", StringComparison.OrdinalIgnoreCase))
                isNvrPacket = true;

            switch (type)
            {
                case 1 when rdlen == 4: // A
                    ipv4 ??= $"{msg[rdata]}.{msg[rdata + 1]}.{msg[rdata + 2]}.{msg[rdata + 3]}";
                    break;

                case 33 when rdlen >= 6: // SRV
                    var srvPort = (msg[rdata + 4] << 8) | msg[rdata + 5];
                    if (srvPort > 0 && port == 0)
                        port = srvPort;
                    instanceName ??= FirstLabel(owner);
                    break;

                case 12: // PTR
                    var inner = rdata;
                    var ptrTarget = ReadName(msg, ref inner);
                    if (ptrTarget.Contains("_nvr._tcp", StringComparison.OrdinalIgnoreCase))
                        isNvrPacket = true;
                    instanceName ??= FirstLabel(ptrTarget);
                    break;

                case 16: // TXT
                    ParseTxtRecord(msg, rdata, rdlen, txt);
                    break;
            }

            offset += rdlen;
        }

        if (!isNvrPacket)
            return null;

        ipv4 ??= from.Address.AddressFamily == AddressFamily.InterNetwork ? from.Address.ToString() : null;
        if (string.IsNullOrWhiteSpace(ipv4))
            return null;

        if (port <= 0)
            port = 8080;

        var displayName = txt.TryGetValue("name", out var txtName) && !string.IsNullOrWhiteSpace(txtName)
            ? txtName.Trim()
            : (!string.IsNullOrWhiteSpace(instanceName) ? instanceName! : ipv4);

        var authRequired = !txt.TryGetValue("auth", out var auth)
            || !string.Equals(auth.Trim(), "none", StringComparison.OrdinalIgnoreCase);

        var baseUrl = port == 80 ? $"http://{ipv4}" : $"http://{ipv4}:{port}";
        return new DiscoveredNvrServer(displayName, baseUrl, ipv4, port, authRequired);
    }

    private static void ParseTxtRecord(byte[] msg, int start, int length, Dictionary<string, string> target)
    {
        var pos = start;
        var end = start + length;
        while (pos < end)
        {
            int entryLen = msg[pos++];
            if (entryLen == 0 || pos + entryLen > end)
                break;

            var entry = Encoding.UTF8.GetString(msg, pos, entryLen);
            pos += entryLen;

            var eq = entry.IndexOf('=');
            if (eq > 0)
            {
                var key = entry[..eq].Trim();
                var val = entry[(eq + 1)..];
                if (key.Length > 0)
                    target[key] = val;
            }
        }
    }

    private static byte[] BuildPtrQuery(string service)
    {
        var buf = new List<byte>(48);
        buf.AddRange(new byte[] { 0, 0, 0, 0 });      // id=0, flags=0
        buf.AddRange(new byte[] { 0, 1 });            // QDCOUNT = 1
        buf.AddRange(new byte[] { 0, 0, 0, 0, 0, 0 }); // AN/NS/AR = 0

        foreach (var label in service.Split('.'))
        {
            var bytes = Encoding.ASCII.GetBytes(label);
            buf.Add((byte)bytes.Length);
            buf.AddRange(bytes);
        }
        buf.Add(0);
        buf.AddRange(new byte[] { 0, 12 });           // QTYPE = PTR
        buf.AddRange(new byte[] { 0x80, 0x01 });      // QU bit (unicast response) + QCLASS IN
        return buf.ToArray();
    }

    private static string? FirstLabel(string name)
    {
        if (string.IsNullOrEmpty(name))
            return null;
        var dot = name.IndexOf('.');
        var label = dot < 0 ? name : name[..dot];
        return label.StartsWith("_", StringComparison.Ordinal) ? null : label;
    }

    private static string ReadName(byte[] msg, ref int offset)
    {
        var labels = new List<string>();
        var pos = offset;
        var jumped = false;
        var afterPointer = -1;
        var safety = 0;

        while (safety++ < 128 && pos < msg.Length)
        {
            int len = msg[pos];
            if ((len & 0xC0) == 0xC0)
            {
                if (pos + 1 >= msg.Length)
                    break;
                var ptr = ((len & 0x3F) << 8) | msg[pos + 1];
                if (!jumped)
                    afterPointer = pos + 2;
                jumped = true;
                pos = ptr;
                continue;
            }
            if (len == 0)
            {
                pos++;
                break;
            }
            pos++;
            if (pos + len > msg.Length)
                break;
            labels.Add(Encoding.UTF8.GetString(msg, pos, len));
            pos += len;
        }

        offset = jumped ? afterPointer : pos;
        return string.Join(".", labels);
    }
}
