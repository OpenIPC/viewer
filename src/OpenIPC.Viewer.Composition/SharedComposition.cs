using System.IO;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using OpenIPC.Viewer.App.Services;
using OpenIPC.Viewer.App.ViewModels;
using OpenIPC.Viewer.Core.Access;
using OpenIPC.Viewer.Core.Events;
using OpenIPC.Viewer.Core.Majestic;
using OpenIPC.Viewer.Core.Onvif;
using OpenIPC.Viewer.Core.Onvif.Discovery;
using OpenIPC.Viewer.Core.Persistence;
using OpenIPC.Viewer.Core.Platform;
using OpenIPC.Viewer.Core.Recording;
using OpenIPC.Viewer.Core.Services;
using OpenIPC.Viewer.Core.Snapshots;
using OpenIPC.Viewer.Core.Ssh;
using OpenIPC.Viewer.Core.Video;
using OpenIPC.Viewer.Devices.Majestic;
using OpenIPC.Viewer.Devices.Onvif;
using OpenIPC.Viewer.Devices.Onvif.Discovery;
using OpenIPC.Viewer.Infrastructure.Net;
using OpenIPC.Viewer.Infrastructure.Persistence;

namespace OpenIPC.Viewer.Composition;

// Cross-platform DI registrations shared between Desktop (Win/Lin/Mac) and
// mobile heads (Android/iOS). The platform host registers the platform trio
// (IFileSystem / ISecretsStore / IHwDecoderFactory) and IRecorder before
// calling AddSharedServices — everything downstream resolves from there.
public static class SharedComposition
{
    public static IServiceCollection AddSharedServices(this IServiceCollection services)
    {
        // Persistence
        services.AddSingleton<IDbConnectionFactory>(sp =>
        {
            var fs = sp.GetRequiredService<IFileSystem>();
            return new SqliteConnectionFactory(Path.Combine(fs.AppDataDir.FullName, "openipc-viewer.db"));
        });
        services.AddSingleton<IMigrationRunner, MigrationRunner>();
        services.AddSingleton<ICameraRepository, SqliteCameraRepository>();
        services.AddSingleton<IGroupRepository, SqliteGroupRepository>();
        services.AddSingleton<ILayoutRepository, SqliteLayoutRepository>();
        services.AddSingleton<IConfigBackupService, SqliteConfigBackupService>();
        services.AddSingleton<IRecordingRepository, SqliteRecordingRepository>();
        services.AddSingleton<IEventRepository, SqliteEventRepository>();
        services.AddSingleton<ISnapshotRepository, SqliteSnapshotRepository>();
        services.AddSingleton<ICameraActionRepository, SqliteCameraActionRepository>();

        // Access config (interim RBAC, private). The session is the per-run
        // "who's signed in" — unrestricted by default, so installs without an
        // access.ovac are unaffected. The service reads/writes that file; it
        // holds the unlocked key after sign-in, hence a singleton. Registered
        // before the domain services so CameraDirectoryService gets the session.
        services.AddSingleton<ICurrentUserSession, CurrentUserSession>();
        // UI-bindable view over the session (action-gating, signed-in banner).
        services.AddSingleton<AccessGate>();
        // Simple/advanced interface mode (pinned to simple for governed non-managers).
        services.AddSingleton<UiModeGate>();
        services.AddSingleton<IAccessConfigService>(sp =>
        {
            var fs = sp.GetRequiredService<IFileSystem>();
            return new OpenIPC.Viewer.Infrastructure.Access.AccessConfigService(
                Path.Combine(fs.AppDataDir.FullName, "access.ovac"));
        });

        // Domain services
        services.AddSingleton<CameraDirectoryService>();
        services.AddSingleton<ICameraCredentialsProvider>(sp => sp.GetRequiredService<CameraDirectoryService>());
        services.AddSingleton<ISshEndpointResolver>(sp => sp.GetRequiredService<CameraDirectoryService>());
        services.AddSingleton<IReachabilityProbe, TcpReachabilityProbe>();
        // Camera actions: run a user-defined SSH command on one or many cameras
        // (Live grid action bar + single-camera view).
        services.AddSingleton<ICameraActionRunner, CameraActionRunner>();
        // Process-wide status merge point — grid sessions write, library + Health read.
        services.AddSingleton<OpenIPC.Viewer.Core.Status.CameraStatusRegistry>();

        // Snapshots (Phase 14): HD-always capture + thumbnail generation.
        services.AddSingleton<IThumbnailGenerator, OpenIPC.Viewer.Video.Imaging.SkiaThumbnailGenerator>();
        services.AddSingleton<IImageEditor, OpenIPC.Viewer.Video.Imaging.SkiaImageEditor>();
        services.AddSingleton<ISnapshotService, SnapshotService>();
        // Cheap HTTP still grab (no decoder) — powers the grid "stills" mode and
        // the timelapse archive. NvrSnapshotFrameSource intercepts OpenIPC NVR
        // cameras and fetches /preview or /snapshot from the NVR instead.
        services.AddSingleton<OpenIPC.Viewer.Devices.Snapshots.HttpSnapshotFrameSource>();
        services.AddSingleton<ISnapshotFrameSource>(sp =>
            new OpenIPC.Viewer.Infrastructure.Nvr.NvrSnapshotFrameSource(
                sp.GetRequiredService<OpenIPC.Viewer.Devices.Snapshots.HttpSnapshotFrameSource>(),
                sp.GetRequiredService<OpenIPC.Viewer.Core.Nvr.INvrClient>(),
                sp.GetRequiredService<ISecretsStore>(),
                sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<OpenIPC.Viewer.Infrastructure.Nvr.NvrSnapshotFrameSource>>()));
        // Timelapse (private): no-op fallback so the interface resolves on mobile;
        // the desktop head overrides with the ffmpeg-backed service.
        services.TryAddSingleton<OpenIPC.Viewer.Core.Timelapse.ITimelapseService,
            OpenIPC.Viewer.Core.Timelapse.NullTimelapseService>();

        // Video
        services.AddSingleton<IVideoEngine, OpenIPC.Viewer.Video.FfmpegVideoEngine>();
        // FfmpegVideoEngine also implements IPlaybackEngine (Phase 16 file
        // playback) — expose the same singleton under that contract.
        services.AddSingleton<IPlaybackEngine>(sp =>
            (IPlaybackEngine)sp.GetRequiredService<IVideoEngine>());
        services.AddSingleton<IMediaProbe, OpenIPC.Viewer.Video.Pipeline.FfmpegMediaProbe>();
        // IClipExporter (Phase 16.5) is registered per head: ffmpeg subprocess on
        // desktop, in-process libavformat on Android/iOS (no exec in the sandbox)
        // — same split as IRecorder.
        services.AddSingleton<LiveStreamCoordinator>();

        // Audio listen (Phase 17). The native sink is registered by the platform
        // host (WASAPI on Windows, etc.); heads without one fall back to a silent
        // no-op sink so AudioMonitor still resolves and the UI just hides the
        // speaker controls (IsAvailable=false). AudioMonitor enforces the
        // one-source policy + mute/volume.
        services.TryAddSingleton<OpenIPC.Viewer.Core.Platform.IAudioOutput,
            OpenIPC.Viewer.Core.Platform.NullAudioOutput>();
        services.TryAddSingleton<OpenIPC.Viewer.Core.Platform.IAudioInput,
            OpenIPC.Viewer.Core.Platform.NullAudioInput>();
        services.AddSingleton<AudioMonitor>();
        // Push-to-talk backchannel (Phase 17.5) — pure managed RTSP/RTP, works on
        // every head (the platform-specific part is the mic, IAudioInput).
        services.AddSingleton<IAudioBackchannelClient,
            OpenIPC.Viewer.Devices.Backchannel.RtspBackchannelClient>();

        // ONVIF — hand-rolled SOAP over HttpClient/XDocument (trim-safe). Wrapped
        // by NvrRoutingOnvifClient so PTZ on OpenIPC NVR cameras routes through
        // the NVR REST API without direct LAN access to the camera.
        services.AddSingleton<SoapOnvifClient>();
        services.AddSingleton<IOnvifClient>(sp =>
            new OpenIPC.Viewer.Infrastructure.Nvr.NvrRoutingOnvifClient(
                sp.GetRequiredService<SoapOnvifClient>(),
                sp.GetRequiredService<OpenIPC.Viewer.Core.Nvr.INvrClient>()));
        services.AddSingleton<OnvifProbeService>();
        services.AddSingleton<IDiscoveryService, WsDiscoveryService>();
        // Discovery v2: aggregate sources behind one pipeline. ONVIF wraps the
        // existing WS-Discovery; sweep + mDNS sources join the same DI list later.
        services.AddSingleton<OpenIPC.Viewer.Core.Discovery.IDiscoverySource, OpenIPC.Viewer.Devices.Discovery.OnvifDiscoverySource>();
        // Passive mDNS (Slice D) — catches OpenIPC that advertise zeroconf.
        services.AddSingleton<OpenIPC.Viewer.Core.Discovery.IDiscoverySource, OpenIPC.Viewer.Devices.Discovery.MdnsDiscoverySource>();
        // Opt-in active /24 sweep (Slice C) — finds non-ONVIF/non-mDNS OpenIPC.
        services.AddSingleton<OpenIPC.Viewer.Core.Discovery.IDiscoverySource, OpenIPC.Viewer.Devices.Discovery.SubnetSweepDiscoverySource>();
        // Cheap unauthenticated ONVIF check by address, so the sweep can flag
        // ONVIF on cameras multicast WS-Discovery can never reach (routed subnet).
        services.AddSingleton<OpenIPC.Viewer.Core.Onvif.IOnvifFingerprint,
            OpenIPC.Viewer.Devices.Onvif.OnvifHttpFingerprint>();
        // Which subnets to offer for sweeping, read off the OS routing table so
        // a camera on another VLAN / behind a VPN needs no typing. No managed
        // API for routes, so it is per-platform; unsupported ones get null and
        // ScanTargetProvider falls back to a /24 per local interface.
        if (System.OperatingSystem.IsWindows())
        {
            services.AddSingleton<OpenIPC.Viewer.Devices.Discovery.Routes.IRouteTableReader,
                OpenIPC.Viewer.Devices.Discovery.Routes.WindowsRouteTableReader>();
        }
        else if (System.OperatingSystem.IsLinux() && !System.OperatingSystem.IsAndroid())
        {
            services.AddSingleton<OpenIPC.Viewer.Devices.Discovery.Routes.IRouteTableReader,
                OpenIPC.Viewer.Devices.Discovery.Routes.LinuxRouteTableReader>();
        }

        // GetService, not GetRequiredService: on a platform with no reader the
        // provider is expected to run on the interface-subnet fallback alone.
        services.AddSingleton<OpenIPC.Viewer.Core.Discovery.IScanTargetProvider>(sp =>
            new OpenIPC.Viewer.Devices.Discovery.ScanTargetProvider(
                sp.GetService<OpenIPC.Viewer.Devices.Discovery.Routes.IRouteTableReader>(),
                sp.GetRequiredService<INetworkInterfaceProvider>(),
                sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<
                    OpenIPC.Viewer.Devices.Discovery.ScanTargetProvider>>()));
        services.AddSingleton<OpenIPC.Viewer.Core.Discovery.IDiscoveryAggregator, OpenIPC.Viewer.Devices.Discovery.DiscoveryAggregator>();
        services.AddSingleton<OpenIPC.Viewer.Core.Onvif.Discovery.INetworkInterfaceProvider,
            OpenIPC.Viewer.Devices.Onvif.Discovery.SystemNetworkInterfaceProvider>();

        // Majestic HTTP
        services.AddSingleton<IMajesticClient, MajesticHttpClient>();
        services.AddSingleton<IMajesticConfigSchema, MajesticConfigSchema>();

        // Streq cloud (Phase 18): typed client over the coordinator REST API.
        // Owns its own HttpClient (single coordinator, long-lived) like the
        // Majestic client; base URL + bearer are read from ISecretsStore per call
        // so Settings → Streq changes apply without a restart.
        services.AddSingleton<OpenIPC.Viewer.Core.Streq.IStreqClient>(sp =>
            new OpenIPC.Viewer.Infrastructure.Streq.StreqClient(
                new System.Net.Http.HttpClient(),
                sp.GetRequiredService<ISecretsStore>(),
                sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<OpenIPC.Viewer.Infrastructure.Streq.StreqClient>>()));
        // Remote-access path resolution (B1+B2): relay provider + LAN→relay→offline
        // router. Registered via factory so the router's optional ctor args
        // (cache TTL / clock) stay at their defaults.
        services.AddSingleton<OpenIPC.Viewer.Core.RemoteAccess.IRemoteAccessProvider,
            OpenIPC.Viewer.Infrastructure.Streq.CloudRelayProvider>();
        services.AddSingleton<OpenIPC.Viewer.Core.RemoteAccess.IRemoteAccessRouter>(sp =>
            new OpenIPC.Viewer.Infrastructure.Streq.RemoteAccessRouter(
                sp.GetRequiredService<IReachabilityProbe>(),
                sp.GetRequiredService<OpenIPC.Viewer.Core.RemoteAccess.IRemoteAccessProvider>(),
                sp.GetRequiredService<ISecretsStore>(),
                sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<OpenIPC.Viewer.Infrastructure.Streq.RemoteAccessRouter>>(),
                lanCacheTtl: null,
                now: null,
                tunnel: sp.GetRequiredService<OpenIPC.Viewer.Core.RemoteAccess.ICameraTunnel>(),
                keys: sp.GetRequiredService<OpenIPC.Viewer.Core.Streq.INodeKeyGuard>()));
        // E0.3: the first key the cloud claims for a camera's node is pinned, and a different one
        // later stops the cloud paths until the person decides — through the same confirm dialog the
        // SSH host keys use. Pins live in their own file, apart from the secrets, and survive sign-out.
        services.AddSingleton<OpenIPC.Viewer.Core.Streq.INodeKeyStore,
            OpenIPC.Viewer.Infrastructure.Streq.JsonFileNodeKeyStore>();
        services.AddSingleton<OpenIPC.Viewer.Core.Streq.INodeKeyPrompt, DialogNodeKeyPrompt>();
        services.AddSingleton<OpenIPC.Viewer.Core.Streq.INodeKeyGuard>(sp =>
            new OpenIPC.Viewer.Infrastructure.Streq.NodeKeyGuard(
                sp.GetRequiredService<OpenIPC.Viewer.Core.Streq.IStreqClient>(),
                sp.GetRequiredService<ISecretsStore>(),
                sp.GetRequiredService<OpenIPC.Viewer.Core.Streq.INodeKeyStore>(),
                sp.GetRequiredService<OpenIPC.Viewer.Core.Streq.INodeKeyPrompt>(),
                sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<
                    OpenIPC.Viewer.Infrastructure.Streq.NodeKeyGuard>>()));
        // B4 enrollment: mint tokens + bind camera↔nodeId (coordinator-side parts).
        services.AddSingleton<OpenIPC.Viewer.Core.Streq.IRemoteAccessEnrollment,
            OpenIPC.Viewer.Infrastructure.Streq.RemoteAccessEnrollment>();
        // The account's cameras in the list without anyone adding them: imported from GET /nodes on
        // start, on sign-in and on a timer, and taken away again on sign-out.
        services.AddSingleton<OpenIPC.Viewer.Core.Streq.ICloudCameraSync>(sp =>
            new OpenIPC.Viewer.Infrastructure.Streq.CloudCameraSync(
                sp.GetRequiredService<OpenIPC.Viewer.Core.Streq.IStreqClient>(),
                sp.GetRequiredService<ICameraRepository>(),
                sp.GetRequiredService<CameraDirectoryService>(),
                sp.GetRequiredService<ISecretsStore>(),
                sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<
                    OpenIPC.Viewer.Infrastructure.Streq.CloudCameraSync>>(),
                nameFor: tag => string.Format(
                    System.Globalization.CultureInfo.CurrentCulture,
                    Localizer.Instance["Streq.CloudCameraNameFormat"], tag)));
        services.AddSingleton<CloudCameraSyncService>();

        // OpenIPC NVR (Phase 25): typed REST client over /api/v1 and background camera sync.
        services.AddSingleton<OpenIPC.Viewer.Core.Nvr.INvrClient>(sp =>
            new OpenIPC.Viewer.Infrastructure.Nvr.NvrClient(
                new System.Net.Http.HttpClient { Timeout = System.TimeSpan.FromSeconds(15) },
                sp.GetRequiredService<ISecretsStore>(),
                sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<OpenIPC.Viewer.Infrastructure.Nvr.NvrClient>>()));
        services.AddSingleton<OpenIPC.Viewer.Core.Nvr.INvrCameraSync,
            OpenIPC.Viewer.Infrastructure.Nvr.NvrCameraSync>();
        services.AddSingleton<NvrCameraSyncService>();
        services.AddSingleton<OpenIPC.Viewer.Core.Nvr.INvrEventHub,
            OpenIPC.Viewer.Infrastructure.Nvr.NvrEventHub>();
        services.AddSingleton<OpenIPC.Viewer.Core.Nvr.INvrDiscovery,
            OpenIPC.Viewer.Devices.Discovery.MdnsNvrDiscovery>();

        // Cloud alerts on a phone that is not running the app: the platform's push pipe (Android:
        // a UnifiedPush distributor, registered by the head; elsewhere none) and keeping the cloud's
        // notification service told where this install's pushes go.
        services.TryAddSingleton<OpenIPC.Viewer.Core.Streq.IPushTransport,
            OpenIPC.Viewer.Core.Streq.NullPushTransport>();
        services.AddSingleton<OpenIPC.Viewer.Core.Streq.IStreqPush,
            OpenIPC.Viewer.Infrastructure.Streq.StreqPushRegistration>();
        services.AddSingleton<CloudAlertService>();

        // Управление вне локальной сети: сокет до одного порта камеры, отданный на loopback, чтобы
        // весь код, который умеет только «хост и порт» — ONVIF, Majestic, SSH — работал без правок.
        // Stream D (CLOUD-27/28/30): userspace WireGuard overlay + client P2P rendezvous
        // (degrades to cloud WebSocket tunnel when the native streq_wg library is not bundled).
        services.AddSingleton<OpenIPC.Viewer.Infrastructure.Streq.NativeOverlayTunnel>();
        services.AddSingleton<OpenIPC.Viewer.Core.RemoteAccess.IOverlayTunnel>(sp =>
            sp.GetRequiredService<OpenIPC.Viewer.Infrastructure.Streq.NativeOverlayTunnel>());
        services.AddSingleton<OpenIPC.Viewer.Core.RemoteAccess.IOverlayP2pDriver>(sp =>
            sp.GetRequiredService<OpenIPC.Viewer.Infrastructure.Streq.NativeOverlayTunnel>());
        services.AddSingleton<OpenIPC.Viewer.Infrastructure.Streq.ClientP2pPathManager>();
        services.AddSingleton<OpenIPC.Viewer.Infrastructure.Streq.StreqP2pHubClient>();
        services.AddSingleton<OpenIPC.Viewer.Core.RemoteAccess.IOverlayTunnelController,
            OpenIPC.Viewer.Infrastructure.Streq.StreqOverlayService>();
        services.AddSingleton<OpenIPC.Viewer.Core.RemoteAccess.ICameraTunnel,
            OpenIPC.Viewer.Infrastructure.Streq.CameraTunnelBroker>();
        services.AddSingleton<OpenIPC.Viewer.Core.RemoteAccess.ICameraEndpoints>(sp =>
            new OpenIPC.Viewer.Infrastructure.Streq.CameraEndpointResolver(
                sp.GetRequiredService<OpenIPC.Viewer.Core.Services.IReachabilityProbe>(),
                sp.GetRequiredService<OpenIPC.Viewer.Core.RemoteAccess.ICameraTunnel>(),
                sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<
                    OpenIPC.Viewer.Infrastructure.Streq.CameraEndpointResolver>>(),
                now: null,
                keys: sp.GetRequiredService<OpenIPC.Viewer.Core.Streq.INodeKeyGuard>()));
        // «Жива ли камера и как до неё дойти» — один вопрос для списков, которые рисуют статус до
        // того, как по камере ткнули. TCP-проба по её собственному адресу отвечает на него только
        // внутри локальной сети; снаружи камера за туннелем — живая и недостижимая одновременно.
        services.AddSingleton<OpenIPC.Viewer.Core.RemoteAccess.ICameraReachability>(sp =>
            new OpenIPC.Viewer.Infrastructure.Streq.CameraReachabilityChecker(
                sp.GetRequiredService<OpenIPC.Viewer.Core.Services.IReachabilityProbe>(),
                sp.GetRequiredService<OpenIPC.Viewer.Core.RemoteAccess.ICameraTunnel>(),
                sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<
                    OpenIPC.Viewer.Infrastructure.Streq.CameraReachabilityChecker>>()));

        // SSH device suite (Phase 13): factory creates per-use sessions; the
        // SSH transport for majestic.yaml is the fallback when HTTP is off.
        services.AddSingleton<OpenIPC.Viewer.Core.Ssh.ISshHostKeyStore,
            OpenIPC.Viewer.Infrastructure.Ssh.JsonFileHostKeyStore>();
        // Cross-platform "trust changed host key?" prompt so a re-pinned camera
        // (reflash / swapped device) can be accepted from the UI instead of a
        // dead-end error. Refuses by default when no UI is available.
        services.AddSingleton<OpenIPC.Viewer.Core.Ssh.ISshHostKeyPrompt, DialogSshHostKeyPrompt>();
        services.AddSingleton<ISshSessionFactory, OpenIPC.Viewer.Infrastructure.Ssh.SshNetSessionFactory>();
        services.AddSingleton<IMajesticSshConfigClient, MajesticSshConfigClient>();
        // Firmware-lite (reboot / time / logs) over the same SSH layer.
        services.AddSingleton<OpenIPC.Viewer.Core.Firmware.IFirmwareMaintenanceService,
            OpenIPC.Viewer.Devices.Firmware.FirmwareMaintenanceService>();

        // Local AI analytics (Phase 15). One shared detector + engine; the model
        // is fetched on first enable and inference falls back to CPU when a GPU
        // EP is unavailable, so registering this on every head is boot-safe
        // (analytics is opt-in per camera and only initializes when enabled).
        services.AddSingleton<OpenIPC.Viewer.Core.Analytics.IModelProvider,
            OpenIPC.Viewer.Analytics.ModelProvider>();
        services.AddSingleton<OpenIPC.Viewer.Core.Analytics.IObjectDetector,
            OpenIPC.Viewer.Analytics.OnnxObjectDetector>();
        services.AddSingleton<OpenIPC.Viewer.Core.Analytics.IAnalyticsEngine,
            OpenIPC.Viewer.Analytics.ObjectDetectionEngine>();
        // Auto-record on detection (Phase 15.6). Started by the App analytics
        // bootstrap once the engine is initialized.
        services.AddSingleton<OpenIPC.Viewer.Core.Analytics.AutoRecordCoordinator>();
        // Lazily initializes the engine on first analytics-enabled tile (15.4).
        services.AddSingleton<AnalyticsBootstrap>();

        // Recording lifecycle (IRecorder itself is registered by the platform
        // host — FFmpeg subprocess on desktop, FFmpegKit on Android, etc).
        services.AddSingleton<RecordingService>();

        // Events
        services.AddSingleton<ManualMotionEventSource>();
        services.AddSingleton<IMotionEventSource>(sp => sp.GetRequiredService<ManualMotionEventSource>());
        // AI detections feed the same ingestion path as motion (Phase 15.7).
        services.AddSingleton<IMotionEventSource, AnalyticsMotionEventSource>();
        // OpenIPC NVR SSE detections/audio feed the same ingestion path (Phase 25).
        services.AddSingleton<IMotionEventSource, OpenIPC.Viewer.Core.Nvr.NvrMotionEventSource>();
        services.AddSingleton<EventIngestionService>();

        // Notifications (Phase 19.3). Native sink per head (TryAdd Null fallback);
        // the coordinator applies thresholds / cooldown / quiet-hours / type
        // toggles over the event stream and fans out to the sink and the external
        // actions. Eager-Start()ed by each platform host after build.
        services.TryAddSingleton<OpenIPC.Viewer.Core.Notifications.INotificationService,
            OpenIPC.Viewer.Core.Notifications.NullNotificationService>();
        // Custom notification sound import (any format FFmpeg reads) + playback.
        // The player itself is registered by heads that own an audio device.
        services.AddSingleton<OpenIPC.Viewer.Core.Notifications.IAudioClipDecoder,
            OpenIPC.Viewer.Video.Pipeline.FfmpegAudioClipDecoder>();
        services.AddSingleton<NotificationSoundService>();
        // External actions: SMTP login lives in Windows Credential Manager on
        // Windows, in the platform secrets store elsewhere.
        services.TryAddSingleton<OpenIPC.Viewer.Core.Notifications.IMailCredentialStore>(sp =>
        {
            if (OperatingSystem.IsWindows())
                return new OpenIPC.Viewer.Infrastructure.Notifications.WindowsCredentialMailStore();
            return new OpenIPC.Viewer.Infrastructure.Notifications.SecretsStoreMailCredentialStore(
                sp.GetRequiredService<ISecretsStore>());
        });
        services.AddSingleton<OpenIPC.Viewer.Core.Notifications.IEventActionDispatcher,
            OpenIPC.Viewer.Infrastructure.Notifications.EventActionDispatcher>();
        services.AddSingleton<OpenIPC.Viewer.Core.Notifications.NotificationCoordinator>(sp =>
        {
            var cameras = sp.GetRequiredService<CameraDirectoryService>();
            var coordinator = new OpenIPC.Viewer.Core.Notifications.NotificationCoordinator(
                sp.GetRequiredService<EventIngestionService>().Events,
                sp.GetRequiredService<OpenIPC.Viewer.Core.Notifications.INotificationService>(),
                sp.GetRequiredService<OpenIPC.Viewer.Core.Settings.IUserSettingsAccessor>(),
                actions: sp.GetRequiredService<OpenIPC.Viewer.Core.Notifications.IEventActionDispatcher>(),
                cameraName: async (id, ct) => (await cameras.GetAsync(id, ct).ConfigureAwait(false))?.Name);
            // Core has no logger; the coordinator reports sink/dispatcher failures.
            var log = sp.GetRequiredService<ILoggerFactory>()
                .CreateLogger<OpenIPC.Viewer.Core.Notifications.NotificationCoordinator>();
            coordinator.DeliveryFailed += (_, ex) => log.LogWarning(ex, "Notification delivery failed");
            return coordinator;
        });

        // UI services
        services.AddSingleton<BrandingService>();
        services.AddSingleton<IDialogService, DialogService>();
        services.AddSingleton<SingleCameraPageFactory>();
        services.AddSingleton<RecordingPlayerPageFactory>();
        services.AddSingleton<CameraConnectService>();
        services.AddSingleton<CameraEditorFactory>();
        services.AddSingleton<CloudCameraProbe>();
        services.AddSingleton<CameraEditService>();
        services.AddSingleton<DiscoveryDialogFactory>();
        services.AddSingleton<DiscoverySessionCache>();
        services.AddSingleton<FirmwareDialogFactory>();
        services.AddSingleton<ManageGroupsDialogFactory>();
        services.AddSingleton<AccessConfigEditorFactory>();
        services.AddSingleton<SshTerminalFactory>();
        services.AddSingleton<FileManagerFactory>();
        services.AddSingleton<ImageViewerFactory>();

        // User-tweakable settings (Phase 11). Side-effects (e.g. live Serilog
        // level switching) are wired by each platform composition after the
        // provider is built — keeps the App project free of Serilog refs.
        // Re-exposed under IUserSettingsAccessor so Core services (e.g.
        // RecordingService) can read user prefs without taking a dep on App.
        services.AddSingleton<UserSettingsService>();
        services.AddSingleton<OpenIPC.Viewer.Core.Settings.IUserSettingsAccessor>(
            sp => sp.GetRequiredService<UserSettingsService>());

        // Cross-cuts: subscribes UserSettings → LiveStreamCoordinator / IScreenWakeLock.
        // Platform hosts must eagerly resolve them once so their ctors run and the
        // event subscriptions are wired up (singletons are lazy by default).
        services.AddSingleton<LiveStreamSettingsBridge>();
        services.TryAddSingleton<IScreenWakeLock, NullScreenWakeLock>();
        services.AddSingleton<ScreenWakeLockBridge>();

        // Network config auto-sync (Phase 20): mirrors cameras+layouts from a
        // shared file at startup. Run from StartupViewModel and Settings.
        services.AddSingleton<ConfigSyncService>();
        services.AddSingleton<CameraTransferService>();

        // Signing in to the coordinator, screen-free.
        services.AddSingleton<StreqSignIn>();

        // Update notifications (Phase 11.5). The feed comes from the build's UpdateFeed
        // property — GitHub by default, a latest.json URL when overridden, or none for
        // store builds — so UpdateService takes it nullable and goes quiet without one.
        services.AddSingleton<OpenIPC.Viewer.Core.Updates.IUpdateDownloader>(sp =>
            new OpenIPC.Viewer.Infrastructure.Updates.UpdateDownloader(
                // A full archive is ~200 MB; the user can cancel, so no overall timeout.
                new System.Net.Http.HttpClient { Timeout = System.Threading.Timeout.InfiniteTimeSpan },
                sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<OpenIPC.Viewer.Infrastructure.Updates.UpdateDownloader>>()));
        services.AddSingleton(sp => new UpdateService(
            OpenIPC.Viewer.Infrastructure.Updates.UpdateFeedFactory.Create(
                OpenIPC.Viewer.Infrastructure.Updates.UpdateFeedFactory.ConfiguredSpec,
                new System.Net.Http.HttpClient { Timeout = System.TimeSpan.FromSeconds(20) }),
            sp.GetRequiredService<OpenIPC.Viewer.Core.Updates.IUpdateDownloader>(),
            sp.GetRequiredService<UserSettingsService>(),
            sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<UpdateService>>(),
            sp.GetService<OpenIPC.Viewer.Core.Updates.ISelfUpdater>()));
        services.AddSingleton<UpdateBannerViewModel>();

        // ViewModels — singletons so navigation preserves state across
        // sidebar/tab switches and messenger registrations stay alive.
        services.AddSingleton<MainWindowViewModel>();
        // Login gate (access-config) — transient so each sign-in screen starts
        // fresh. Only shown when an access.ovac is present.
        services.AddTransient<LoginViewModel>();
        services.AddSingleton<GridPageViewModel>();
        services.AddSingleton<CameraLibraryPageViewModel>();
        services.AddSingleton<ArchiveCalendarViewModel>();
        services.AddSingleton<RecordingsPageViewModel>();
        services.AddSingleton<SnapshotBrowserPageViewModel>();
        services.AddSingleton<EventsPageViewModel>();
        services.AddSingleton<AnalyticsPageViewModel>();
        services.AddSingleton<NotificationSettingsViewModel>();
        services.AddSingleton<NvrSettingsViewModel>();
        services.AddSingleton<SettingsPageViewModel>();
        services.AddSingleton<MorePageViewModel>();

        return services;
    }
}
