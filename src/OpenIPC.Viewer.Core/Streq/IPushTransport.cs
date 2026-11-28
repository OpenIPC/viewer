namespace OpenIPC.Viewer.Core.Streq;

/// <summary>
/// The platform's way of being woken by a push while the app is not running: on Android a
/// UnifiedPush distributor (ntfy, NextPush …). Desktop has none — a desktop app that is not
/// running cannot be told anything — and gets <see cref="NullPushTransport"/>.
/// </summary>
/// <remarks>
/// Asynchronous by nature: <see cref="Register"/> only asks, and the address comes back later
/// through <see cref="IStreqPush.OnNewEndpointAsync"/>, from whatever receives the platform's
/// answer.
/// </remarks>
public interface IPushTransport
{
    /// <summary>The provider name the notification service knows it by (<c>unifiedpush</c>).</summary>
    string Provider { get; }

    /// <summary>
    /// Whether pushes can reach this install at all — on Android, whether a distributor is
    /// installed. Asked each time, because one can be installed while the app runs.
    /// </summary>
    bool IsAvailable { get; }

    /// <summary>A name for the distributor in use, for the settings line ("ntfy"); null when none.</summary>
    string? DistributorName { get; }

    /// <summary>How the cloud panel lists this phone among the channels ("Pixel 7").</summary>
    string? DeviceLabel { get; }

    /// <summary>Asks for an address under <paramref name="connectionToken"/>. Fire and forget.</summary>
    void Register(string connectionToken);

    /// <summary>Tells the distributor this connection is no longer wanted.</summary>
    void Unregister(string connectionToken);
}

/// <summary>No push on this platform. Everything push-related stays quietly off.</summary>
public sealed class NullPushTransport : IPushTransport
{
    public string Provider => "none";
    public bool IsAvailable => false;
    public string? DistributorName => null;
    public string? DeviceLabel => null;
    public void Register(string connectionToken) { }
    public void Unregister(string connectionToken) { }
}
