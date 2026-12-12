using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using KubeKeel.Api;
using KubeKeel.Clusters;

namespace KubeKeel.Metrics;

/// <summary>
/// Where a cluster's Prometheus answers: a Service, reached through the API server's service proxy
/// (<c>/api/v1/namespaces/{ns}/services/{scheme}:{name}:{port}/proxy/</c>), so no port-forward and no extra
/// credentials: the user's own permission to proxy to that Service is what's needed.
/// </summary>
public sealed record PrometheusEndpoint(string Namespace, string Service, string Port, string Scheme = "http")
{
    public string ProxyBase => $"/api/v1/namespaces/{Uri.EscapeDataString(Namespace)}/services/{(Scheme == "https" ? "https:" : "")}{Uri.EscapeDataString(Service)}:{Uri.EscapeDataString(Port)}/proxy";

    /// <summary>"monitoring/prometheus-operated:9090", as shown and as typed in the override.</summary>
    public override string ToString() => $"{Namespace}/{Service}:{Port}";

    /// <summary>Reads "namespace/service:port" (or "namespace/service", port 9090); null when it doesn't look like one.</summary>
    public static PrometheusEndpoint? Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var scheme = "http";
        text = text.Trim();
        if (text.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            scheme = "https";
            text = text[8..];
        }
        else if (text.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
        {
            text = text[7..];
        }

        var slash = text.IndexOf('/');
        if (slash <= 0)
        {
            return null;
        }

        var ns = text[..slash];
        var rest = text[(slash + 1)..].TrimEnd('/');
        var colon = rest.LastIndexOf(':');
        var (service, port) = colon > 0 ? (rest[..colon], rest[(colon + 1)..]) : (rest, "9090");
        bool Name(string s) => s.Length is > 0 and <= 253 && s.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c is '-' or '.');
        return Name(ns) && Name(service) && port.Length > 0 && port.All(c => char.IsAsciiLetterOrDigit(c) || c == '-')
            ? new PrometheusEndpoint(ns, service, port, scheme)
            : null;
    }
}

/// <summary>One line of a chart: a name (a container, "usage") and its values over time.</summary>
public sealed record MetricSeries(string Name, IReadOnlyList<(DateTimeOffset Time, double Value)> Points);

/// <summary>A chart's worth: the lines, and the levels drawn across it (request, limit, allocatable).</summary>
public sealed record MetricChart(string Title, MetricUnit Unit, IReadOnlyList<MetricSeries> Series, IReadOnlyList<(string Name, double Value)> Levels);

public enum MetricUnit
{
    Cores,
    Bytes
}

/// <summary>A pod's or node's charts, or why there are none.</summary>
public sealed record MetricsResult(PrometheusEndpoint? Endpoint, IReadOnlyList<MetricChart> Charts, string? Problem = null);

/// <summary>
/// CPU and memory over time from the cluster's Prometheus (Lens's charts), where it has one: found by itself (the
/// usual installs: Prometheus Operator / kube-prometheus-stack, the prometheus Helm chart), or set per context.
/// Usage comes from cAdvisor (container_cpu_usage_seconds_total, container_memory_working_set_bytes), requests,
/// limits and allocatable from kube-state-metrics; a chart whose metrics aren't there is simply left out.
/// </summary>
public sealed class PrometheusMetrics
{
    // the usual installs, by label; the Service with a web port wins
    private static readonly string[] Selectors =
    [
        "operated-prometheus=true",                 // Prometheus Operator: prometheus-operated
        "app.kubernetes.io/name=prometheus",        // prometheus Helm chart (recent), many others
        "app=kube-prometheus-stack-prometheus",     // kube-prometheus-stack
        "app=prometheus",                           // prometheus Helm chart (older)
    ];

    // where to look by name when listing Services across the cluster isn't allowed
    private static readonly string[] Namespaces = ["monitoring", "prometheus", "kube-prometheus-stack", "observability", "prometheus-system", "default"];

    private readonly Func<string, IKubeApi> _apiFor;
    private readonly Func<string, string?> _override;
    private readonly ConcurrentDictionary<string, Task<PrometheusEndpoint?>> _found = new(StringComparer.Ordinal);

    /// <param name="apiFor">The API for a context.</param>
    /// <param name="endpointOverride">A context's Prometheus as set by the user ("namespace/service:port"), if any.</param>
    public PrometheusMetrics(Func<string, IKubeApi> apiFor, Func<string, string?> endpointOverride)
    {
        _apiFor = apiFor;
        _override = endpointOverride;
    }

    /// <summary>Forgets what was found (after a refresh, or the override changed).</summary>
    public void Forget(string context) => _found.TryRemove(context, out _);

    /// <summary>The context's Prometheus: the override, else one found (looked for once, then remembered); null if none.</summary>
    public async Task<PrometheusEndpoint?> EndpointAsync(string context, CancellationToken cancellationToken = default)
    {
        if (PrometheusEndpoint.Parse(_override(context)) is { } set)
        {
            return set;
        }

        // callers at the same time share one search; a Prometheus found is remembered
        var search = _found.GetOrAdd(context, c => FindAsync(_apiFor(c), CancellationToken.None));
        try
        {
            return await search.WaitAsync(cancellationToken);
        }
        finally
        {
            // not found (or failed) isn't remembered: Prometheus may still be starting (a fresh install takes minutes)
            // or be installed later, and the next look should see it
            if (search.IsCompleted && (!search.IsCompletedSuccessfully || search.Result is null))
            {
                _found.TryRemove(new KeyValuePair<string, Task<PrometheusEndpoint?>>(context, search));
            }
        }
    }

    // ---------- finding ----------

    private static async Task<PrometheusEndpoint?> FindAsync(IKubeApi api, CancellationToken cancellationToken)
    {
        var candidates = new List<PrometheusEndpoint>();
        foreach (var selector in Selectors)
        {
            try
            {
                var list = await api.GetAsync($"/api/v1/services?labelSelector={Uri.EscapeDataString(selector)}", cancellationToken);
                candidates.AddRange(Endpoints(list));
            }
            catch (KubeApiException e) when ((int)e.StatusCode is 403 or 404)
            {
                // not allowed cluster-wide: look in the usual namespaces below
            }
        }

        if (candidates.Count == 0)
        {
            foreach (var ns in Namespaces)
            {
                try
                {
                    var list = await api.GetAsync($"/api/v1/namespaces/{ns}/services", cancellationToken);
                    candidates.AddRange(Endpoints(list).Where(e => e.Service.Contains("prometheus", StringComparison.Ordinal)
                                                                   && !e.Service.Contains("alertmanager", StringComparison.Ordinal)
                                                                   && !e.Service.Contains("exporter", StringComparison.Ordinal)
                                                                   && !e.Service.Contains("operator", StringComparison.Ordinal)
                                                                   && !e.Service.Contains("pushgateway", StringComparison.Ordinal)));
                }
                catch (KubeApiException)
                {
                }
            }
        }

        // the first that answers a query is it
        foreach (var candidate in candidates.DistinctBy(c => c.ToString()).OrderBy(Rank))
        {
            try
            {
                var answer = await api.GetAsync($"{candidate.ProxyBase}/api/v1/query?query=up", cancellationToken);
                if (answer.TryGetProperty("status", out var status) && status.GetString() == "success")
                {
                    return candidate;
                }
            }
            catch (Exception e) when (e is KubeApiException or JsonException or HttpRequestException)
            {
            }
        }

        return null;
    }

    // prometheus-operated (the operator's) and *-prometheus first; anything with "thanos" or "agent" last
    private static int Rank(PrometheusEndpoint e) =>
        e.Service == "prometheus-operated" ? 0
        : e.Service.EndsWith("-prometheus", StringComparison.Ordinal) || e.Service == "prometheus-server" || e.Service == "prometheus" ? 1
        : e.Service.Contains("thanos", StringComparison.Ordinal) || e.Service.Contains("agent", StringComparison.Ordinal) ? 3
        : 2;

    private static IEnumerable<PrometheusEndpoint> Endpoints(JsonElement list)
    {
        foreach (var service in list.TryGetProperty("items", out var items) ? items.EnumerateArray() : Enumerable.Empty<JsonElement>())
        {
            var metadata = service.GetProperty("metadata");
            var name = metadata.GetProperty("name").GetString() ?? "";
            var ns = metadata.GetProperty("namespace").GetString() ?? "";
            var ports = service.TryGetProperty("spec", out var spec) && spec.TryGetProperty("ports", out var p) ? p.EnumerateArray().ToList() : [];

            // the web port: named so, else 9090, else the only one
            var port = ports.FirstOrDefault(x => x.TryGetProperty("name", out var n) && n.GetString() is "web" or "http-web" or "http")
                is { ValueKind: JsonValueKind.Object } named
                ? named
                : ports.FirstOrDefault(x => x.TryGetProperty("port", out var n) && n.GetInt32() == 9090) is { ValueKind: JsonValueKind.Object } usual
                    ? usual
                    : ports.Count == 1 ? ports[0] : default;
            if (port.ValueKind == JsonValueKind.Object && name.Length > 0 && ns.Length > 0)
            {
                yield return new PrometheusEndpoint(ns, name, port.GetProperty("port").GetInt32().ToString(CultureInfo.InvariantCulture));
            }
        }
    }

    // ---------- charts ----------

    public async Task<MetricsResult> PodAsync(string context, string ns, string pod, TimeSpan range, CancellationToken cancellationToken = default)
    {
        var selector = $"namespace=\"{Escape(ns)}\",pod=\"{Escape(pod)}\"";

        // the pod's request or limit: the containers' sum, only when every container sets one (else the sum would
        // understate it, and a pod with an unlimited container has no limit)
        string Total(string metric, string resource)
        {
            var values = $"{metric}{{{selector},resource=\"{resource}\"}}";
            return $"sum({values}) and on() (count({values}) == count(kube_pod_container_info{{{selector}}}))";
        }

        // a line per container; where the runtime reports only the pod's cgroup (Docker Desktop's cri-dockerd), one
        // line for the whole pod instead ("or on()": the second only when the first has nothing at all)
        string Usage(string metric, string window) =>
            $"sum by (container) ({Rate(metric, $"{selector},container!=\"\",container!=\"POD\"", window)})" +
            $" or on() label_replace(sum({Rate(metric, $"{selector},{PodCgroup}", window)}), \"container\", \"pod\", \"\", \"\")";

        return await ChartsAsync(context, range, cancellationToken, (window) =>
        [
            ("CPU", MetricUnit.Cores, Usage("container_cpu_usage_seconds_total", window),
                [("Request", Total("kube_pod_container_resource_requests", "cpu")),
                 ("Limit", Total("kube_pod_container_resource_limits", "cpu"))]),
            ("Memory", MetricUnit.Bytes, Usage("container_memory_working_set_bytes", window),
                [("Request", Total("kube_pod_container_resource_requests", "memory")),
                 ("Limit", Total("kube_pod_container_resource_limits", "memory"))]),
        ]);
    }

    /// <summary>
    /// The pods a workload makes, as a Prometheus regex on their names (Kubernetes names them predictably):
    /// a Deployment's "name-&lt;rs hash&gt;-&lt;id&gt;", a StatefulSet's "name-&lt;ordinal&gt;", a DaemonSet's, ReplicaSet's or
    /// Job's "name-&lt;id&gt;". Past pods match too, so a rollout shows as old lines ending and new ones starting.
    /// Null for kinds it doesn't know.
    /// </summary>
    public static string? PodNamePattern(string kind, string name)
    {
        // a name is a DNS subdomain: its dots are literal in the regex
        var literal = name.Replace(".", "[.]", StringComparison.Ordinal);
        return kind switch
        {
            "Deployment" => $"{literal}-[a-z0-9]{{6,10}}-[a-z0-9]{{5}}",
            "StatefulSet" => $"{literal}-[0-9]+",
            "DaemonSet" or "ReplicaSet" or "Job" => $"{literal}-[a-z0-9]{{5}}",
            _ => null
        };
    }

    /// <summary>A workload's pods' CPU and memory, a line per pod, with one pod's request and limit as levels.</summary>
    public async Task<MetricsResult> WorkloadAsync(string context, string kind, string ns, string name, TimeSpan range, CancellationToken cancellationToken = default)
    {
        if (PodNamePattern(kind, name) is not { } pattern)
        {
            return new MetricsResult(null, [], $"There are no metrics for a {kind}.");
        }

        var selector = $"namespace=\"{Escape(ns)}\",pod=~\"{Escape(pattern)}\"";

        // a line per pod; where the runtime reports only pods' cgroups (Docker Desktop), the same from those
        string Usage(string metric, string window) =>
            $"sum by (pod) ({Rate(metric, $"{selector},container!=\"\",container!=\"POD\"", window)})" +
            $" or on() sum by (pod) ({Rate(metric, $"{selector},{PodCgroup}", window)})";

        // one pod's request or limit (they share the template): its containers' sum, when every container sets one
        string PerPod(string metric, string resource)
        {
            var values = $"{metric}{{{selector},resource=\"{resource}\"}}";
            return $"max(sum by (pod) ({values})) and on() (count({values}) == count(kube_pod_container_info{{{selector}}}))";
        }

        return await ChartsAsync(context, range, cancellationToken, window =>
        [
            ("CPU per pod", MetricUnit.Cores, Usage("container_cpu_usage_seconds_total", window),
                [("Request", PerPod("kube_pod_container_resource_requests", "cpu")),
                 ("Limit", PerPod("kube_pod_container_resource_limits", "cpu"))]),
            ("Memory per pod", MetricUnit.Bytes, Usage("container_memory_working_set_bytes", window),
                [("Request", PerPod("kube_pod_container_resource_requests", "memory")),
                 ("Limit", PerPod("kube_pod_container_resource_limits", "memory"))]),
        ]);
    }

    public async Task<MetricsResult> NodeAsync(string context, string node, TimeSpan range, CancellationToken cancellationToken = default)
    {
        // cAdvisor's root cgroup (id="/") is the whole node; installs label it with the node's name differently. Where
        // it isn't scraped (Docker Desktop), the pods' cgroups on the node add up to what they use: a line "pods"
        string Usage(string metric, string window)
        {
            string Root(string label) => $"sum({Rate(metric, $"id=\"/\",{label}=\"{Escape(node)}\"", window)})";
            var root = $"{Root("node")} or {Root("instance")} or {Root("kubernetes_io_hostname")}";
            var pods = $"sum({Rate(metric, $"node=\"{Escape(node)}\",{PodCgroup}", window)})";
            return $"label_replace({root}, \"series\", \"node\", \"\", \"\") or on() label_replace({pods}, \"series\", \"pods\", \"\", \"\")";
        }

        var selector = $"node=\"{Escape(node)}\"";
        return await ChartsAsync(context, range, cancellationToken, (window) =>
        [
            ("CPU", MetricUnit.Cores, Usage("container_cpu_usage_seconds_total", window),
                [("Allocatable", $"sum(kube_node_status_allocatable{{{selector},resource=\"cpu\"}})")]),
            ("Memory", MetricUnit.Bytes, Usage("container_memory_working_set_bytes", window),
                [("Allocatable", $"sum(kube_node_status_allocatable{{{selector},resource=\"memory\"}})")]),
        ]);
    }

    // a pod's own cgroup (not its containers' inside it): cgroupfs ".../pod<uid>", systemd "...-pod<uid>.slice";
    // [.] rather than an escaped dot, so the regex needs no backslashes inside the PromQL string
    internal const string PodCgroup = "container=\"\",id=~\".*pod[0-9a-fA-F_-]+([.]slice)?\"";

    // CPU is a counter (cores = its rate); memory is a gauge
    private static string Rate(string metric, string labels, string window) =>
        metric.EndsWith("_total", StringComparison.Ordinal) ? $"rate({metric}{{{labels}}}[{window}])" : $"{metric}{{{labels}}}";

    private async Task<MetricsResult> ChartsAsync(string context, TimeSpan range, CancellationToken cancellationToken,
        Func<string, (string Title, MetricUnit Unit, string Query, (string Name, string Query)[] Levels)[]> charts)
    {
        var endpoint = await EndpointAsync(context, cancellationToken);
        if (endpoint is null)
        {
            return new MetricsResult(null, [], "No Prometheus was found in this cluster.");
        }

        // about 120 points a chart; rates over at least 2 minutes (a few scrapes at the usual 30s)
        var end = DateTimeOffset.UtcNow;
        var start = end - range;
        var step = TimeSpan.FromSeconds(Math.Max(15, Math.Round(range.TotalSeconds / 120)));
        var window = $"{Math.Max(120, (int)(step.TotalSeconds * 2))}s";

        var api = _apiFor(context);
        var result = new List<MetricChart>();
        string? problem = null;
        foreach (var (title, unit, query, levels) in charts(window))
        {
            try
            {
                var series = await RangeAsync(api, endpoint, query, start, end, step, cancellationToken);
                if (series.Count == 0)
                {
                    continue;
                }

                var drawn = new List<(string, double)>();
                foreach (var (name, levelQuery) in levels)
                {
                    // the latest value: requests and limits change rarely, so a level reads better than a line
                    if (await InstantAsync(api, endpoint, levelQuery, cancellationToken) is { } value && value > 0)
                    {
                        drawn.Add((name, value));
                    }
                }

                result.Add(new MetricChart(title, unit, series, drawn));
            }
            catch (KubeApiException e)
            {
                problem = (int)e.StatusCode == 403
                    ? $"Not allowed to query Prometheus ({endpoint}) through the API server: it needs permission to proxy to that Service (services/proxy)."
                    : $"Prometheus ({endpoint}) didn't answer: {e.Message}";
                break;
            }
        }

        return new MetricsResult(endpoint, result, problem ?? (result.Count == 0 ? $"Prometheus ({endpoint}) has no CPU or memory data for this yet (it needs cAdvisor metrics, which the usual installs scrape)." : null));
    }

    public static async Task<IReadOnlyList<MetricSeries>> RangeAsync(IKubeApi api, PrometheusEndpoint endpoint, string query,
        DateTimeOffset start, DateTimeOffset end, TimeSpan step, CancellationToken cancellationToken = default)
    {
        var path = $"{endpoint.ProxyBase}/api/v1/query_range?query={Uri.EscapeDataString(query)}" +
                   $"&start={start.ToUnixTimeSeconds()}&end={end.ToUnixTimeSeconds()}&step={(int)step.TotalSeconds}";
        var answer = await api.GetAsync(path, cancellationToken);
        if (!answer.TryGetProperty("data", out var data) || !data.TryGetProperty("result", out var results))
        {
            return [];
        }

        var series = new List<MetricSeries>();
        foreach (var result in results.EnumerateArray())
        {
            var labels = result.TryGetProperty("metric", out var metric) ? metric : default;
            var name = labels.ValueKind == JsonValueKind.Object
                ? (labels.TryGetProperty("container", out var c) ? c.GetString()
                    : labels.TryGetProperty("pod", out var p) ? p.GetString()
                    : labels.TryGetProperty("series", out var s) ? s.GetString() : null) ?? "value"
                : "value";
            var points = result.TryGetProperty("values", out var values)
                ? values.EnumerateArray().Select(Point).Where(p => p.HasValue).Select(p => p!.Value).ToList()
                : [];
            if (points.Count > 0)
            {
                series.Add(new MetricSeries(name, points));
            }
        }

        return series.OrderBy(s => s.Name, StringComparer.Ordinal).ToList();
    }

    /// <summary>An instant query's whole answer: each series' labels and value (at <paramref name="time"/>, else now).</summary>
    /// <exception cref="KubeApiException">Prometheus, or the proxy to it, refused (not allowed, a bad or too heavy query).</exception>
    public static async Task<IReadOnlyList<(IReadOnlyDictionary<string, string> Labels, double Value)>> VectorAsync(IKubeApi api, PrometheusEndpoint endpoint,
        string query, DateTimeOffset? time = null, CancellationToken cancellationToken = default)
    {
        var path = $"{endpoint.ProxyBase}/api/v1/query?query={Uri.EscapeDataString(query)}" + (time is { } t ? $"&time={t.ToUnixTimeSeconds()}" : "");
        var answer = await api.GetAsync(path, cancellationToken);
        if (!answer.TryGetProperty("data", out var data) || !data.TryGetProperty("result", out var results) || results.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var vector = new List<(IReadOnlyDictionary<string, string>, double)>();
        foreach (var result in results.EnumerateArray())
        {
            if (!result.TryGetProperty("value", out var value) || Point(value) is not { } point)
            {
                continue;
            }

            var labels = result.TryGetProperty("metric", out var metric) && metric.ValueKind == JsonValueKind.Object
                ? metric.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString() ?? "")
                : new Dictionary<string, string>();
            vector.Add((labels, point.Value));
        }

        return vector;
    }

    private static async Task<double?> InstantAsync(IKubeApi api, PrometheusEndpoint endpoint, string query, CancellationToken cancellationToken)
    {
        try
        {
            var answer = await api.GetAsync($"{endpoint.ProxyBase}/api/v1/query?query={Uri.EscapeDataString(query)}", cancellationToken);
            return answer.TryGetProperty("data", out var data) && data.TryGetProperty("result", out var results)
                   && results.EnumerateArray().FirstOrDefault() is { ValueKind: JsonValueKind.Object } first
                   && first.TryGetProperty("value", out var value) && Point(value) is { } point
                ? point.Value
                : null;
        }
        catch (KubeApiException)
        {
            return null; // no kube-state-metrics: no levels, the usage still shows
        }
    }

    // [ 1700000000.123, "0.25" ]
    private static (DateTimeOffset Time, double Value)? Point(JsonElement pair)
    {
        if (pair.ValueKind != JsonValueKind.Array || pair.GetArrayLength() < 2)
        {
            return null;
        }

        var seconds = pair[0].GetDouble();
        return double.TryParse(pair[1].GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && double.IsFinite(value)
            ? (DateTimeOffset.FromUnixTimeMilliseconds((long)(seconds * 1000)), value)
            : null;
    }

    // a PromQL string literal; names are DNS labels, but nothing typed should change the query
    internal static string Escape(string value) => value.Replace("\\", "\\\\").Replace("\"", "\\\"");

    // ---------- formatting ----------

    public static string Format(double value, MetricUnit unit) => unit switch
    {
        MetricUnit.Cores when value >= 1 => $"{value.ToString("0.##", CultureInfo.InvariantCulture)} cores",
        MetricUnit.Cores => $"{(value * 1000).ToString("0", CultureInfo.InvariantCulture)}m",
        _ => value switch
        {
            >= 1L << 30 => $"{(value / (1L << 30)).ToString("0.##", CultureInfo.InvariantCulture)} GiB",
            >= 1L << 20 => $"{(value / (1L << 20)).ToString("0.#", CultureInfo.InvariantCulture)} MiB",
            >= 1L << 10 => $"{(value / (1L << 10)).ToString("0", CultureInfo.InvariantCulture)} KiB",
            _ => $"{value.ToString("0", CultureInfo.InvariantCulture)} B"
        }
    };
}
