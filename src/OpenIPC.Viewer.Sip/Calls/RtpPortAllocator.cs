using System;
using System.Collections.Generic;

namespace OpenIPC.Viewer.Sip.Calls;

// Hands out even RTP ports from the configured range. Even because RTCP
// conventionally lives on port+1, and phones do send RTCP whether or not we
// listen to it.
public sealed class RtpPortAllocator
{
    private readonly int _start;
    private readonly int _end;
    private readonly object _gate = new();
    private readonly HashSet<int> _inUse = new();
    private int _cursor;

    public RtpPortAllocator(int start, int end)
    {
        if (end <= start)
        {
            throw new ArgumentException($"RTP port range {start}-{end} is empty", nameof(end));
        }

        _start = start % 2 == 0 ? start : start + 1;
        _end = end;
        _cursor = _start;
    }

    public bool TryAllocate(out int port)
    {
        lock (_gate)
        {
            for (var offset = 0; offset <= (_end - _start) / 2; offset++)
            {
                var candidate = _start + (((_cursor - _start) / 2 + offset) % Math.Max(1, (_end - _start) / 2) * 2);
                if (_inUse.Add(candidate))
                {
                    // Walk forward between calls: reusing a port immediately
                    // after hangup invites stray RTP from the previous call.
                    _cursor = candidate + 2 > _end ? _start : candidate + 2;
                    port = candidate;
                    return true;
                }
            }
        }

        port = 0;
        return false;
    }

    public void Release(int port)
    {
        lock (_gate)
        {
            _inUse.Remove(port);
        }
    }
}
