using System;
using System.Threading;
using OpenIPC.Viewer.Core.Entities;
using OpenIPC.Viewer.Core.Events;

namespace OpenIPC.Viewer.Core.Nvr;

/// <summary>
/// Bridges OpenIPC NVR SSE detection/audio events from <see cref="INvrEventHub"/> into
/// <see cref="EventIngestionService"/> so server-side AI alerts flow into the Events
/// timeline and <see cref="Notifications.NotificationCoordinator"/> automatically.
/// </summary>
public sealed class NvrMotionEventSource : IMotionEventSource
{
    private readonly INvrEventHub _hub;

    public NvrMotionEventSource(INvrEventHub hub) => _hub = hub;

    public string Name => "openipc-nvr";

    public IDisposable Watch(CameraId cameraId, IObserver<MotionTick> observer, CancellationToken ct)
    {
        void Handler(MotionTick tick)
        {
            if (tick.CameraId == cameraId)
                observer.OnNext(tick);
        }

        _hub.MotionTickReceived += Handler;
        var reg = ct.Register(() => _hub.MotionTickReceived -= Handler);
        return new Unsubscriber(() =>
        {
            reg.Dispose();
            _hub.MotionTickReceived -= Handler;
        });
    }

    private sealed class Unsubscriber : IDisposable
    {
        private Action? _dispose;
        public Unsubscriber(Action dispose) => _dispose = dispose;
        public void Dispose() => Interlocked.Exchange(ref _dispose, null)?.Invoke();
    }
}
