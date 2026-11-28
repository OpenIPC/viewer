using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using OpenIPC.Viewer.Core.Entities;
using OpenIPC.Viewer.Core.Platform;
using OpenIPC.Viewer.Core.Streq;

namespace OpenIPC.Viewer.Infrastructure.Streq;

// E0.3 — TOFU on the key the coordinator claims for a camera's node.
//
// Whose key: the node's own, and for a camera behind an edge the edge's — that camera has no key of
// its own, and the edge is what the hub talks to, so a swapped edge is a swapped everything behind
// it. The pin is kept under the id of the node the key belongs to.
//
// What is *not* a change: a node the list does not mention, a list that cannot be read, a node the
// cloud claims no key for and never did. Those are "nothing to compare", and the cloud paths go on as
// before. The first is deliberate — refusing video because the coordinator had a bad second would
// make every hiccup look like an attack — and it is also the hole in this: a coordinator that wanted
// to hide a swap could stop answering the list. Closing that is E1's job (the app holding the key
// itself), not a stricter reading of silence here.
//
// What *is* a change: a different fingerprint, or none at all for a node that had one — a client that
// skipped missing keys would let a swap through in two steps, drop the key and then add another.
//
// One question at a time: a grid opens a tile per camera and may resolve the same camera twice (SD
// and HD), and two dialogs about one key would be one too many. A key declined once stays declined
// until the app restarts, so a grid that re-activates every few seconds does not ask again on a timer.
public sealed class NodeKeyGuard : INodeKeyGuard, IDisposable
{
    private static readonly TimeSpan DefaultListTtl = TimeSpan.FromSeconds(30);

    private readonly IStreqClient _streq;
    private readonly ISecretsStore _secrets;
    private readonly INodeKeyStore _pins;
    private readonly INodeKeyPrompt _prompt;
    private readonly ILogger<NodeKeyGuard> _logger;
    private readonly TimeSpan _listTtl;
    private readonly Func<DateTimeOffset> _now;
    private readonly SemaphoreSlim _listLock = new(1, 1);
    private readonly SemaphoreSlim _decideLock = new(1, 1);
    private readonly ConcurrentDictionary<string, byte> _declined = new(StringComparer.Ordinal);
    // A reference, not a tuple: read without the lock, and a struct this size could tear.
    private volatile NodeList? _list;

    public NodeKeyGuard(
        IStreqClient streq,
        ISecretsStore secrets,
        INodeKeyStore pins,
        INodeKeyPrompt prompt,
        ILogger<NodeKeyGuard> logger,
        TimeSpan? listTtl = null,
        Func<DateTimeOffset>? now = null)
    {
        _streq = streq;
        _secrets = secrets;
        _pins = pins;
        _prompt = prompt;
        _logger = logger;
        _listTtl = listTtl ?? DefaultListTtl;
        _now = now ?? (() => DateTimeOffset.UtcNow);
    }

    public async Task<bool> IsTrustedAsync(Camera camera, CancellationToken ct)
    {
        var nodeId = await _secrets.GetAsync(StreqSecretKeys.CloudNodeId(camera.Id.ToString()), ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(nodeId))
            return true;

        var nodes = await NodesAsync(ct).ConfigureAwait(false);
        var node = nodes?.FirstOrDefault(n => string.Equals(n.Id, nodeId, StringComparison.Ordinal));
        if (node is null)
            return true;

        var (subject, presented) = KeyOf(node, nodes!);
        var pinned = await _pins.GetAsync(subject, ct).ConfigureAwait(false);

        if (pinned is null)
        {
            if (presented is not null)
            {
                await _pins.SetAsync(subject, presented, ct).ConfigureAwait(false);
                _logger.LogInformation("Pinned the key of node {Node}: {Fingerprint}.", subject, presented);
            }
            return true;
        }

        if (string.Equals(pinned, presented, StringComparison.Ordinal))
            return true;

        var declinedKey = $"{subject}|{presented}";
        if (_declined.ContainsKey(declinedKey))
            return false;

        await _decideLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // Somebody may have decided while this call waited for the lock.
            pinned = await _pins.GetAsync(subject, ct).ConfigureAwait(false);
            if (pinned is null || string.Equals(pinned, presented, StringComparison.Ordinal))
            {
                if (pinned is null && presented is not null)
                    await _pins.SetAsync(subject, presented, ct).ConfigureAwait(false);
                return true;
            }
            if (_declined.ContainsKey(declinedKey))
                return false;

            _logger.LogWarning(
                "The cloud claims a different key for node {Node}: pinned {Pinned}, now {Presented}.",
                subject, pinned, presented ?? "none");

            bool accepted;
            try
            {
                accepted = await _prompt.ConfirmChangedKeyAsync(camera.Name, pinned, presented, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // No answer is not a yes. Not remembered either: the next open may get a dialog up.
                _logger.LogWarning(ex, "Could not ask about the changed key of node {Node}.", subject);
                return false;
            }

            if (!accepted)
            {
                _declined[declinedKey] = 0;
                return false;
            }

            if (presented is null)
                await _pins.RemoveAsync(subject, ct).ConfigureAwait(false);
            else
                await _pins.SetAsync(subject, presented, ct).ConfigureAwait(false);
            _logger.LogInformation("Accepted the new key of node {Node}: {Fingerprint}.", subject, presented ?? "none");
            return true;
        }
        finally
        {
            _decideLock.Release();
        }
    }

    /// <summary>Which node's key speaks for this one, and what the cloud says that key is.</summary>
    private static (string Subject, string? Fingerprint) KeyOf(StreqNode node, IReadOnlyList<StreqNode> nodes)
    {
        if (node.KeyFingerprint is null && node.Capabilities?.FrontedBy is { } edgeId)
        {
            var edge = nodes.FirstOrDefault(n => string.Equals(n.Id, edgeId, StringComparison.Ordinal));
            if (edge is not null)
                return (edge.Id, edge.KeyFingerprint);
        }
        return (node.Id, node.KeyFingerprint);
    }

    private async Task<IReadOnlyList<StreqNode>?> NodesAsync(CancellationToken ct)
    {
        if (_list is { } cached && _now() - cached.At < _listTtl)
            return cached.Nodes;

        await _listLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_list is { } again && _now() - again.At < _listTtl)
                return again.Nodes;

            var nodes = await _streq.GetNodesAsync(networkId: null, ct).ConfigureAwait(false);
            _list = new NodeList(nodes, _now());
            return nodes;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogInformation(ex, "Could not read the node list; no key to compare this time.");
            return null;
        }
        finally
        {
            _listLock.Release();
        }
    }

    private sealed record NodeList(IReadOnlyList<StreqNode> Nodes, DateTimeOffset At);

    public void Dispose()
    {
        _listLock.Dispose();
        _decideLock.Dispose();
    }
}
