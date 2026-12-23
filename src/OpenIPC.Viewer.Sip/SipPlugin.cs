using System.IO;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenIPC.Viewer.Core.Services;
using OpenIPC.Viewer.Core.Video;
using OpenIPC.Viewer.Plugins;
using OpenIPC.Viewer.Sip.Calls;
using OpenIPC.Viewer.Sip.Numbering;
using OpenIPC.Viewer.Sip.Registrar;

namespace OpenIPC.Viewer.Sip;

// Plugin entry point (Phase 23 contract). Everything the gateway needs is
// registered here; nothing outside this assembly references it.
public sealed class SipPlugin : IViewerPlugin
{
    public const string Id = "openipc.sip";

    public PluginInfo Info { get; } = new(
        Id,
        "SIP Gateway",
        "0.1.0",
        "Phone numbers for cameras: call a camera, or let a camera call you.",
        "OpenIPC");

    public void ConfigureServices(IServiceCollection services, IPluginContext context)
    {
        var options = new SipGatewayOptions();
        // Section is "Plugins:openipc.sip" — the host already scoped it for us.
        context.Configuration.Bind(options);

        services.AddSingleton(options);

        // The plan lives in the plugin's own data directory: no migration
        // against the host database, and removing the folder removes the feature.
        services.AddSingleton(new NumberingPlan(
            Path.Combine(context.DataDirectory.FullName, "numbering.json"), options.Realm));

        services.AddSingleton(new DigestAuthenticator(options));
        services.AddSingleton(new RegistrationStore());

        // Loggers come from the context, not from the container: the plugin then
        // works the same whether the head registered logging or not.
        services.AddSingleton(sp => new RegistrarRequestHandler(
            sp.GetRequiredService<SipGatewayOptions>(),
            sp.GetRequiredService<NumberingPlan>(),
            sp.GetRequiredService<DigestAuthenticator>(),
            sp.GetRequiredService<RegistrationStore>(),
            context.LoggerFactory.CreateLogger<RegistrarRequestHandler>()));

        // Calls (slice B). The camera list, its credentials and the talk
        // backchannel all come from the host's own services — the plugin adds
        // telephony on top of them, it does not re-implement them.
        services.AddSingleton(new RtpPortAllocator(options.RtpPortStart, options.RtpPortEnd));
        services.AddSingleton<ICameraLookup>(sp =>
        {
            // GetService, not GetRequiredService: a head without a camera
            // directory should lose calls, not the whole gateway.
            var directory = sp.GetService<CameraDirectoryService>();
            return directory is null
                ? new NullCameraLookup()
                : new CameraDirectoryLookup(directory, options.PreferSubStream);
        });
        services.AddSingleton(sp => new CallManager(
            sp.GetRequiredService<SipGatewayOptions>(),
            sp.GetRequiredService<NumberingPlan>(),
            sp.GetRequiredService<DigestAuthenticator>(),
            sp.GetRequiredService<ICameraLookup>(),
            // Optional: a head without the backchannel client still serves
            // listen-only calls.
            sp.GetService<IAudioBackchannelClient>(),
            sp.GetRequiredService<RtpPortAllocator>(),
            context.LoggerFactory));

        // Registered under the contract the host starts and stops.
        services.AddSingleton<IPluginBackgroundService>(sp => new SipGatewayService(
            sp.GetRequiredService<SipGatewayOptions>(),
            sp.GetRequiredService<RegistrarRequestHandler>(),
            sp.GetRequiredService<CallManager>(),
            sp.GetRequiredService<RegistrationStore>(),
            context.LoggerFactory.CreateLogger<SipGatewayService>()));
    }
}
