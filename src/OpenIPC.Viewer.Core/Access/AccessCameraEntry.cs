using System;
using OpenIPC.Viewer.Core.Entities;

namespace OpenIPC.Viewer.Core.Access;

// A camera definition carried inside the .ovac file. The access config is
// SELF-CONTAINED: deploying one master file to all 8 machines must be enough to
// show the cameras, so the file carries the connection details itself rather
// than ACL-ing over a pre-seeded local DB. This mirrors the streaming-relevant
// subset of Entities.Camera; the RTSP credentials are NOT here — they're stored
// AES-GCM-encrypted in the envelope and resolved on demand once a user has
// authenticated (IAccessConfigService.GetCredentialsAsync).
public sealed record AccessCameraEntry(
    CameraId Id,
    string Name,
    string Host,
    int? OnvifPort,
    int HttpPort,
    Uri RtspMainUri,
    Uri? RtspSubUri,
    bool OnvifEnabled,
    bool HasPtz,
    bool IsMajestic,
    int? SshPort,
    bool HasAudioIn,
    bool HasAudioOut,
    int SortOrder);
