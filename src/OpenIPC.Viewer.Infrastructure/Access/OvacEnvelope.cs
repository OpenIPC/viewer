using System;
using System.Collections.Generic;

namespace OpenIPC.Viewer.Infrastructure.Access;

// On-disk JSON shape of an .ovac file. Kept separate from the Core domain
// records so the wire format can evolve (Version bump) without touching the
// abstractions ViewModels see. Binary fields are base64 strings.
//
// What's encrypted: the file master key wraps (Admin + each user's Wrap) and
// each camera's Credentials blob. What's plaintext: camera metadata (name/host/
// ports) and the user roster (id/display name/permissions/subset) — the login
// screen needs the roster before any password, and topology is the same threat
// tier as the secrets store (protected against drive-by reads, not topology
// disclosure).
internal sealed class OvacEnvelope
{
    public const string FormatMarker = "openipc-access";
    public const int CurrentVersion = 1;

    public string Format { get; set; } = FormatMarker;
    public int Version { get; set; } = CurrentVersion;
    public int Iterations { get; set; } = AccessConfigCrypto.DefaultIterations;

    // FMK wrapped under the administrator password.
    public OvacWrap Admin { get; set; } = new();

    public List<OvacUser> Users { get; set; } = new();
    public List<OvacCamera> Cameras { get; set; } = new();
}

// An AES-GCM wrap of the 32-byte file master key under one principal's
// password. Salt is per-principal so identical passwords don't collide.
internal sealed class OvacWrap
{
    public string Salt { get; set; } = "";
    public string Nonce { get; set; } = "";
    public string Cipher { get; set; } = "";
    public string Tag { get; set; } = "";
}

internal sealed class OvacUser
{
    public string Id { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public int Permissions { get; set; }
    public List<string> Cameras { get; set; } = new();
    public OvacWrap Wrap { get; set; } = new();
}

internal sealed class OvacCamera
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Host { get; set; } = "";
    public int? OnvifPort { get; set; }
    public int HttpPort { get; set; }
    public string RtspMain { get; set; } = "";
    public string? RtspSub { get; set; }
    public bool OnvifEnabled { get; set; }
    public bool HasPtz { get; set; }
    public bool IsMajestic { get; set; }
    public int? SshPort { get; set; }
    public bool HasAudioIn { get; set; }
    public bool HasAudioOut { get; set; }
    public int SortOrder { get; set; }

    // AES-GCM(FMK) of "username\0password". Null when the camera has no creds.
    public OvacEncBlob? Credentials { get; set; }
}

internal sealed class OvacEncBlob
{
    public string Nonce { get; set; } = "";
    public string Cipher { get; set; } = "";
    public string Tag { get; set; } = "";
}
