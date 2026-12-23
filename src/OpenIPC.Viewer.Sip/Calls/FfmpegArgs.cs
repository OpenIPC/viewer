using System;
using System.Globalization;

namespace OpenIPC.Viewer.Sip.Calls;

// Builds the two ffmpeg command lines that carry a call's media. Pure string
// work, kept separate so the arguments can be asserted in tests instead of
// discovered on a customer's server.
//
// Two processes rather than one on purpose: plenty of OpenIPC cameras have no
// microphone, and a single process with a missing audio mapping fails outright,
// taking the video with it. Split, the audio leg simply dies alone and the
// caller still sees the picture.
public static class FfmpegArgs
{
    // Video: straight copy of the camera's H.264 into RTP. No transcode — that
    // is the whole reason a $20 camera can serve a video call at all.
    public static string BuildVideo(string rtspUrl, string remoteAddress, int remotePort, int localPort) =>
        string.Create(CultureInfo.InvariantCulture,
            $"{CommonInput(rtspUrl)} -map 0:v:0 -an -c:v copy " +
            // dump_extra re-inserts SPS/PPS ahead of every keyframe: phones that
            // join mid-stream otherwise show nothing until the camera happens to
            // resend its parameter sets.
            $"-bsf:v dump_extra -payload_type {SdpNegotiator.PayloadH264} " +
            $"-f rtp \"rtp://{remoteAddress}:{remotePort}?localrtpport={localPort}&pkt_size=1200\"");

    // Audio: whatever the camera speaks (AAC, Opus, G.711…) down to the G.711
    // flavour the caller asked for. Sent to our own relay on loopback, not to
    // the phone directly, so the relay can own the public port and use it for
    // both directions — symmetric RTP is what NAT and most phones expect.
    public static string BuildAudio(string rtspUrl, int relayPort, bool aLaw)
    {
        var codec = aLaw ? "pcm_alaw" : "pcm_mulaw";
        var payload = aLaw ? SdpNegotiator.PayloadPcma : SdpNegotiator.PayloadPcmu;

        return string.Create(CultureInfo.InvariantCulture,
            $"{CommonInput(rtspUrl)} -map 0:a:0 -vn -c:a {codec} -ar 8000 -ac 1 " +
            $"-payload_type {payload} -f rtp \"rtp://127.0.0.1:{relayPort}?pkt_size=172\"");
    }

    private static string CommonInput(string rtspUrl) =>
        // TCP interleaving: a call is a long-lived pull from a device that is
        // often a Wi-Fi hop away, and UDP RTSP loses packets exactly there.
        // -timeout (microseconds) keeps a dead camera from wedging the process
        // forever — it is the current name; the -stimeout this was first written
        // with was removed in ffmpeg 7 and makes the command fail to even parse.
        string.Create(CultureInfo.InvariantCulture,
            $"-hide_banner -loglevel warning -nostdin -rtsp_transport tcp -timeout 5000000 -i \"{rtspUrl}\"");

    // Credentials go in the URL like everywhere else in this codebase; escaping
    // matters because camera passwords routinely contain '@' and ':'.
    public static string BuildRtspUrl(Uri rtsp, string? username, string? password)
    {
        ArgumentNullException.ThrowIfNull(rtsp);

        if (string.IsNullOrEmpty(username) || !string.IsNullOrEmpty(rtsp.UserInfo))
        {
            return rtsp.ToString();
        }

        var builder = new UriBuilder(rtsp)
        {
            UserName = Uri.EscapeDataString(username),
            Password = Uri.EscapeDataString(password ?? string.Empty),
        };
        return builder.Uri.ToString();
    }
}
