using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace OpenIPC.Viewer.Sip.Calls;

// What we agreed to send where, after looking at the caller's offer.
public sealed record NegotiatedMedia(
    string RemoteAddress,
    int RemoteAudioPort,
    int RemoteVideoPort,
    // G.711 flavour the caller asked for: PCMU (payload 0) or PCMA (payload 8).
    bool ALaw,
    bool HasVideo,
    // False when the camera has no speaker — the answer then says a=sendonly and
    // the phone stops pretending its mic goes anywhere.
    bool TalkSupported);

public sealed record SdpNegotiationResult(NegotiatedMedia? Media, string? Rejection);

// Offer/answer for a call *to a camera*. Deliberately narrow: we know exactly
// what a camera can produce (H.264 video, G.711 after transcode) and exactly
// what it can accept (G.711 into the backchannel, no video — it has no screen),
// so the negotiation is a compatibility check, not a codec beauty contest.
public static class SdpNegotiator
{
    public const int PayloadPcmu = 0;
    public const int PayloadPcma = 8;

    // Dynamic payload type we advertise for H.264. Fixed so the ffmpeg command
    // and this answer can never drift apart.
    public const int PayloadH264 = 96;

    public static SdpNegotiationResult Negotiate(string? offerSdp, bool cameraHasBackchannel)
    {
        if (string.IsNullOrWhiteSpace(offerSdp))
        {
            return new SdpNegotiationResult(null, "no SDP in the offer");
        }

        var connectionAddress = FindConnectionAddress(offerSdp);
        var audio = FindMedia(offerSdp, "audio");
        var video = FindMedia(offerSdp, "video");

        if (audio is null)
        {
            return new SdpNegotiationResult(null, "the caller offered no audio");
        }

        var address = audio.ConnectionAddress ?? connectionAddress;
        if (string.IsNullOrEmpty(address))
        {
            return new SdpNegotiationResult(null, "the offer has no connection address");
        }

        // G.711 is the floor every SIP endpoint implements; if a caller offers
        // neither flavour it is not a phone we can talk to.
        bool? aLaw = null;
        if (audio.PayloadTypes.Contains(PayloadPcmu))
        {
            aLaw = false;
        }
        else if (audio.PayloadTypes.Contains(PayloadPcma))
        {
            aLaw = true;
        }

        if (aLaw is null)
        {
            return new SdpNegotiationResult(null, "the caller offers no G.711 (PCMU/PCMA)");
        }

        // Video is optional: an audio-only phone can still listen to a camera.
        var hasVideo = video is { Port: > 0 } && video.HasH264;

        return new SdpNegotiationResult(
            new NegotiatedMedia(
                address,
                audio.Port,
                hasVideo ? video!.Port : 0,
                aLaw.Value,
                hasVideo,
                cameraHasBackchannel),
            null);
    }

    // Our answer. Video is one-way by nature — a camera has no screen — so it is
    // always sendonly from our side, and audio is sendrecv only when the camera
    // actually has a speaker.
    public static string BuildAnswer(
        NegotiatedMedia media,
        string localAddress,
        int localAudioPort,
        int localVideoPort,
        string sessionName = "OpenIPC camera")
    {
        ArgumentNullException.ThrowIfNull(media);

        var payload = media.ALaw ? PayloadPcma : PayloadPcmu;
        var codec = media.ALaw ? "PCMA" : "PCMU";
        var sdp = new StringBuilder();

        sdp.Append("v=0\r\n");
        sdp.Append(CultureInfo.InvariantCulture, $"o=openipc 0 0 IN IP4 {localAddress}\r\n");
        sdp.Append(CultureInfo.InvariantCulture, $"s={sessionName}\r\n");
        sdp.Append(CultureInfo.InvariantCulture, $"c=IN IP4 {localAddress}\r\n");
        sdp.Append("t=0 0\r\n");

        sdp.Append(CultureInfo.InvariantCulture, $"m=audio {localAudioPort} RTP/AVP {payload}\r\n");
        sdp.Append(CultureInfo.InvariantCulture, $"a=rtpmap:{payload} {codec}/8000\r\n");
        sdp.Append(media.TalkSupported ? "a=sendrecv\r\n" : "a=sendonly\r\n");
        sdp.Append("a=ptime:20\r\n");

        if (media.HasVideo)
        {
            sdp.Append(CultureInfo.InvariantCulture, $"m=video {localVideoPort} RTP/AVP {PayloadH264}\r\n");
            sdp.Append(CultureInfo.InvariantCulture, $"a=rtpmap:{PayloadH264} H264/90000\r\n");
            // packetization-mode=1 is what every phone and every camera stream
            // we have met actually uses; saying so avoids a silent mismatch.
            sdp.Append(CultureInfo.InvariantCulture, $"a=fmtp:{PayloadH264} packetization-mode=1\r\n");
            sdp.Append("a=sendonly\r\n");
        }

        return sdp.ToString();
    }

    private static string? FindConnectionAddress(string sdp)
    {
        foreach (var line in Lines(sdp))
        {
            if (line.StartsWith("c=IN IP4 ", StringComparison.Ordinal))
            {
                // "c=IN IP4 192.168.1.50/127" — the TTL suffix is multicast only.
                return line[9..].Trim().Split('/')[0];
            }

            if (line.StartsWith("m=", StringComparison.Ordinal))
            {
                break; // session-level only; media-level is handled per stream
            }
        }

        return null;
    }

    private static MediaDescription? FindMedia(string sdp, string kind)
    {
        MediaDescription? current = null;

        foreach (var line in Lines(sdp))
        {
            if (line.StartsWith("m=", StringComparison.Ordinal))
            {
                if (current is not null)
                {
                    return current;
                }

                var parts = line[2..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 3 || !string.Equals(parts[0], kind, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var payloads = parts.Skip(3)
                    .Select(p => int.TryParse(p, CultureInfo.InvariantCulture, out var v) ? v : -1)
                    .Where(v => v >= 0)
                    .ToList();

                current = new MediaDescription(
                    int.TryParse(parts[1], CultureInfo.InvariantCulture, out var port) ? port : 0,
                    payloads);
                continue;
            }

            if (current is null)
            {
                continue;
            }

            if (line.StartsWith("c=IN IP4 ", StringComparison.Ordinal))
            {
                current.ConnectionAddress = line[9..].Trim().Split('/')[0];
            }
            else if (line.StartsWith("a=rtpmap:", StringComparison.Ordinal)
                     && line.Contains("H264", StringComparison.OrdinalIgnoreCase))
            {
                current.HasH264 = true;
            }
        }

        return current;
    }

    private static IEnumerable<string> Lines(string sdp) =>
        sdp.Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Length > 0);

    private sealed class MediaDescription(int port, IReadOnlyList<int> payloadTypes)
    {
        public int Port { get; } = port;

        public IReadOnlyList<int> PayloadTypes { get; } = payloadTypes;

        public string? ConnectionAddress { get; set; }

        public bool HasH264 { get; set; }
    }
}
