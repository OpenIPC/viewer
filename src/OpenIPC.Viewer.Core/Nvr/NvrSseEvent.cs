using System;

namespace OpenIPC.Viewer.Core.Nvr;

/// <summary>Pixel-space bounding box from OpenIPC NVR SSE <c>detection</c> events.</summary>
public sealed record NvrBoundingBox(double X, double Y, double W, double H);

/// <summary>
/// One Server-Sent Event from <c>GET /api/v1/events/stream?token=&lt;jwt&gt;</c>.
/// </summary>
public sealed record NvrSseEvent(
    string EventType,
    string? EventId,
    string? CameraId,
    string? CameraName,
    string? ObjectClass,
    double? Confidence,
    NvrBoundingBox? Bbox,
    int? FrameWidth,
    int? FrameHeight,
    string? SnapshotUrl,
    bool? Online,
    string? Caption,
    DateTimeOffset? OccurredAt);
