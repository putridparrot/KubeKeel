using System.Net;
using KubeKeel.Api;
using KubeKeel.Metrics;

namespace KubeKeel.Core.Tests;

public class PrometheusMetricsTests
{
    private const string Operated = """
        {"items":[{"metadata":{"name":"prometheus-operated","namespace":"monitoring"},
                   "spec":{"ports":[{"name":"web","port":9090}]}}]}
        """;

    private const string Up = """{"status":"success","data":{"resultType":"vector","result":[]}}""";

    private static string Range(params (string Container, double[] Values)[] series) =>
        "{\"status\":\"success\",\"data\":{\"resultType\":\"matrix\",\"result\":[" +
        string.Join(",", series.Select(s => "{\"metric\":{\"container\":\"" + s.Container + "\"},\"values\":[" +
            string.Join(",", s.Values.Select((v, i) => $"[{1700000000 + i * 60},\"{v.ToString(System.Globalization.CultureInfo.InvariantCulture)}\"]")) + "]}")) +
        "]}}";

    private static string Instant(double value) =>
        "{\"status\":\"success\",\"data\":{\"resultType\":\"vector\",\"result\":[{\"metric\":{},\"value\":[1700000000,\"" +
        value.ToString(System.Globalization.CultureInfo.InvariantCulture) + "\"]}]}}";

    private static string Query(string path) => Uri.UnescapeDataString(path[(path.IndexOf("query=", StringComparison.Ordinal) + 6)..].Split('&')[0]);

    [Theory]
    [InlineData("monitoring/prometheus-operated:9090", "monitoring", "prometheus-operated", "9090", "http")]
    [InlineData("monitoring/prometheus-server", "monitoring", "prometheus-server", "9090", "http")]
    [InlineData("https://obs/prom:web", "obs", "prom", "web", "https")]
    [InlineData(" monitoring/prometheus:80/ ", "monitoring", "prometheus", "80", "http")]
    public void Endpoint_IsRead(string text, string ns, string service, string port, string scheme) =>
        Assert.Equal(new PrometheusEndpoint(ns, service, port, scheme), PrometheusEndpoint.Parse(text));

    [Theory]
    [InlineData("")]
    [InlineData("prometheus")]
    [InlineData("Monitoring/Prom")]
    [InlineData("monitoring/prom:90 90")]
    [InlineData("../etc/passwd")]
    public void Endpoint_IsRefusedWhenItIsNotOne(string text) => Assert.Null(PrometheusEndpoint.Parse(text));

    [Fact]
    public void ProxyPath_GoesThroughTheApiServer()
    {
        Assert.Equal("/api/v1/namespaces/monitoring/services/prometheus-operated:9090/proxy", new PrometheusEndpoint("monitoring", "prometheus-operated", "9090").ProxyBase);
        Assert.Equal("/api/v1/namespaces/obs/services/https:prom:web/proxy", new PrometheusEndpoint("obs", "prom", "web", "https").ProxyBase);
    }

    [Fact]
    public async Task FindsTheOperatorsPrometheus_ByItsLabel_AndChecksItAnswers()
    {
        var api = new FakeKubeApi
        {
            OnGet = path => path switch
            {
                _ when path.Contains("operated-prometheus%3Dtrue") => FakeKubeApi.Json(Operated),
                _ when path.StartsWith("/api/v1/services?") => FakeKubeApi.Json("""{"items":[]}"""),
                _ when path.EndsWith("/query?query=up") => FakeKubeApi.Json(Up),
                _ => throw new InvalidOperationException(path)
            }
        };
        var metrics = new PrometheusMetrics(_ => api, _ => null);

        Assert.Equal("monitoring/prometheus-operated:9090", (await metrics.EndpointAsync("dev"))?.ToString());
    }

    [Fact]
    public async Task LooksInTheUsualNamespaces_WhenListingAcrossTheClusterIsRefused()
    {
        var api = new FakeKubeApi
        {
            OnGet = path => path switch
            {
                _ when path.StartsWith("/api/v1/services?") => throw new KubeApiException(HttpStatusCode.Forbidden, "forbidden"),
                "/api/v1/namespaces/monitoring/services" => FakeKubeApi.Json("""
                    {"items":[{"metadata":{"name":"alertmanager-operated","namespace":"monitoring"},"spec":{"ports":[{"name":"web","port":9093}]}},
                              {"metadata":{"name":"prometheus-server","namespace":"monitoring"},"spec":{"ports":[{"name":"http","port":80}]}}]}
                    """),
                _ when path.StartsWith("/api/v1/namespaces/") && path.EndsWith("/services") => throw new KubeApiException(HttpStatusCode.Forbidden, "forbidden"),
                _ when path.EndsWith("/query?query=up") => FakeKubeApi.Json(Up),
                _ => throw new InvalidOperationException(path)
            }
        };
        var metrics = new PrometheusMetrics(_ => api, _ => null);

        Assert.Equal("monitoring/prometheus-server:80", (await metrics.EndpointAsync("dev"))?.ToString());
    }

    [Fact]
    public async Task NotFound_IsNotRemembered_SoAPrometheusStillStartingIsFoundLater()
    {
        var ready = false;
        var api = new FakeKubeApi
        {
            OnGet = path => path switch
            {
                _ when path.Contains("operated-prometheus%3Dtrue") => FakeKubeApi.Json(Operated),
                _ when path.StartsWith("/api/v1/services?") => FakeKubeApi.Json("""{"items":[]}"""),
                _ when path.EndsWith("/query?query=up") => ready
                    ? FakeKubeApi.Json(Up)
                    : throw new KubeApiException(HttpStatusCode.ServiceUnavailable, "no endpoints available for service \"prometheus-operated:9090\""),
                _ when path.StartsWith("/api/v1/namespaces/") => FakeKubeApi.Json("""{"items":[]}"""),
                _ => throw new InvalidOperationException(path)
            }
        };
        var metrics = new PrometheusMetrics(_ => api, _ => null);

        Assert.Null(await metrics.EndpointAsync("dev"));

        ready = true;
        Assert.Equal("monitoring/prometheus-operated:9090", (await metrics.EndpointAsync("dev"))?.ToString());

        var gets = api.Gets.Count;
        await metrics.EndpointAsync("dev");
        Assert.Equal(gets, api.Gets.Count); // found: remembered, not looked for again
    }

    [Fact]
    public async Task TheOverride_IsUsedWithoutLooking()
    {
        var api = new FakeKubeApi();
        var metrics = new PrometheusMetrics(_ => api, _ => "obs/thanos-query:9090");

        Assert.Equal("obs/thanos-query:9090", (await metrics.EndpointAsync("dev"))?.ToString());
        Assert.Empty(api.Gets);
    }

    [Fact]
    public async Task NoPrometheus_SaysSo()
    {
        var api = new FakeKubeApi { OnGet = path => path.Contains("/services") ? FakeKubeApi.Json("""{"items":[]}""") : throw new InvalidOperationException(path) };
        var metrics = new PrometheusMetrics(_ => api, _ => null);

        var result = await metrics.PodAsync("dev", "shop", "web-1", TimeSpan.FromHours(1));

        Assert.Null(result.Endpoint);
        Assert.Empty(result.Charts);
        Assert.Contains("No Prometheus", result.Problem);
    }

    [Fact]
    public async Task PodCharts_HaveALinePerContainer_AndRequestAndLimitLevels()
    {
        var api = new FakeKubeApi
        {
            OnGet = path =>
            {
                var query = path.Contains("/query") ? Query(path) : "";
                return path switch
                {
                    _ when path.Contains("/query_range") && query.Contains("container_cpu_usage_seconds_total") => FakeKubeApi.Json(Range(("app", [0.1, 0.2]), ("proxy", [0.01, 0.02]))),
                    _ when path.Contains("/query_range") => FakeKubeApi.Json(Range(("app", [100e6, 120e6]))),
                    _ when query.Contains("requests") && query.Contains("\"cpu\"") => FakeKubeApi.Json(Instant(0.25)),
                    _ when query.Contains("limits") && query.Contains("\"cpu\"") => FakeKubeApi.Json(Instant(0.5)),
                    _ when path.Contains("/query?") => FakeKubeApi.Json("""{"status":"success","data":{"result":[]}}"""),
                    _ => throw new InvalidOperationException(path)
                };
            }
        };
        var metrics = new PrometheusMetrics(_ => api, _ => "monitoring/prometheus-operated:9090");

        var result = await metrics.PodAsync("dev", "shop", "web-1", TimeSpan.FromHours(1));

        Assert.Null(result.Problem);
        var cpu = result.Charts.Single(c => c.Title == "CPU");
        Assert.Equal(["app", "proxy"], cpu.Series.Select(s => s.Name));
        Assert.Equal(0.2, cpu.Series[0].Points[^1].Value);
        Assert.Equal([("Request", 0.25), ("Limit", 0.5)], cpu.Levels);
        var memory = result.Charts.Single(c => c.Title == "Memory");
        Assert.Empty(memory.Levels); // no kube-state-metrics answer: just the usage

        var rangeQuery = Query(api.Gets.First(p => p.Contains("/query_range")));
        Assert.Contains("namespace=\"shop\",pod=\"web-1\"", rangeQuery);
        Assert.Contains("container!=\"POD\"", rangeQuery);
    }

    [Fact]
    public async Task NotAllowedToProxy_SaysWhichPermission()
    {
        var api = new FakeKubeApi { OnGet = _ => throw new KubeApiException(HttpStatusCode.Forbidden, "services \"prometheus-operated:9090\" is forbidden") };
        var metrics = new PrometheusMetrics(_ => api, _ => "monitoring/prometheus-operated:9090");

        var result = await metrics.NodeAsync("dev", "node-1", TimeSpan.FromHours(1));

        Assert.Contains("services/proxy", result.Problem);
    }

    [Theory]
    [InlineData("Deployment", "web", "web-8544ffd76c-bznb5", true)]
    [InlineData("Deployment", "web", "web-frontend-8544ffd76c-bznb5", false)] // another Deployment's pods
    [InlineData("Deployment", "web", "web-0", false)]
    [InlineData("StatefulSet", "cart-cache", "cart-cache-0", true)]
    [InlineData("StatefulSet", "cart-cache", "cart-cache-12", true)]
    [InlineData("StatefulSet", "cart-cache", "cart-cache-x", false)]
    [InlineData("DaemonSet", "agent", "agent-7xk2p", true)]
    [InlineData("Deployment", "api.v2", "apixv2-8544ffd76c-bznb5", false)] // a dot in the name is a dot
    public void PodNamePattern_MatchesThatWorkloadsPodsOnly(string kind, string name, string pod, bool matches)
    {
        var pattern = PrometheusMetrics.PodNamePattern(kind, name)!;

        // Prometheus anchors a regex match to the whole value
        Assert.Equal(matches, System.Text.RegularExpressions.Regex.IsMatch(pod, $"^(?:{pattern})$"));
    }

    [Fact]
    public void PodNamePattern_IsNullForKindsWithoutPods() => Assert.Null(PrometheusMetrics.PodNamePattern("Service", "web"));

    [Fact]
    public async Task WorkloadCharts_HaveALinePerPod_AndPerPodLevels()
    {
        var api = new FakeKubeApi
        {
            OnGet = path =>
            {
                var query = path.Contains("/query") ? Query(path) : "";
                return path switch
                {
                    _ when path.Contains("/query_range") => FakeKubeApi.Json(
                        "{\"status\":\"success\",\"data\":{\"result\":[" +
                        "{\"metric\":{\"pod\":\"web-8544ffd76c-aaaaa\"},\"values\":[[1700000000,\"0.1\"]]}," +
                        "{\"metric\":{\"pod\":\"web-8544ffd76c-bbbbb\"},\"values\":[[1700000000,\"0.2\"]]}]}}"),
                    _ when query.Contains("requests") && query.Contains("\"cpu\"") => FakeKubeApi.Json(Instant(0.25)),
                    _ when path.Contains("/query?") => FakeKubeApi.Json("""{"status":"success","data":{"result":[]}}"""),
                    _ => throw new InvalidOperationException(path)
                };
            }
        };
        var metrics = new PrometheusMetrics(_ => api, _ => "monitoring/prometheus-operated:9090");

        var result = await metrics.WorkloadAsync("dev", "Deployment", "shop", "web", TimeSpan.FromHours(1));

        var cpu = result.Charts.Single(c => c.Title == "CPU per pod");
        Assert.Equal(["web-8544ffd76c-aaaaa", "web-8544ffd76c-bbbbb"], cpu.Series.Select(s => s.Name));
        Assert.Equal([("Request", 0.25)], cpu.Levels);
        var rangeQuery = Query(api.Gets.First(p => p.Contains("/query_range")));
        Assert.Contains("pod=~\"web-[a-z0-9]{6,10}-[a-z0-9]{5}\"", rangeQuery);
        Assert.Contains("sum by (pod)", rangeQuery);
    }

    [Theory]
    [InlineData(0.25, MetricUnit.Cores, "250m")]
    [InlineData(1.5, MetricUnit.Cores, "1.5 cores")]
    [InlineData(512.0 * 1024 * 1024, MetricUnit.Bytes, "512 MiB")]
    [InlineData(2.5 * 1024 * 1024 * 1024, MetricUnit.Bytes, "2.5 GiB")]
    public void Values_ReadAsKubernetesWrites_Them(double value, MetricUnit unit, string expected) =>
        Assert.Equal(expected, PrometheusMetrics.Format(value, unit));
}
