using System.Text.Json.Serialization;

namespace OpenIPC.Viewer.Sip.Numbering;

public enum SipTargetKind
{
    // The number rings a camera: the gateway answers on its behalf and bridges
    // its RTSP media into the call.
    Camera,

    // The number belongs to a person's phone/softphone, which registers to us.
    User,
}

// One line of the numbering plan. Cameras never authenticate (the gateway is
// their user agent, they don't know they have a number), so only user entries
// carry an Ha1 — and it is a digest hash, never a password: a stolen plan file
// must not hand over anything replayable outside this realm.
public sealed record SipExtensionEntry(
    [property: JsonPropertyName("number")] string Number,
    [property: JsonPropertyName("kind")] SipTargetKind Kind,
    [property: JsonPropertyName("target")] string Target,
    [property: JsonPropertyName("displayName")] string DisplayName,
    [property: JsonPropertyName("ha1")] string? Ha1 = null,
    [property: JsonPropertyName("enabled")] bool Enabled = true);
