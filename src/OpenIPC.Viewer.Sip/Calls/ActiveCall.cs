using System;
using System.Threading.Tasks;
using OpenIPC.Viewer.Core.Video;

namespace OpenIPC.Viewer.Sip.Calls;

// One live call and everything it holds open. Teardown order matters: stop
// pulling the camera first, then the relay, then let go of the backchannel —
// the reverse leaves ffmpeg writing into a closed socket and logs noise that
// looks like a fault.
public sealed class ActiveCall : IAsyncDisposable
{
    public ActiveCall(
        string callId,
        string number,
        string remoteEndPoint,
        CameraMediaBridge bridge,
        AudioRelay relay,
        IAudioBackchannelSession? backchannel,
        int audioPort,
        int videoPort,
        DateTimeOffset startedAt)
    {
        CallId = callId;
        Number = number;
        RemoteEndPoint = remoteEndPoint;
        Bridge = bridge;
        Relay = relay;
        Backchannel = backchannel;
        AudioPort = audioPort;
        VideoPort = videoPort;
        StartedAt = startedAt;
    }

    public string CallId { get; }

    public string Number { get; }

    public string RemoteEndPoint { get; }

    public int AudioPort { get; }

    public int VideoPort { get; }

    public DateTimeOffset StartedAt { get; }

    public bool TalkActive => Backchannel is not null;

    private CameraMediaBridge Bridge { get; }

    private AudioRelay Relay { get; }

    private IAudioBackchannelSession? Backchannel { get; }

    public async ValueTask DisposeAsync()
    {
        await Bridge.DisposeAsync().ConfigureAwait(false);
        await Relay.DisposeAsync().ConfigureAwait(false);

        if (Backchannel is not null)
        {
            await Backchannel.DisposeAsync().ConfigureAwait(false);
        }
    }
}
