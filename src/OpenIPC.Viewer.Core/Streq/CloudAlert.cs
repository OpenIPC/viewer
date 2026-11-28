using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace OpenIPC.Viewer.Core.Streq;

/// <summary>
/// One push from the cloud's notification service, read out of its <c>PushData</c> — a flat map of
/// strings (notify-openapi.yaml): a camera went quiet or came back, or the detector saw a person or
/// a car at it.
/// </summary>
/// <remarks>
/// <see cref="Title"/> and <see cref="Body"/> arrive ready, in the account's language, and are shown
/// as they are. The frame of a detection does not ride in the push: <see cref="NodeEventId"/> is the
/// key the app fetches it with, using its own session.
/// <para>
/// Round-trips through <see cref="ToData"/>, which is how a head carries it from the notification
/// into the app when somebody taps it.
/// </para>
/// </remarks>
public sealed record CloudAlert(
    string Type,
    string Title,
    string? Body,
    DateTimeOffset At,
    string? EventId = null,
    string? NodeId = null,
    string? NodeName = null,
    IReadOnlyList<string>? Labels = null,
    string? NodeEventId = null,
    string? Count = null)
{
    public const string DetectionType = "node.detection";
    public const string OfflineType = "node.offline";
    public const string OnlineType = "node.online";

    /// <summary>A detection that names the frame it was found in, i.e. one worth opening.</summary>
    public bool IsDetection =>
        Type == DetectionType && !string.IsNullOrEmpty(NodeId) && !string.IsNullOrEmpty(NodeEventId);

    /// <summary>
    /// Reads a push. False — and nothing to show — when the two fields every push carries are not
    /// there. Fields this version does not know are ignored, so a newer cloud does not silence an
    /// older app.
    /// </summary>
    public static bool TryParse(IReadOnlyDictionary<string, string> data, out CloudAlert alert)
    {
        alert = null!;
        if (data is null)
            return false;

        var type = Get(data, "type");
        var title = Get(data, "title");
        if (type is null || title is null)
            return false;

        // A push whose time is missing or unreadable is still worth showing; "now" is a fair stand-in,
        // since it was sent seconds ago.
        var at = DateTimeOffset.TryParse(
            Get(data, "at"), CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed)
            ? parsed
            : DateTimeOffset.UtcNow;

        var labels = (Get(data, "labels") ?? "")
            .Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Trim())
            .Where(l => l.Length > 0)
            .ToList();

        alert = new CloudAlert(
            type, title, Get(data, "body"), at,
            EventId: Get(data, "eventId"),
            NodeId: Get(data, "nodeId"),
            NodeName: Get(data, "nodeName"),
            Labels: labels,
            NodeEventId: Get(data, "nodeEventId"),
            Count: Get(data, "count"));
        return true;
    }

    /// <summary>The same map <see cref="TryParse"/> reads — the fields that are set, nothing else.</summary>
    public IReadOnlyDictionary<string, string> ToData()
    {
        var data = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["v"] = "1",
            ["type"] = Type,
            ["title"] = Title,
            ["at"] = At.ToString("O", CultureInfo.InvariantCulture),
        };
        Put(data, "body", Body);
        Put(data, "eventId", EventId);
        Put(data, "nodeId", NodeId);
        Put(data, "nodeName", NodeName);
        Put(data, "nodeEventId", NodeEventId);
        Put(data, "count", Count);
        if (Labels is { Count: > 0 })
            data["labels"] = string.Join(",", Labels);
        return data;
    }

    private static string? Get(IReadOnlyDictionary<string, string> data, string key) =>
        data.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value) ? value : null;

    private static void Put(IDictionary<string, string> data, string key, string? value)
    {
        if (!string.IsNullOrEmpty(value))
            data[key] = value!;
    }
}
