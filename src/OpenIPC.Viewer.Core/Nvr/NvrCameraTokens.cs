using System;

namespace OpenIPC.Viewer.Core.Nvr;

/// <summary>
/// Encodes and parses the synthetic <c>OnvifProfileToken</c> assigned to cameras
/// imported from OpenIPC NVR (<c>nvr:&lt;uuid&gt;</c>), allowing synchronous routing
/// of snapshots/previews and PTZ commands without extra secret lookups.
/// </summary>
public static class NvrCameraTokens
{
    public const string Prefix = "nvr:";

    public static string Format(string nvrCameraId) => Prefix + nvrCameraId;

    public static bool TryParse(string? profileToken, out string nvrCameraId)
    {
        if (!string.IsNullOrEmpty(profileToken)
            && profileToken!.StartsWith(Prefix, StringComparison.Ordinal)
            && profileToken.Length > Prefix.Length)
        {
            nvrCameraId = profileToken.Substring(Prefix.Length);
            return true;
        }

        nvrCameraId = string.Empty;
        return false;
    }
}
