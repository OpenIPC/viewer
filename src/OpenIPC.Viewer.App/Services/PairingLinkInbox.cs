using System;
using Avalonia.Threading;
using OpenIPC.Viewer.Core.Streq;

namespace OpenIPC.Viewer.App.Services;

/// <summary>
/// Where a <c>streq://pair</c> link lands, whichever door it came through — a command-line argument
/// on desktop, an intent on Android, an activation on macOS/iOS — and waits for a screen to pick it
/// up.
/// </summary>
/// <remarks>
/// Static, like <see cref="LayoutRefresh"/>: the heads deliver links before DI, Avalonia or any view
/// model exists (a cold start from a scanned QR), so there is nothing to inject into yet.
/// <para>
/// A link only ever <em>fills in</em> the pairing form; the person presses the button. Redeeming it
/// silently would let anyone who gets a link in front of somebody sign their app into the sender's
/// account — and every camera that person then adds from the app would land in the sender's network.
/// </para>
/// </remarks>
public static class PairingLinkInbox
{
    private static readonly object Gate = new();
    private static StreqPairingLink? _pending;

    /// <summary>Raised on the UI thread each time a usable link arrives.</summary>
    public static event Action<StreqPairingLink>? Arrived;

    /// <summary>The link waiting to be used, if any. Stays until <see cref="Clear"/>.</summary>
    public static StreqPairingLink? Pending
    {
        get { lock (Gate) return _pending; }
    }

    /// <summary>
    /// Accepts anything a head was handed; returns false (and changes nothing) for what is not a
    /// pairing link, so a head can pass every argument through without sorting them first.
    /// </summary>
    public static bool Offer(string? text)
    {
        if (!IsLink(text) || !StreqPairingLink.TryParse(text, out var link))
            return false;

        lock (Gate) _pending = link;

        if (Dispatcher.UIThread.CheckAccess())
            Arrived?.Invoke(link);
        else
            Dispatcher.UIThread.Post(() => Arrived?.Invoke(link));
        return true;
    }

    /// <summary>Drops the pending link: it was used, or the person chose another way in.</summary>
    public static void Clear()
    {
        lock (Gate) _pending = null;
    }

    // A bare eight-character argument is not a pairing link — desktop heads get arbitrary argv.
    private static bool IsLink(string? text) =>
        (text ?? "").TrimStart().StartsWith(StreqPairingLink.Scheme + ":", StringComparison.OrdinalIgnoreCase);
}
