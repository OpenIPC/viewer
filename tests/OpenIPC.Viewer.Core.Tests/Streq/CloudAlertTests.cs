using OpenIPC.Viewer.Core.Streq;

namespace OpenIPC.Viewer.Core.Tests.Streq;

// PushData is a flat map of strings (notify-openapi.yaml). The app reads what it knows, ignores what
// it does not, and carries the alert from the notification into the app through the same map.
public sealed class CloudAlertTests
{
    private static Dictionary<string, string> Detection() => new()
    {
        ["v"] = "1",
        ["type"] = "node.detection",
        ["title"] = "Person at Gate",
        ["body"] = "Gate · 21:14",
        ["at"] = "2026-10-14T18:14:05Z",
        ["eventId"] = "evt_9",
        ["nodeId"] = "node_7",
        ["nodeName"] = "Gate",
        ["labels"] = "person, vehicle",
        ["nodeEventId"] = "nev_42",
        ["url"] = "https://panel.test/#device=dev_1",
    };

    [Fact]
    public void A_detection_names_its_frame()
    {
        Assert.True(CloudAlert.TryParse(Detection(), out var alert));

        Assert.True(alert.IsDetection);
        Assert.Equal("Person at Gate", alert.Title);
        Assert.Equal("Gate · 21:14", alert.Body);
        Assert.Equal("node_7", alert.NodeId);
        Assert.Equal("nev_42", alert.NodeEventId);
        Assert.Equal(new[] { "person", "vehicle" }, alert.Labels);
        Assert.Equal(new DateTimeOffset(2026, 10, 14, 18, 14, 5, TimeSpan.Zero), alert.At);
    }

    [Fact]
    public void Offline_is_an_alert_but_not_one_with_a_frame()
    {
        var data = new Dictionary<string, string>
        {
            ["v"] = "1", ["type"] = "node.offline", ["title"] = "Gate is offline",
            ["at"] = "2026-10-14T18:14:05Z", ["nodeId"] = "node_7", ["lastSeenAt"] = "2026-10-14T18:10:00Z",
        };

        Assert.True(CloudAlert.TryParse(data, out var alert));
        Assert.False(alert.IsDetection);
        Assert.Empty(alert.Labels!);
    }

    [Fact]
    public void A_detection_without_its_event_id_has_nothing_to_open()
    {
        var data = Detection();
        data.Remove("nodeEventId");

        Assert.True(CloudAlert.TryParse(data, out var alert));
        Assert.False(alert.IsDetection);
    }

    [Theory]
    [InlineData("type")]
    [InlineData("title")]
    public void Without_type_or_title_there_is_nothing_to_show(string missing)
    {
        var data = Detection();
        data.Remove(missing);

        Assert.False(CloudAlert.TryParse(data, out _));
    }

    [Fact]
    public void An_unreadable_time_still_shows_the_alert()
    {
        var data = Detection();
        data["at"] = "yesterday-ish";

        Assert.True(CloudAlert.TryParse(data, out var alert));
        Assert.True(DateTimeOffset.UtcNow - alert.At < TimeSpan.FromMinutes(1));
    }

    [Fact]
    public void It_survives_the_trip_through_the_notification()
    {
        Assert.True(CloudAlert.TryParse(Detection(), out var sent));

        Assert.True(CloudAlert.TryParse(sent.ToData(), out var tapped));

        Assert.Equal(sent.Type, tapped.Type);
        Assert.Equal(sent.Title, tapped.Title);
        Assert.Equal(sent.Body, tapped.Body);
        Assert.Equal(sent.At, tapped.At);
        Assert.Equal(sent.NodeId, tapped.NodeId);
        Assert.Equal(sent.NodeName, tapped.NodeName);
        Assert.Equal(sent.NodeEventId, tapped.NodeEventId);
        Assert.Equal(sent.Labels, tapped.Labels);
        Assert.True(tapped.IsDetection);
    }
}
