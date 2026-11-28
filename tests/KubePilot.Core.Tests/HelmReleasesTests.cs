using System.IO.Compression;
using System.Net;
using System.Text;
using KubePilot.Api;
using KubePilot.Helm;
using KubePilot.Resources;
using static KubePilot.Core.Tests.FakeKubeApi;

namespace KubePilot.Core.Tests;

public class HelmReleasesTests
{
    private static string ReleaseJson(string name, int revision, string status, string values = "{}") => $$$"""
        {"name":"{{{name}}}","namespace":"shop","version":{{{revision}}},
         "info":{"status":"{{{status}}}","first_deployed":"2025-01-01T00:00:00Z","last_deployed":"2025-01-0{{{revision}}}T00:00:00Z",
                 "description":"Upgrade complete","notes":"Visit http://web"},
         "chart":{"metadata":{"name":"web","version":"1.{{{revision}}}.0","appVersion":"2.0"}},
         "config":{{{values}}},"manifest":"apiVersion: v1\nkind: Service\n"}
        """;

    // what Helm writes: base64(gzip(json))
    private static string HelmEncode(string json)
    {
        using var buffer = new MemoryStream();
        using (var gzip = new GZipStream(buffer, CompressionLevel.Fastest, leaveOpen: true))
        {
            gzip.Write(Encoding.UTF8.GetBytes(json));
        }

        return Convert.ToBase64String(buffer.ToArray());
    }

    private static string B64(string text) => Convert.ToBase64String(Encoding.UTF8.GetBytes(text));

    private static string SecretItem(string name, int revision, string status) =>
        $$$"""{"metadata":{"name":"sh.helm.release.v1.{{{name}}}.v{{{revision}}}","namespace":"shop","labels":{"owner":"helm"}},"type":"helm.sh/release.v1","data":{"release":"{{{B64(HelmEncode(ReleaseJson(name, revision, status)))}}}"}}""";

    [Fact]
    public void FromSecret_DecodesBothBase64LayersAndGzip()
    {
        var secret = new KubeObject(Json(SecretItem("web", 2, "deployed")), "Secret", "v1");

        var release = HelmReleases.FromStorage(secret, "Secret")!;

        Assert.Equal(("web", "shop", 2, "deployed"), (release.Name, release.Namespace, release.Revision, release.Status));
        Assert.Equal(("web-1.2.0", "2.0"), (release.ChartLabel, release.AppVersion));
        Assert.Equal("Visit http://web", release.Notes);
        Assert.Contains("kind: Service", release.Manifest);
        Assert.Equal("", release.Values); // no user values
        Assert.Equal(new DateTimeOffset(2025, 1, 2, 0, 0, 0, TimeSpan.Zero), release.LastDeployed);
    }

    [Fact]
    public void FromConfigMap_HasOnlyHelmsEncoding()
    {
        var json = ReleaseJson("web", 1, "deployed", values: """{"replicas":3,"image":{"tag":"1.0"}}""");
        var configMap = new KubeObject(Json($$$"""{"metadata":{"name":"sh.helm.release.v1.web.v1","namespace":"shop"},"data":{"release":"{{{HelmEncode(json)}}}"}}"""), "ConfigMap", "v1");

        var release = HelmReleases.FromStorage(configMap, "ConfigMap")!;

        Assert.Contains("replicas: 3", release.Values);
        Assert.Contains("tag: \"1.0\"", release.Values); // stays a string
    }

    [Fact]
    public void Decode_AcceptsUncompressedJson()
    {
        Assert.Equal("web", HelmReleases.Decode(B64(ReleaseJson("web", 1, "deployed")), "ConfigMap", "x").Name);
    }

    [Fact]
    public void ManifestObjects_ReadsEachDocument()
    {
        const string manifest = """
            ---
            # Source: web/templates/service.yaml
            apiVersion: v1
            kind: Service
            metadata:
              name: web
            ---
            apiVersion: apps/v1
            kind: Deployment
            metadata:
              name: web
              namespace: other
            ---
            # an empty document
            """;

        var objects = HelmReleases.ManifestObjects(manifest);

        Assert.Equal([new ManifestObject("v1", "Service", "web", null), new ManifestObject("apps/v1", "Deployment", "web", "other")], objects);
    }

    [Fact]
    public void ManifestObjects_InvalidYaml_IsEmpty()
    {
        Assert.Empty(HelmReleases.ManifestObjects("kind: [unclosed"));
    }

    [Fact]
    public void FromStorage_Garbage_IsNull()
    {
        var secret = new KubeObject(Json("""{"metadata":{"name":"x"},"data":{"release":"bm90IGEgcmVsZWFzZQ=="}}"""), "Secret", "v1");

        Assert.Null(HelmReleases.FromStorage(secret, "Secret"));
    }

    [Fact]
    public async Task List_GroupsRevisions_NewestFirst_AndToleratesForbiddenConfigMaps()
    {
        var api = new FakeKubeApi
        {
            OnGet = path => path switch
            {
                "/api/v1/namespaces/shop/secrets?labelSelector=owner%3Dhelm" => Json($$"""
                    {"items":[{{SecretItem("web", 1, "superseded")}},{{SecretItem("web", 3, "deployed")}},{{SecretItem("web", 2, "superseded")}},{{SecretItem("api", 1, "failed")}}]}
                    """),
                "/api/v1/namespaces/shop/configmaps?labelSelector=owner%3Dhelm" => throw new KubeApiException(HttpStatusCode.Forbidden, "forbidden"),
                _ => throw new InvalidOperationException(path)
            }
        };

        var releases = await HelmReleases.ListAsync(api, "shop");

        Assert.Equal(["api", "web"], releases.Select(r => r.Latest.Name));
        Assert.True(releases[0].Latest.IsFailed);
        Assert.Equal([3, 2, 1], releases[1].Revisions.Select(r => r.Revision));
        Assert.Equal("deployed", releases[1].Latest.Status);
    }

    [Fact]
    public async Task List_BothForbidden_Throws()
    {
        var api = new FakeKubeApi { OnGet = _ => throw new KubeApiException(HttpStatusCode.Forbidden, "secrets is forbidden") };

        var error = await Assert.ThrowsAsync<KubeApiException>(() => HelmReleases.ListAsync(api, null));

        Assert.Equal("secrets is forbidden", error.Message);
    }
}
