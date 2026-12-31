using System;
using System.Runtime.InteropServices;
using System.Threading;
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

    // Staging double-buffer between the decoder thread and the UI thread.
    // The decoder copies each frame into _stagingBuffer and posts at most one
    // Background-priority UI callback; superseded frames overwrite the staging
    // buffer instead of piling up in the Avalonia dispatcher queue and starving
    // user input (especially on Linux/X11).
    private readonly object _stagingLock = new();
    private byte[]? _stagingBuffer;
    private byte[]? _uiCopyBuffer;
    private int _stagingWidth;
    private int _stagingHeight;
    private int _stagingStride;
    private int _stagingGen;
    private bool _hasStagingFrame;
    private int _presentScheduled;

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

        var gen = Interlocked.Increment(ref _subscriptionGen);
        _frameSub = session.Frames.Subscribe(frame => OnFrame(frame, gen));
    }

    private void Unsubscribe()
    {
        Interlocked.Increment(ref _subscriptionGen);
        _frameSub?.Dispose();
        _frameSub = null;
        lock (_stagingLock)
        {
            _hasStagingFrame = false;
        }
    }

    // OnFrame fires on the decoder thread. Copy out of the pooled frame buffer
    // here so the decoder never blocks on Dispatcher.UIThread.Invoke, and
    // coalesce presentation at Background priority so input events always win.
    private void OnFrame(VideoFrame frame, int generation)
    {
        var byteCount = frame.Stride * frame.Height;
        if (byteCount <= 0 || frame.Width <= 0 || frame.Height <= 0)
            return;

        if (Volatile.Read(ref _subscriptionGen) != generation)
            return;

        lock (_stagingLock)
        {
            if (Volatile.Read(ref _subscriptionGen) != generation)
                return;

            if (_stagingBuffer is null || _stagingBuffer.Length < byteCount)
                _stagingBuffer = new byte[byteCount];

            Buffer.BlockCopy(frame.Bgra, 0, _stagingBuffer, 0, byteCount);
            _stagingWidth = frame.Width;
            _stagingHeight = frame.Height;
            _stagingStride = frame.Stride;
            _stagingGen = generation;
            _hasStagingFrame = true;
        }

        if (Interlocked.Exchange(ref _presentScheduled, 1) == 0)
        {
            Dispatcher.UIThread.Post(PresentLatestFrame, DispatcherPriority.Background);
        }
    }

    private void PresentLatestFrame()
    {
        // Clear the flag before taking _stagingLock so any frame arriving after
        // we release the lock is guaranteed to schedule another present.
        Interlocked.Exchange(ref _presentScheduled, 0);

        if (!_isAttached)
            return;

        int width;
        int height;
        int stride;
        int generation;
        byte[]? pixels;

        lock (_stagingLock)
        {
            if (!_hasStagingFrame || _stagingBuffer is null)
                return;

            if (_stagingGen != Volatile.Read(ref _subscriptionGen))
            {
                _hasStagingFrame = false;
                return;
            }

            (_stagingBuffer, _uiCopyBuffer) = (_uiCopyBuffer, _stagingBuffer);
            pixels = _uiCopyBuffer;
            width = _stagingWidth;
            height = _stagingHeight;
            stride = _stagingStride;
            generation = _stagingGen;
            _hasStagingFrame = false;
        }

        if (pixels is null || !_isAttached || generation != Volatile.Read(ref _subscriptionGen))
            return;

        EnsureBitmaps(width, height);
        if (_back is null)
            return;

        using (var locked = _back.Lock())
        {
            Marshal.Copy(pixels, 0, locked.Address, stride * height);
        }

        (_front, _back) = (_back, _front);
        _canvas.Frame = _front;
        _canvas.InvalidateVisual();
        FrameRendered?.Invoke(this, EventArgs.Empty);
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
        lock (_stagingLock)
        {
            _stagingBuffer = null;
            _uiCopyBuffer = null;
            _hasStagingFrame = false;
        }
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
