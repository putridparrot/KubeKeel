using KubePilot.Resources;
using static KubePilot.Core.Tests.FakeKubeApi;

namespace KubePilot.Core.Tests;

public class ClusterEventsTests
{
    private static ClusterEvent Event(string type, string reason, string message, string lastSeen, string kind = "Pod", string name = "web-1") =>
        ClusterEvents.Read(new KubeObject(Json($$$"""
            {"metadata":{"name":"{{{reason}}}.1","namespace":"shop"},"type":"{{{type}}}","reason":"{{{reason}}}","message":"{{{message}}}",
             "count":3,"lastTimestamp":"{{{lastSeen}}}","source":{"component":"kubelet"},
             "involvedObject":{"apiVersion":"v1","kind":"{{{kind}}}","name":"{{{name}}}","namespace":"shop"}}
            """), "Event", "v1"));

    private static readonly ClusterEvent[] Events =
    [
        Event("Normal", "Pulled", "Container image pulled", "2025-01-01T10:00:00Z"),
        Event("Warning", "BackOff", "Back-off restarting failed container", "2025-01-01T10:05:00Z"),
        Event("Warning", "FailedScheduling", "0/1 nodes are available: insufficient memory", "2025-01-01T09:00:00Z", "Pod", "api-1"),
    ];

    [Fact]
    public void Read_TakesTheInvolvedObjectAndSource()
    {
        var e = Events[1];

        Assert.Equal(("BackOff", 3L, "pod/web-1", "kubelet"), (e.Reason, e.Count, e.ObjectLabel, e.Source));
        Assert.True(e.IsWarning);
    }

    [Theory]
    [InlineData("Warning", "BackOff", true)]
    [InlineData("Warning", "FailedScheduling", true)]
    [InlineData("Warning", "Unhealthy", true)]
    [InlineData("Warning", "DNSConfigForming", false)] // a warning, not a failure
    [InlineData("Normal", "Pulled", false)]
    public void IsFailure_ForWarningsThatMeanSomethingBroke(string type, string reason, bool failure)
    {
        Assert.Equal(failure, Event(type, reason, "m", "2025-01-01T10:00:00Z").IsFailure);
    }

    [Fact]
    public void Filter_WarningsOnly_NewestFirst()
    {
        Assert.Equal(["BackOff", "FailedScheduling"], ClusterEvents.Filter(Events, warningsOnly: true, null).Select(e => e.Reason));
    }

    [Theory]
    [InlineData("backoff", "BackOff")]
    [InlineData("memory", "FailedScheduling")]
    [InlineData("pod/api", "FailedScheduling")]
    public void Filter_TextMatchesReasonMessageOrObject(string text, string reason)
    {
        Assert.Equal([reason], ClusterEvents.Filter(Events, warningsOnly: false, text).Select(e => e.Reason));
    }

    [Fact]
    public void ObjectLink_PointsAtTheObjectsList()
    {
        var pods = new ResourceType { Group = "", Version = "v1", Kind = "Pod", Plural = "pods", Namespaced = true, Verbs = ["list"] };
        var discovery = new DiscoveryResult([pods], []);

        Assert.Equal("/r/core/v1/pods?select=shop%2Fweb-1", ClusterEvents.ObjectLink(discovery, Events[0]));
        Assert.Null(ClusterEvents.ObjectLink(new DiscoveryResult([], []), Events[0]));
    }
}
