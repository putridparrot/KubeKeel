using System.Text.Json;
using KubeKeel.Debugging;

namespace KubeKeel.Core.Tests;

public class DebugPodsTests
{
    private static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement.Clone();

    private static readonly Func<TimeSpan, CancellationToken, Task> NoDelay = (_, _) => Task.CompletedTask;

    [Fact]
    public void EphemeralPatch_AddsAKeepAliveContainer_TargetingTheChosenOne()
    {
        var patch = Json(DebugPods.EphemeralContainerPatch("debugger-abcde", "busybox:1.37", "app"));
        var container = patch.GetProperty("spec").GetProperty("ephemeralContainers")[0];

        Assert.Equal("debugger-abcde", container.GetProperty("name").GetString());
        Assert.Equal("busybox:1.37", container.GetProperty("image").GetString());
        Assert.Equal("app", container.GetProperty("targetContainerName").GetString());
        Assert.Equal("sh", container.GetProperty("command")[0].GetString());
        Assert.False(Json(DebugPods.EphemeralContainerPatch("d", "i", null)).GetProperty("spec").GetProperty("ephemeralContainers")[0]
            .TryGetProperty("targetContainerName", out _));
    }

    [Fact]
    public void NodePod_IsPrivileged_OnTheNode_WithItsRootAtHost_AndEndsItself()
    {
        var pod = Json(DebugPods.NodeDebugPod("node-debugger-n1-abcde", "ops", "n1", "busybox:1.37"));
        var spec = pod.GetProperty("spec");
        var container = spec.GetProperty("containers")[0];

        Assert.Equal("ops", pod.GetProperty("metadata").GetProperty("namespace").GetString());
        Assert.Equal("kubekeel", pod.GetProperty("metadata").GetProperty("labels").GetProperty(DebugPods.ManagedByLabel).GetString());
        Assert.Equal("n1", spec.GetProperty("nodeName").GetString());
        Assert.True(spec.GetProperty("hostPID").GetBoolean());
        Assert.True(spec.GetProperty("hostNetwork").GetBoolean());
        Assert.True(container.GetProperty("securityContext").GetProperty("privileged").GetBoolean());
        Assert.Equal("/host", container.GetProperty("volumeMounts")[0].GetProperty("mountPath").GetString());
        Assert.Equal("/", spec.GetProperty("volumes")[0].GetProperty("hostPath").GetProperty("path").GetString());
        Assert.Equal((long)DebugPods.NodePodLifetime.TotalSeconds, spec.GetProperty("activeDeadlineSeconds").GetInt64());
        Assert.Equal("Exists", spec.GetProperty("tolerations")[0].GetProperty("operator").GetString());
    }

    [Theory]
    [InlineData("debugger")]
    [InlineData("node-debugger-ip-10-0-1-23.eu-west-1.compute.internal")]
    [InlineData("node-debugger-a-very-long-node-name-that-goes-on-and-on-past-the-dns-label-limit")]
    public void NewName_IsAValidPodName(string prefix)
    {
        var name = DebugPods.NewName(prefix);

        Assert.True(name.Length <= 63);
        Assert.Matches("^[a-z0-9]([-a-z0-9]*[a-z0-9])?$", name);
        Assert.NotEqual(name, DebugPods.NewName(prefix));
    }

    [Theory]
    [InlineData("""{"status":{"ephemeralContainerStatuses":[{"name":"d","state":{"running":{}}}]}}""", DebugPods.StartState.Running)]
    [InlineData("""{"status":{"ephemeralContainerStatuses":[{"name":"d","state":{"waiting":{"reason":"ContainerCreating"}}}]}}""", DebugPods.StartState.Waiting)]
    [InlineData("""{"status":{"ephemeralContainerStatuses":[{"name":"d","state":{"waiting":{"reason":"ImagePullBackOff","message":"not found"}}}]}}""", DebugPods.StartState.Failed)]
    [InlineData("""{"status":{"ephemeralContainerStatuses":[{"name":"other","state":{"running":{}}}]}}""", DebugPods.StartState.Waiting)]
    [InlineData("""{"status":{}}""", DebugPods.StartState.Waiting)]
    public void EphemeralState_ReadsTheContainersStatus(string pod, DebugPods.StartState expected) =>
        Assert.Equal(expected, DebugPods.EphemeralState(Json(pod), "d").State);

    [Fact]
    public void PodState_ExplainsWhyItIsntRunningYet()
    {
        var (state, detail) = DebugPods.PodState(Json("""
            {"status":{"phase":"Pending","conditions":[{"type":"PodScheduled","status":"False","message":"0/3 nodes are available"}]}}
            """));

        Assert.Equal(DebugPods.StartState.Waiting, state);
        Assert.Equal("0/3 nodes are available", detail);
        Assert.Equal(DebugPods.StartState.Failed, DebugPods.PodState(Json("""{"status":{"phase":"Failed","message":"DeadlineExceeded"}}""")).State);
    }

    [Fact]
    public async Task StartEphemeral_PatchesTheSubresource_AndWaitsUntilRunning()
    {
        var api = new FakeKubeApi();
        string? name = null;
        var polls = 0;
        api.OnPatch = patch =>
        {
            name = Json(patch.Body).GetProperty("spec").GetProperty("ephemeralContainers")[0].GetProperty("name").GetString();
            return Json("{}");
        };
        api.OnGet = _ => Json(++polls < 3
            ? $$$$"""{"status":{"ephemeralContainerStatuses":[{"name":"{{{{name}}}}","state":{"waiting":{"reason":"ContainerCreating"}}}]}}"""
            : $$$$"""{"status":{"ephemeralContainerStatuses":[{"name":"{{{{name}}}}","state":{"running":{}}}]}}""");

        var started = await DebugPods.StartEphemeralAsync(api, "shop", "web-1", "busybox:1.37", "app", delay: NoDelay);

        Assert.Equal(name, started);
        var request = Assert.Single(api.Patches);
        Assert.Equal("/api/v1/namespaces/shop/pods/web-1/ephemeralcontainers", request.Path);
        Assert.Equal("application/strategic-merge-patch+json", request.ContentType);
        Assert.Equal(3, polls);
    }

    [Fact]
    public async Task StartNodePod_ThatFailsToStart_IsDeleted()
    {
        var api = new FakeKubeApi
        {
            OnGet = _ => Json("""{"status":{"phase":"Pending","containerStatuses":[{"name":"debugger","state":{"waiting":{"reason":"ErrImagePull","message":"no such image"}}}]}}""")
        };

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            DebugPods.StartNodePodAsync(api, "ops", "n1", "nope:1", delay: NoDelay));

        Assert.Contains("no such image", error.Message);
        var requests = api.Requests.ToList();
        Assert.Equal(["POST", "DELETE"], requests.Select(r => r.Method));
        Assert.Equal("/api/v1/namespaces/ops/pods", requests[0].Path);
        Assert.StartsWith("/api/v1/namespaces/ops/pods/node-debugger-n1-", requests[1].Path);
    }

    [Theory]
    [InlineData(null, null, DebugImages.Busybox)]
    [InlineData("busybox", null, DebugImages.Busybox)]
    [InlineData("alpine", null, DebugImages.Alpine)]
    [InlineData("custom", " registry.example.com/tools@sha256:abc ", "registry.example.com/tools@sha256:abc")]
    [InlineData("custom", "", DebugImages.Busybox)] // nothing entered: the safe default
    public void Image_ComesFromTheSetting(string? choice, string? custom, string expected) =>
        Assert.Equal(expected, DebugImages.Resolve(choice, custom));
}
