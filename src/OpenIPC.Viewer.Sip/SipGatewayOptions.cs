namespace OpenIPC.Viewer.Sip;

// Read from the host configuration section "Plugins:openipc.sip". Defaults are
// the ones a LAN install wants; the plugin ships disabled entirely, so nothing
// listens until somebody turns it on.
public sealed class SipGatewayOptions
{
    public int Port { get; set; } = 5060;

    // Bind address for the SIP transports. Loopback would make the gateway
    // useless (phones live elsewhere on the LAN), so any-address is the default —
    // the on/off switch is the security boundary here, not the bind address.
    public string BindAddress { get; set; } = "0.0.0.0";

    public bool EnableUdp { get; set; } = true;

    // TCP matters for SIP messages that outgrow a datagram — an INVITE carrying
    // video SDP with a long fmtp line gets close.
    public bool EnableTcp { get; set; } = true;

    // Digest realm. Shows up in every phone's account dialog, so keep it stable:
    // changing it invalidates every stored HA1 (see NumberingPlan).
    public string Realm { get; set; } = "openipc";

    // Registration expiry window we are willing to grant, in seconds.
    public int MinExpirySeconds { get; set; } = 60;

    public int MaxExpirySeconds { get; set; } = 3600;

    // How long an issued nonce stays usable.
    public int NonceLifetimeSeconds { get; set; } = 300;

    // Failed REGISTER attempts before an extension is locked out. A registrar is
    // a door: without this, an open 5060 is a password oracle.
    public int MaxFailedAuthAttempts { get; set; } = 5;

    public int LockoutMinutes { get; set; } = 15;

    // --- Calls (slice B) ---

    // Transcoding audio and relaying video costs CPU per call; refusing the
    // fifth call with "486 Busy" beats degrading the four already up.
    public int MaxConcurrentCalls { get; set; } = 4;

    // UDP range the gateway allocates RTP ports from. Even ports only, RTP
    // convention; keep it out of the ephemeral range so a firewall rule is
    // writable.
    public int RtpPortStart { get; set; } = 20000;

    public int RtpPortEnd { get; set; } = 20100;

    // ffmpeg for the media bridge. Empty → the bundled binary next to the app,
    // then PATH, exactly like the recorder resolves it.
    public string? FfmpegPath { get; set; }

    // How long we ring before giving up on a call nobody answers. Cameras answer
    // immediately, so this only bites when the media bridge is slow to come up.
    public int AnswerTimeoutSeconds { get; set; } = 30;

    // Prefer the camera's sub-stream for calls: a phone screen is small, and
    // the sub-stream is far more likely to be H.264 rather than H.265.
    public bool PreferSubStream { get; set; } = true;
}
