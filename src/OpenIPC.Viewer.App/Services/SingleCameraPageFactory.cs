using Microsoft.Extensions.Logging;
using OpenIPC.Viewer.App.ViewModels;
using OpenIPC.Viewer.Core.Entities;
using OpenIPC.Viewer.Core.Majestic;
using OpenIPC.Viewer.Core.Onvif;
using OpenIPC.Viewer.Core.Recording;
using OpenIPC.Viewer.Core.Services;
using OpenIPC.Viewer.Core.Snapshots;
using OpenIPC.Viewer.Core.Video;

namespace OpenIPC.Viewer.App.Services;

public sealed class SingleCameraPageFactory
{
    private readonly LiveStreamCoordinator _coordinator;
    private readonly CameraDirectoryService _directory;
    private readonly IOnvifClient _onvif;
    private readonly IMajesticClient _majestic;
    private readonly IMajesticConfigSchema _schema;
    private readonly IMajesticSshConfigClient _majesticSsh;
    private readonly RecordingService _recordings;
    private readonly UserSettingsService _userSettings;
    private readonly IDialogService _dialogs;
    private readonly ISnapshotService _snapshots;
    private readonly AudioMonitor _audio;
    private readonly OpenIPC.Viewer.Core.Platform.IAudioInput _audioInput;
    private readonly IAudioBackchannelClient _backchannel;
    private readonly OpenIPC.Viewer.Core.Persistence.ICameraActionRepository _actionRepo;
    private readonly ICameraActionRunner _actionRunner;
    private readonly OpenIPC.Viewer.Core.RemoteAccess.IRemoteAccessRouter _router;
    private readonly OpenIPC.Viewer.Core.RemoteAccess.ICameraEndpoints _endpoints;
    private readonly ImageViewerFactory _viewerFactory;
    private readonly IReachabilityProbe _reachability;
    private readonly OpenIPC.Viewer.Core.Analytics.IAnalyticsEngine _analytics;
    private readonly AnalyticsBootstrap _analyticsBootstrap;
    private readonly UiModeGate _uiMode;
    private readonly OpenIPC.Viewer.Core.Nvr.INvrEventHub? _nvrEvents;
    private readonly OpenIPC.Viewer.Core.Streq.IStreqClient? _streq;
    private readonly OpenIPC.Viewer.Core.Streq.IRemoteAccessEnrollment? _enrollment;
    private readonly SshTerminalFactory? _terminalFactory;
    private readonly ILoggerFactory _loggerFactory;

    public SingleCameraPageFactory(
        LiveStreamCoordinator coordinator,
        CameraDirectoryService directory,
        IOnvifClient onvif,
        IMajesticClient majestic,
        IMajesticConfigSchema schema,
        IMajesticSshConfigClient majesticSsh,
        RecordingService recordings,
        UserSettingsService userSettings,
        IDialogService dialogs,
        ISnapshotService snapshots,
        AudioMonitor audio,
        OpenIPC.Viewer.Core.Platform.IAudioInput audioInput,
        IAudioBackchannelClient backchannel,
        OpenIPC.Viewer.Core.Persistence.ICameraActionRepository actionRepo,
        ICameraActionRunner actionRunner,
        OpenIPC.Viewer.Core.RemoteAccess.IRemoteAccessRouter router,
        OpenIPC.Viewer.Core.RemoteAccess.ICameraEndpoints endpoints,
        ImageViewerFactory viewerFactory,
        IReachabilityProbe reachability,
        OpenIPC.Viewer.Core.Analytics.IAnalyticsEngine analytics,
        AnalyticsBootstrap analyticsBootstrap,
        UiModeGate uiMode,
        ILoggerFactory loggerFactory,
        OpenIPC.Viewer.Core.Nvr.INvrEventHub? nvrEvents = null,
        OpenIPC.Viewer.Core.Streq.IStreqClient? streq = null,
        OpenIPC.Viewer.Core.Streq.IRemoteAccessEnrollment? enrollment = null,
        SshTerminalFactory? terminalFactory = null)
    {
        _nvrEvents = nvrEvents;
        _streq = streq;
        _enrollment = enrollment;
        _terminalFactory = terminalFactory;
        _coordinator = coordinator;
        _directory = directory;
        _onvif = onvif;
        _majestic = majestic;
        _schema = schema;
        _majesticSsh = majesticSsh;
        _recordings = recordings;
        _userSettings = userSettings;
        _dialogs = dialogs;
        _snapshots = snapshots;
        _audio = audio;
        _audioInput = audioInput;
        _backchannel = backchannel;
        _actionRepo = actionRepo;
        _actionRunner = actionRunner;
        _router = router;
        _endpoints = endpoints;
        _viewerFactory = viewerFactory;
        _reachability = reachability;
        _analytics = analytics;
        _analyticsBootstrap = analyticsBootstrap;
        _uiMode = uiMode;
        _loggerFactory = loggerFactory;
    }

    public SingleCameraPageViewModel Create(Camera camera) =>
        new(camera, _coordinator, _directory, _onvif, _majestic, _schema, _majesticSsh, _recordings, _userSettings, _dialogs, _snapshots, _audio,
            new PushToTalkController(_audioInput, _backchannel),
            _actionRepo, _actionRunner,
            _router,
            _endpoints,
            _viewerFactory,
            _reachability,
            _analytics,
            _analyticsBootstrap,
            _uiMode,
            _loggerFactory.CreateLogger<SingleCameraPageViewModel>(),
            _nvrEvents,
            _streq,
            _enrollment,
            _terminalFactory);
}
