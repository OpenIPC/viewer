using System;

namespace OpenIPC.Viewer.Core.Streq;

/// <summary>
/// What to call a cloud node, the same way everywhere in the app and the same way the cloud panel
/// does: the name its owner gave it, else the name it gave itself at enrolment, else a short tag of
/// its id. One rule, so the camera list, the binding picker and the import never disagree.
/// </summary>
public static class StreqNodeNames
{
    /// <summary>The owner's name, else the node's own; null when it has neither.</summary>
    public static string? Given(StreqNode node)
    {
        if (!string.IsNullOrWhiteSpace(node.Name))
            return node.Name!.Trim();
        if (!string.IsNullOrWhiteSpace(node.Hostname))
            return node.Hostname!.Trim();
        return null;
    }

    /// <summary>
    /// <see cref="Given"/>, or <paramref name="nameFor"/> applied to <see cref="ShortTag"/> — the words
    /// around the tag are the app's to choose and translate; this layer has no strings of its own.
    /// </summary>
    public static string DisplayName(StreqNode node, Func<string, string> nameFor) =>
        Given(node) ?? nameFor(ShortTag(node.Id));

    /// <summary>
    /// <c>node_0ab4837889cd47f5a8b3acc64fdae91d</c> → <c>0ab483</c>: enough to tell a handful of
    /// cameras apart, short enough to read.
    /// </summary>
    public static string ShortTag(string nodeId)
    {
        var tail = nodeId.StartsWith("node_", StringComparison.Ordinal) ? nodeId.Substring(5) : nodeId;
        return tail.Length > 6 ? tail.Substring(0, 6) : tail;
    }
}
