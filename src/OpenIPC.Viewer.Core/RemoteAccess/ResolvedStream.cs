using System;

namespace OpenIPC.Viewer.Core.RemoteAccess;

/// <summary>
/// The playable stream a provider/router resolved for a camera, plus which path
/// it took. <paramref name="StreamUri"/> is what the video engine plays (RTSP for
/// LAN and the MVP relay; a WebRTC URL is a later upgrade). <paramref name="ExpiresAt"/>
/// is set for relay streams (token TTL ≤ 60s) and null for LAN.
/// </summary>
public sealed record ResolvedStream(Uri StreamUri, RemoteAccessPath Path, DateTimeOffset? ExpiresAt);
