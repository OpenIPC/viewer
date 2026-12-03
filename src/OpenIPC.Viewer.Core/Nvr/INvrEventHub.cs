using System;
using System.Collections.Generic;
using OpenIPC.Viewer.Core.Analytics;
using OpenIPC.Viewer.Core.Entities;
using OpenIPC.Viewer.Core.Events;

namespace OpenIPC.Viewer.Core.Nvr;

/// <summary>
/// Process-wide subscriber to OpenIPC NVR's SSE event stream (<c>/api/v1/events/stream</c>).
/// Fans out server-side AI detections to live video overlays, feeds motion/detection ticks
/// into <see cref="EventIngestionService"/>, and forwards stream online/offline changes
/// to <see cref="Status.CameraStatusRegistry"/>.
/// </summary>
public interface INvrEventHub
{
    /// <summary>
    /// Fires when server-side bounding boxes arrive for a camera, and again with an empty
    /// list once the overlay TTL expires so tiles do not hold stale boxes.
    /// </summary>
    event Action<CameraId, IReadOnlyList<Detection>>? DetectionsUpdated;

    /// <summary>Fires when an NVR <c>detection</c> or <c>audio</c> event arrives.</summary>
    event Action<MotionTick>? MotionTickReceived;

    /// <summary>Starts the background SSE listener. Idempotent.</summary>
    void Start();

    /// <summary>
    /// Restarts the SSE connection (called after connecting, disconnecting, or syncing NVR
    /// so new credentials and camera bindings take effect immediately).
    /// </summary>
    void Restart();
}
