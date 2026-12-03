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
    public const string RecordingPrefix = "nvr-rec://";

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

    public static string FormatRecording(string nvrRecordingId) => RecordingPrefix + nvrRecordingId;

    public static bool TryParseRecording(string? filePath, out string nvrRecordingId)
    {
        if (!string.IsNullOrEmpty(filePath)
            && filePath!.StartsWith(RecordingPrefix, StringComparison.Ordinal)
            && filePath.Length > RecordingPrefix.Length)
        {
            nvrRecordingId = filePath.Substring(RecordingPrefix.Length);
            return true;
        }

        nvrRecordingId = string.Empty;
        return false;
    }
}
