using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Reactive.Subjects;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using FFmpeg.AutoGen.Abstractions;
using Microsoft.Extensions.Logging;
using OpenIPC.Viewer.Core.Entities;
using OpenIPC.Viewer.Core.Video;
using SkiaSharp;

namespace OpenIPC.Viewer.Video.Pipeline;

internal sealed class FfmpegVideoSession : IVideoSession
{
    private readonly VideoSessionOptions _options;
    private readonly IHwDecoderFactory? _hwFactory;
    private readonly ILogger<FfmpegVideoSession> _logger;

    private readonly Subject<VideoFrame> _frames = new();
    private readonly Subject<AudioFrame> _audioFrames = new();
    private readonly Subject<SessionState> _stateChanged = new();
    private readonly Subject<SessionTelemetry> _telemetry = new();

    private readonly object _stateLock = new();
    private readonly object _snapshotLock = new();

    private Thread? _thread;
    private CancellationTokenSource? _cts;
    private SessionState _state = SessionState.Idle;
    private string? _lastError;

    // Smart Pause gate (Phase 12.1). Signaled = decoding; reset = the Run loop
    // parks before av_read_frame so a hidden tile burns no CPU. The native
    // context stays alive for an instant resume.
    private readonly ManualResetEventSlim _decodeGate = new(true);
    private volatile bool _paused;

    // Audio decode toggle (Phase 17). Read by the decode loop, which lazily sets
    // up / tears down the audio decoder when this flips. Initialized from options
    // so the single-camera page (EnableAudio=true) starts with audio ready.
    private volatile bool _audioEnabled;

    // Wall-clock budgets for each blocking libavformat call, enforced by the
    // interrupt callback. The socket timeout alone doesn't bound a camera that
    // accepts the TCP connection and then never answers (or trickles bytes), so
    // without these avformat_open_input could block forever and the tile sat on
    // "Connecting…" until an app restart (issue #77).
    private const long ConnectBudgetMs = 15_000;
    private const long ReadBudgetMs = 10_000;
    private const long CloseBudgetMs = 1_000;
    // Environment.TickCount64 deadline for the call in flight — monotonic, so an
    // NTP clock step during a long run can't stretch or skip it.
    private long _ioDeadlineMs = long.MaxValue;
    // Set by DisposeAsync: aborts whatever FFmpeg call is blocking right now.
    private volatile bool _abortIo;
    // Rooted so the unmanaged function pointer stays valid for the demuxer's life.
    private AVIOInterruptCB_callback? _interruptDelegate;

    private int _framesDecoded;
    private DateTime _lastFpsTick;
    private int _framesSinceFpsTick;
    private long _bytesSinceFpsTick;
    private string? _codecName;
    private int _width;
    private int _height;

    // Held for the lifetime of the codec context to keep the unmanaged
    // function pointer alive — FFmpeg invokes it via the AVCodecContext.
    private AVCodecContext_get_format? _getFormatDelegate;
    private AVPixelFormat _selectedHwPixFmt = AVPixelFormat.AV_PIX_FMT_NONE;

    // How long HW decode may keep failing (send/receive/transfer errors, no
    // frame out) before the session gives up on HW and reconnects in software.
    // Time-based, not a count: a 1 fps camera and a 30 fps one get the same
    // grace for the next keyframe, and both trip well inside the reconnect
    // watchdog's 5s no-frame window, which would otherwise retry HW.
    private const long HwFallbackAfterMs = 2_500;
    // Streams whose HW decode broke during this run. Static because every
    // reconnect builds a new session; keyed without credentials. 2.5s of
    // nothing but errors means HW can't handle this stream, not a blip.
    private static readonly ConcurrentDictionary<string, byte> HwFailedStreams = new();
    private string HwStreamKey => _options.RtspUri.GetComponents(UriComponents.HttpRequestUrl, UriFormat.UriEscaped);

    // Snapshot of the most recently decoded frame, kept around for SnapshotAsync.
    private byte[]? _snapshotBgra;
    private int _snapshotWidth;
    private int _snapshotHeight;
    private int _snapshotStride;

    public FfmpegVideoSession(VideoSessionOptions options, IHwDecoderFactory? hwFactory, ILogger<FfmpegVideoSession> logger)
    {
        _options = options;
        _hwFactory = hwFactory;
        _logger = logger;
        _audioEnabled = options.EnableAudio;
    }

    public void SetAudioEnabled(bool enabled) => _audioEnabled = enabled;

    public SessionState State
    {
        get { lock (_stateLock) return _state; }
    }

    public string? LastError
    {
        get { lock (_stateLock) return _lastError; }
    }

    public IObservable<VideoFrame> Frames => _frames;
    public IObservable<AudioFrame> AudioFrames => _audioFrames;
    public IObservable<SessionState> StateChanged => _stateChanged;
    public IObservable<SessionTelemetry> Telemetry => _telemetry;

    public Task StartAsync(CancellationToken ct)
    {
        if (_thread is not null)
            throw new InvalidOperationException("Session already started");

        FfmpegRuntime.EnsureInitialized();
        SetState(SessionState.Connecting);

        _cts = new CancellationTokenSource();
        _thread = new Thread(Run)
        {
            IsBackground = true,
            Priority = ThreadPriority.AboveNormal,
            Name = $"rtsp-{_options.RtspUri.Host}",
        };
        _thread.Start();
        return Task.CompletedTask;
    }

    public Task<byte[]> SnapshotAsync(SnapshotFormat format, CancellationToken ct)
    {
        byte[]? bgra;
        int w, h, stride;
        lock (_snapshotLock)
        {
            // No frame decoded yet (still connecting). Return empty rather than
            // throw — callers poll this while a fresh stream warms up, and an
            // exception per poll floods the debugger and is pure control flow.
            if (_snapshotBgra is null)
                return Task.FromResult(Array.Empty<byte>());
            bgra = (byte[])_snapshotBgra.Clone();
            w = _snapshotWidth;
            h = _snapshotHeight;
            stride = _snapshotStride;
        }

        using var bitmap = new SKBitmap(new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Premul));
        Marshal.Copy(bgra, 0, bitmap.GetPixels(), stride * h);

        using var image = SKImage.FromBitmap(bitmap);
        var skFormat = format == SnapshotFormat.Png ? SKEncodedImageFormat.Png : SKEncodedImageFormat.Jpeg;
        using var data = image.Encode(skFormat, quality: 92);
        return Task.FromResult(data.ToArray());
    }

    public void PauseDecode()
    {
        if (_thread is null || _paused) return;
        _paused = true;
        _decodeGate.Reset();
        SetState(SessionState.Paused);
    }

    public void Resume()
    {
        if (_thread is null || !_paused) return;
        _paused = false;
        _decodeGate.Set();
        SetState(SessionState.Playing);
    }

    public async ValueTask DisposeAsync()
    {
        _abortIo = true;
        _cts?.Cancel();
        // Unblock the decode gate so a paused thread observes cancellation and
        // exits instead of parking forever.
        _decodeGate.Set();
        if (_thread is { IsAlive: true })
        {
            await Task.Run(() => _thread.Join(TimeSpan.FromSeconds(2))).ConfigureAwait(false);
        }
        _frames.OnCompleted();
        _audioFrames.OnCompleted();
        _stateChanged.OnCompleted();
        _telemetry.OnCompleted();
        _cts?.Dispose();
        _decodeGate.Dispose();
    }

    private void Run()
    {
        // A pass that gives up on HW decode (#94) is retried once on a fresh
        // RTSP session inside this same session, so one-shot callers without
        // the reconnect wrapper (connect check, snapshot) get the software
        // fallback too. The stream is in HwFailedStreams by then, so the
        // second pass decodes in software and can't ask for another retry.
        if (!RunOnce()) return;
        if (_cts!.IsCancellationRequested)
        {
            SetState(SessionState.Idle);
            return;
        }
        SetState(SessionState.Connecting);
        if (RunOnce()) SetState(SessionState.Idle);
    }

    // One RTSP session from open to close. Returns true when it stopped to be
    // retried in software; otherwise it has already reported Idle or Failed.
    private unsafe bool RunOnce()
    {
        AVFormatContext* fmtCtx = null;
        AVCodecContext* codecCtx = null;
        AVFrame* frame = null;
        AVFrame* swFrame = null;
        AVPacket* packet = null;
        SwsContext* sws = null;
        AVDictionary* opts = null;
        AVBufferRef* hwDeviceCtx = null;
        FfmpegAudioDecoder? audio = null;
        var videoStreamIndex = -1;
        var audioProbedNoTrack = false;
        var swsSrcPixFmt = AVPixelFormat.AV_PIX_FMT_NONE;
        var hwActive = false;
        var hwErrors = 0;
        var lastFrameMs = 0L;
        var retryInSoftware = false;

        try
        {
            BuildOpts(&opts);
            fmtCtx = ffmpeg.avformat_alloc_context();
            // Wire the interrupt callback before open so the budget and Dispose
            // cover the connect/handshake too, not just the read loop.
            _interruptDelegate = OnInterrupt;
            fmtCtx->interrupt_callback = new AVIOInterruptCB
            {
                callback = new AVIOInterruptCB_callback_func
                {
                    Pointer = Marshal.GetFunctionPointerForDelegate(_interruptDelegate),
                },
                opaque = null,
            };
            var url = BuildUrlWithCredentials(_options.RtspUri, _options.Credentials);

            ArmIoDeadline(ConnectBudgetMs);
            FfmpegRuntime.ClearLastNativeError();
            var ret = ffmpeg.avformat_open_input(&fmtCtx, url, null, &opts);
            ThrowIfIoError(ret, "avformat_open_input", ConnectBudgetMs);

            ArmIoDeadline(ConnectBudgetMs);
            ret = ffmpeg.avformat_find_stream_info(fmtCtx, null);
            ThrowIfIoError(ret, "avformat_find_stream_info", ConnectBudgetMs);

            for (var i = 0; i < (int)fmtCtx->nb_streams; i++)
            {
                if (fmtCtx->streams[i]->codecpar->codec_type == AVMediaType.AVMEDIA_TYPE_VIDEO)
                {
                    videoStreamIndex = i;
                    break;
                }
            }
            if (videoStreamIndex < 0)
                throw new InvalidOperationException("No video stream in input");

            var codecpar = fmtCtx->streams[videoStreamIndex]->codecpar;
            var codec = ffmpeg.avcodec_find_decoder(codecpar->codec_id);
            if (codec == null)
                throw new InvalidOperationException($"No decoder available for codec id {codecpar->codec_id}");

            // HW accel decision: pure policy in Resolve, native wiring in
            // OpenDecoder. Any failure there logs and continues with software
            // decode. A stream that already broke the HW decoder in this run
            // goes straight to software, so a reconnect doesn't repeat it.
            var resolved = HwAccelSelector.Resolve(_options.HwAccel, _hwFactory, _logger);
            if (resolved != HwAccelHint.None && HwFailedStreams.ContainsKey(HwStreamKey))
            {
                _logger.LogInformation("HW decode skipped for {Host}: it failed on this stream earlier", _options.RtspUri.Host);
                resolved = HwAccelHint.None;
            }
            hwActive = OpenDecoder(&codecCtx, &hwDeviceCtx, codecpar, codec, resolved);

            packet = ffmpeg.av_packet_alloc();
            frame = ffmpeg.av_frame_alloc();
            if (hwActive) swFrame = ffmpeg.av_frame_alloc();

            SetState(SessionState.Playing);
            _lastFpsTick = DateTime.UtcNow;
            lastFrameMs = Environment.TickCount64;

            var ct = _cts!.Token;
            while (!ct.IsCancellationRequested)
            {
                // Smart Pause: park here (no av_read_frame, no decode) while the
                // tile is hidden. Cancellation during pause throws and unwinds to
                // the clean Idle exit below.
                if (_paused)
                {
                    try { _decodeGate.Wait(ct); }
                    catch (OperationCanceledException) { break; }
                    // Time parked isn't time HW spent failing.
                    lastFrameMs = Environment.TickCount64;
                }

                // Lazily spin the audio decoder up/down to track SetAudioEnabled.
                // Done on the decode thread only, so audioCtx/swr are never raced.
                // A camera with no audio track is probed once and left alone.
                if (_audioEnabled && audio is null && !audioProbedNoTrack)
                {
                    audio = FfmpegAudioDecoder.TryOpen(fmtCtx, _logger);
                    if (audio is null)
                    {
                        audioProbedNoTrack = true;
                        _logger.LogInformation("No audio track for {Host}", _options.RtspUri.Host);
                    }
                }
                else if (!_audioEnabled && audio is not null)
                {
                    audio.Dispose();
                    audio = null;
                    audioProbedNoTrack = false; // a later re-enable should retry setup
                }

                ArmIoDeadline(ReadBudgetMs);
                ret = ffmpeg.av_read_frame(fmtCtx, packet);
                if (ret < 0)
                {
                    if (ret == ffmpeg.AVERROR_EOF)
                    {
                        _logger.LogInformation("RTSP stream EOF");
                        break;
                    }
                    _logger.LogWarning("av_read_frame failed: {Err}", FfmpegError.Describe(ret));
                    break;
                }

                if (audio is not null && packet->stream_index == audio.StreamIndex)
                {
                    audio.Decode(packet, _audioFrames.OnNext, ct);
                    ffmpeg.av_packet_unref(packet);
                    continue;
                }

                if (packet->stream_index != videoStreamIndex)
                {
                    ffmpeg.av_packet_unref(packet);
                    continue;
                }

                // Demux-level byte count → video bitrate in MaybePublishTelemetry.
                Interlocked.Add(ref _bytesSinceFpsTick, packet->size);

                // The HW decoder can open fine and then reject every frame —
                // VideoToolbox does this on HEVC when a reference picture is
                // missing (#94). Once it has failed for HwFallbackAfterMs
                // without a frame, mark the stream and close this RTSP session
                // so Run reopens it in software. Swapping decoders in place
                // doesn't work — the new decoder starts mid-stream, and on
                // cameras whose frames keep referencing the keyframe sent at
                // session start it never sees that keyframe and draws grey.
                var sinceFrameMs = Environment.TickCount64 - lastFrameMs;
                if (hwActive && hwErrors > 0 && sinceFrameMs >= HwFallbackAfterMs)
                {
                    _logger.LogWarning("HW decode failed {Count} times over {Ms} ms on {Host}; reopening with software decode",
                        hwErrors, sinceFrameMs, _options.RtspUri.Host);
                    HwFailedStreams.TryAdd(HwStreamKey, 0);
                    ffmpeg.av_packet_unref(packet);
                    retryInSoftware = true;
                    break;
                }

                ret = ffmpeg.avcodec_send_packet(codecCtx, packet);
                ffmpeg.av_packet_unref(packet);
                if (ret < 0 && ret != ffmpeg.AVERROR(ffmpeg.EAGAIN))
                {
                    _logger.LogWarning("avcodec_send_packet failed: {Err}", FfmpegError.Describe(ret));
                    if (hwActive) hwErrors++;
                    continue;
                }

                while (!ct.IsCancellationRequested)
                {
                    ret = ffmpeg.avcodec_receive_frame(codecCtx, frame);
                    if (ret == ffmpeg.AVERROR(ffmpeg.EAGAIN) || ret == ffmpeg.AVERROR_EOF)
                        break;
                    if (ret < 0)
                    {
                        _logger.LogWarning("avcodec_receive_frame failed: {Err}", FfmpegError.Describe(ret));
                        if (hwActive) hwErrors++;
                        break;
                    }

                    AVFrame* presentable = frame;
                    if (hwActive && frame->hw_frames_ctx != null)
                    {
                        var transferRet = ffmpeg.av_hwframe_transfer_data(swFrame, frame, 0);
                        if (transferRet < 0)
                        {
                            _logger.LogWarning("av_hwframe_transfer_data failed: {Err}", FfmpegError.Describe(transferRet));
                            hwErrors++;
                            ffmpeg.av_frame_unref(frame);
                            continue;
                        }
                        presentable = swFrame;
                    }
                    hwErrors = 0;
                    lastFrameMs = Environment.TickCount64;

                    // Lazy sws init — the actual sw pixfmt is only known once
                    // the first frame arrives (matters for HW path where the
                    // codecCtx->pix_fmt is the HW pixfmt, not the sw one).
                    var framePixFmt = (AVPixelFormat)presentable->format;
                    if (sws == null || framePixFmt != swsSrcPixFmt)
                    {
                        if (sws != null) ffmpeg.sws_freeContext(sws);
                        sws = ffmpeg.sws_getContext(
                            _width, _height, framePixFmt,
                            _width, _height, AVPixelFormat.AV_PIX_FMT_BGRA,
                            ffmpeg.SWS_BILINEAR, null, null, null);
                        if (sws == null)
                            throw new InvalidOperationException($"sws_getContext returned null for {framePixFmt}");
                        swsSrcPixFmt = framePixFmt;
                    }

                    EmitFrame(sws, presentable);
                    ffmpeg.av_frame_unref(frame);
                    if (presentable == swFrame) ffmpeg.av_frame_unref(swFrame);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Video session loop failed");
            SetState(SessionState.Failed, ex.Message);
            return false;
        }
        finally
        {
            if (sws != null) ffmpeg.sws_freeContext(sws);
            audio?.Dispose();
            if (frame != null) { var p = frame; ffmpeg.av_frame_free(&p); }
            if (swFrame != null) { var p = swFrame; ffmpeg.av_frame_free(&p); }
            if (packet != null) { var p = packet; ffmpeg.av_packet_free(&p); }
            if (codecCtx != null) { var p = codecCtx; ffmpeg.avcodec_free_context(&p); }
            if (hwDeviceCtx != null) { var p = hwDeviceCtx; ffmpeg.av_buffer_unref(&p); }
            // Close sends RTSP TEARDOWN — give it a short budget so a dead camera
            // can't wedge the thread on the way out either.
            ArmIoDeadline(CloseBudgetMs);
            if (fmtCtx != null) ffmpeg.avformat_close_input(&fmtCtx);
            if (opts != null) ffmpeg.av_dict_free(&opts);
        }

        if (retryInSoftware) return true;
        SetState(SessionState.Idle);
        return false;
    }

    // The RTSP demuxer reports an interrupted read as "Invalid data found", so
    // key off the expired budget rather than the error code and name it as the
    // timeout it is — the error banner and logs then say why.
    private void ThrowIfIoError(int ret, string operation, long budgetMs)
    {
        if (ret < 0 && !_abortIo && Environment.TickCount64 > Volatile.Read(ref _ioDeadlineMs))
            throw new TimeoutException($"{operation} timed out after {budgetMs / 1000}s");
        FfmpegError.ThrowIfError(ret, operation);
    }

    private void ArmIoDeadline(long budgetMs) =>
        Volatile.Write(ref _ioDeadlineMs, Environment.TickCount64 + budgetMs);

    // Returns 1 to make libavformat abort the blocking call in flight: on
    // Dispose, or once the current call has overrun its budget.
    private unsafe int OnInterrupt(void* opaque) =>
        _abortIo || Environment.TickCount64 > Volatile.Read(ref _ioDeadlineMs) ? 1 : 0;

    // Allocates and opens the video decoder into *codecCtx (assigned before
    // anything can throw, so the caller's cleanup frees it). Returns whether
    // HW decode ended up active; a failed HW open retries as software.
    private unsafe bool OpenDecoder(AVCodecContext** codecCtx, AVBufferRef** hwDeviceCtx,
        AVCodecParameters* codecpar, AVCodec* codec, HwAccelHint hint)
    {
        var ctx = *codecCtx = ffmpeg.avcodec_alloc_context3(codec);
        var ret = ffmpeg.avcodec_parameters_to_context(ctx, codecpar);
        FfmpegError.ThrowIfError(ret, "avcodec_parameters_to_context");

        var hwActive = hint != HwAccelHint.None && TryEnableHw(ctx, hint, hwDeviceCtx);

        ret = ffmpeg.avcodec_open2(ctx, codec, null);
        if (ret < 0 && hwActive)
        {
            // HW open failed: tear down HW state and retry as software.
            _logger.LogWarning("HW-accelerated avcodec_open2 failed: {Err}; retrying software", FfmpegError.Describe(ret));
            TearDownHw(ctx, hwDeviceCtx);
            hwActive = false;
            ret = ffmpeg.avcodec_open2(ctx, codec, null);
        }
        FfmpegError.ThrowIfError(ret, "avcodec_open2");

        _width = ctx->width;
        _height = ctx->height;
        var baseName = Marshal.PtrToStringAnsi((IntPtr)codec->name);
        _codecName = hwActive ? $"{baseName} ({hint})" : baseName;
        if (hwActive)
            _logger.LogInformation("HW decode active: {Codec} via {Hint}", baseName, hint);
        return hwActive;
    }

    private unsafe bool TryEnableHw(AVCodecContext* ctx, HwAccelHint hint, AVBufferRef** outDeviceCtx)
    {
        var (deviceType, hwPixFmt) = HwAccelSelector.MapToFfmpeg(hint);
        AVBufferRef* device = null;
        var ret = ffmpeg.av_hwdevice_ctx_create(&device, deviceType, null, null, 0);
        if (ret < 0)
        {
            _logger.LogWarning("av_hwdevice_ctx_create({Type}) failed: {Err}", deviceType, FfmpegError.Describe(ret));
            return false;
        }

        ctx->hw_device_ctx = ffmpeg.av_buffer_ref(device);
        *outDeviceCtx = device;

        // Closure over hwPixFmt — keep the delegate rooted via instance field
        // so the unmanaged function pointer remains valid for the codec's life.
        _selectedHwPixFmt = hwPixFmt;
        _getFormatDelegate = GetFormatCallback;
        ctx->get_format = new AVCodecContext_get_format_func
        {
            Pointer = Marshal.GetFunctionPointerForDelegate(_getFormatDelegate),
        };
        return true;
    }

    private unsafe AVPixelFormat GetFormatCallback(AVCodecContext* ctx, AVPixelFormat* fmts)
    {
        // First pass: pick the HW pixfmt if the decoder offers it.
        for (var p = fmts; *p != AVPixelFormat.AV_PIX_FMT_NONE; p++)
            if (*p == _selectedHwPixFmt) return *p;

        // Fallback: decoder didn't offer the HW format (typical on Android
        // emulators — no MediaCodec passthrough). Return the first offered
        // (software) format. Returning AV_PIX_FMT_NONE makes the decoder
        // reject every subsequent packet with AVERROR_INVALIDDATA.
        var fallback = *fmts;
        _logger.LogWarning("get_format: HW pixfmt {Fmt} not offered; falling back to software {Sw}",
            _selectedHwPixFmt, fallback);
        return fallback;
    }

    private static unsafe void TearDownHw(AVCodecContext* ctx, AVBufferRef** deviceCtx)
    {
        if (ctx->hw_device_ctx != null)
        {
            var p = ctx->hw_device_ctx;
            ffmpeg.av_buffer_unref(&p);
            ctx->hw_device_ctx = null;
        }
        ctx->get_format = default;
        if (*deviceCtx != null)
        {
            ffmpeg.av_buffer_unref(deviceCtx);
        }
    }

    private unsafe void EmitFrame(SwsContext* sws, AVFrame* frame)
    {
        var stride = _width * 4;
        var bufSize = stride * _height;
        var bgra = ArrayPool<byte>.Shared.Rent(bufSize);
        try
        {
            fixed (byte* dst = bgra)
            {
                var dstData = new byte_ptr4 { [0] = dst };
                var dstLinesize = new int4 { [0] = stride };
                ffmpeg.sws_scale(sws, frame->data, frame->linesize, 0, _height, dstData, dstLinesize);
            }

            UpdateSnapshotBuffer(bgra, stride);

            var vf = new VideoFrame(bgra, _width, _height, stride, frame->pts, DateTime.UtcNow);

            // Synchronous delivery: subscribers must finish (incl. UI Marshal.Copy) before
            // OnNext returns. After that we return the buffer to the pool. The natural
            // backpressure is that a slow subscriber blocks the decoder thread —
            // intentional per architecture §6.3 (drop, don't buffer).
            try
            {
                _frames.OnNext(vf);
                Interlocked.Increment(ref _framesDecoded);
                Interlocked.Increment(ref _framesSinceFpsTick);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Subscriber threw in frame OnNext");
            }

            MaybePublishTelemetry();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(bgra);
        }
    }

    private void UpdateSnapshotBuffer(byte[] sourceBgra, int stride)
    {
        var size = stride * _height;
        lock (_snapshotLock)
        {
            if (_snapshotBgra is null || _snapshotBgra.Length < size)
                _snapshotBgra = new byte[size];
            Buffer.BlockCopy(sourceBgra, 0, _snapshotBgra, 0, size);
            _snapshotWidth = _width;
            _snapshotHeight = _height;
            _snapshotStride = stride;
        }
    }

    private void MaybePublishTelemetry()
    {
        var now = DateTime.UtcNow;
        var elapsed = now - _lastFpsTick;
        if (elapsed.TotalSeconds < 1)
            return;

        var sinceLast = Interlocked.Exchange(ref _framesSinceFpsTick, 0);
        var fps = sinceLast / elapsed.TotalSeconds;
        var bytes = Interlocked.Exchange(ref _bytesSinceFpsTick, 0);
        var bitrateKbps = bytes * 8.0 / 1000.0 / elapsed.TotalSeconds;
        _lastFpsTick = now;

        _telemetry.OnNext(new SessionTelemetry(
            FramesDecoded: _framesDecoded,
            FramesDropped: 0, // synchronous delivery — no internal drops yet; Phase 3 grid adds backpressure counters
            Fps: fps,
            AverageLatency: TimeSpan.Zero,
            Codec: _codecName,
            Width: _width,
            Height: _height,
            CapturedAt: now,
            BitrateKbps: bitrateKbps));
    }

    private void SetState(SessionState newState, string? error = null)
    {
        lock (_stateLock)
        {
            _state = newState;
            _lastError = error;
        }
        _stateChanged.OnNext(newState);
    }

    private unsafe void BuildOpts(AVDictionary** opts)
    {
        // UDP cannot cross a tunnel: a loopback address means the stream is being carried through a
        // brokered TCP socket, and RTP over UDP would negotiate ports back to the camera's own
        // address — which is exactly the address this machine cannot reach. The user's transport
        // choice is about their LAN, so it is honoured there and only there.
        var overTunnel = _options.RtspUri.IsLoopback;
        var transport = _options.Transport switch
        {
            RtspTransport.Udp when !overTunnel => "udp",
            _ => "tcp",
        };
        ffmpeg.av_dict_set(opts, "rtsp_transport", transport, 0);
        // 5s socket I/O timeout (µs). "stimeout" was renamed to "timeout" and is
        // silently ignored by the n7.1 build we bundle, so live view had no socket
        // timeout at all.
        ffmpeg.av_dict_set(opts, "timeout", "5000000", 0);
        ffmpeg.av_dict_set(opts, "max_delay", "200000", 0);          // 200ms reorder window
        ffmpeg.av_dict_set(opts, "buffer_size", "1048576", 0);
        ffmpeg.av_dict_set(opts, "reorder_queue_size", "0", 0);
        // No "fflags nobuffer": it throws away the packets read while
        // avformat_find_stream_info probes, and some NVRs open every session
        // with a keyframe that later frames keep referencing (POC 0). Without
        // it neither software nor VideoToolbox can decode a frame (#94).
    }

    private static string BuildUrlWithCredentials(Uri uri, CameraCredentials? creds)
    {
        if (creds is null || !string.IsNullOrEmpty(uri.UserInfo))
            return uri.ToString();

        var builder = new UriBuilder(uri)
        {
            UserName = Uri.EscapeDataString(creds.Username),
            Password = Uri.EscapeDataString(creds.Password),
        };
        return builder.Uri.ToString();
    }
}
