using System;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using OpenIPC.Viewer.Core.Video;

namespace OpenIPC.Viewer.App.Controls;

public sealed partial class RtspVideoView : UserControl
{
    public static readonly StyledProperty<IVideoSession?> SessionProperty =
        AvaloniaProperty.Register<RtspVideoView, IVideoSession?>(nameof(Session));

    public IVideoSession? Session
    {
        get => GetValue(SessionProperty);
        set => SetValue(SessionProperty, value);
    }

    // Decoded frame size, 0 until the first frame. Lets zoom hosts fit the
    // letterboxed picture without the page's VM having to know it.
    public static readonly DirectProperty<RtspVideoView, int> FrameWidthProperty =
        AvaloniaProperty.RegisterDirect<RtspVideoView, int>(nameof(FrameWidth), o => o.FrameWidth);

    public static readonly DirectProperty<RtspVideoView, double> FrameAspectProperty =
        AvaloniaProperty.RegisterDirect<RtspVideoView, double>(nameof(FrameAspect), o => o.FrameAspect);

    private int _frameWidth;
    private double _frameAspect;

    public int FrameWidth { get => _frameWidth; private set => SetAndRaise(FrameWidthProperty, ref _frameWidth, value); }
    public double FrameAspect { get => _frameAspect; private set => SetAndRaise(FrameAspectProperty, ref _frameAspect, value); }

    private readonly VideoFrameCanvas _canvas;

    // Ping-pong double buffer: the UI thread copies the next decoded frame into
    // _back while the Skia render thread uploads/draws _front, then swaps them.
    // This avoids lock contention with the render thread and ensures every frame
    // presents a distinct WriteableBitmap reference to Avalonia/Skia without
    // triggering Image.Source's layout/measure pass.
    private WriteableBitmap? _front;
    private WriteableBitmap? _back;
    private IDisposable? _frameSub;
    private bool _isAttached;
    private int _subscriptionGen;

    // The bitmap the latest frame was copied into, for secondary views of the
    // same picture (the digital-zoom minimap). Read it on the UI thread only.
    public Bitmap? CurrentFrame => _front;

    // Raised on the UI thread after each frame lands in CurrentFrame.
    public event EventHandler? FrameRendered;

    public RtspVideoView()
    {
        InitializeComponent();
        var host = this.FindControl<Grid>("PART_Host")
                   ?? throw new InvalidOperationException("PART_Host missing");
        _canvas = new VideoFrameCanvas();
        host.Children.Add(_canvas);
    }

    static RtspVideoView()
    {
        SessionProperty.Changed.AddClassHandler<RtspVideoView>((view, _) => view.OnSessionChanged());
    }

    private void OnSessionChanged()
    {
        Unsubscribe();
        if (_isAttached)
            SubscribeIfAttached();
    }

    private void SubscribeIfAttached()
    {
        if (!_isAttached || _frameSub is not null || Session is not { } session)
            return;

        var gen = ++_subscriptionGen;
        _frameSub = session.Frames.Subscribe(frame => OnFrame(frame, gen));
    }

    private void Unsubscribe()
    {
        _subscriptionGen++;
        _frameSub?.Dispose();
        _frameSub = null;
    }

    // OnFrame fires on the decoder thread. We marshal to UI synchronously so the
    // frame's pooled buffer stays valid until the copy completes (see
    // FfmpegVideoSession comment in EmitFrame).
    private void OnFrame(VideoFrame frame, int generation)
    {
        try
        {
            Dispatcher.UIThread.Invoke(() =>
            {
                if (!_isAttached || generation != _subscriptionGen)
                    return;

                EnsureBitmaps(frame.Width, frame.Height);
                if (_back is null)
                    return;

                using (var locked = _back.Lock())
                {
                    Marshal.Copy(frame.Bgra, 0, locked.Address, frame.Stride * frame.Height);
                }

                (_front, _back) = (_back, _front);
                _canvas.Frame = _front;
                _canvas.InvalidateVisual();
                FrameRendered?.Invoke(this, EventArgs.Empty);
            });
        }
        catch (OperationCanceledException)
        {
            // UI dispatcher is shutting down while a decoder thread emits its final frame.
        }
    }

    private void EnsureBitmaps(int width, int height)
    {
        if (_front is not null && _back is not null
            && _front.PixelSize.Width == width && _front.PixelSize.Height == height)
            return;

        DisposeBitmaps();

        var size = new PixelSize(width, height);
        var dpi = new Vector(96, 96);
        _front = new WriteableBitmap(size, dpi, PixelFormat.Bgra8888, AlphaFormat.Premul);
        _back = new WriteableBitmap(size, dpi, PixelFormat.Bgra8888, AlphaFormat.Premul);
        FrameWidth = width;
        FrameAspect = height > 0 ? (double)width / height : 0;
    }

    private void DisposeBitmaps()
    {
        _canvas.Frame = null;
        _front?.Dispose();
        _front = null;
        _back?.Dispose();
        _back = null;
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _isAttached = true;
        SubscribeIfAttached();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _isAttached = false;
        Unsubscribe();
        DisposeBitmaps();
        base.OnDetachedFromVisualTree(e);
    }

    private sealed class VideoFrameCanvas : Control
    {
        public WriteableBitmap? Frame { get; set; }

        public override void Render(DrawingContext context)
        {
            var frame = Frame;
            if (frame is null)
                return;

            var bounds = Bounds;
            var srcSize = frame.Size;
            if (bounds.Width <= 0 || bounds.Height <= 0 || srcSize.Width <= 0 || srcSize.Height <= 0)
                return;

            // Uniform fit (matches Image Stretch="Uniform" StretchDirection="Both").
            var scale = Math.Min(bounds.Width / srcSize.Width, bounds.Height / srcSize.Height);
            var dstW = srcSize.Width * scale;
            var dstH = srcSize.Height * scale;
            var dstX = (bounds.Width - dstW) * 0.5;
            var dstY = (bounds.Height - dstH) * 0.5;

            context.DrawImage(
                frame,
                new Rect(0, 0, srcSize.Width, srcSize.Height),
                new Rect(dstX, dstY, dstW, dstH));
        }
    }
}
