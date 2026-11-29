using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using KubeKeel.Api;
using KubeKeel.Debugging;
using KubeKeel.Streaming;

namespace KubeKeel.Diagnostics;

/// <summary>
/// A recipe's debug container in one pod, ready to run its actions: started (or found already running, as ephemeral
/// containers can't be removed and are reused), set up, and checked to see the app.
/// </summary>
public sealed class DiagnosticSession
{
    private readonly IPodStreams _streams;

    private DiagnosticSession(IPodStreams streams, string ns, string pod, string container, DiagnosticRecipe recipe, string pid, bool reused)
    {
        _streams = streams;
        Namespace = ns;
        Pod = pod;
        Container = container;
        Recipe = recipe;
        ProcessId = pid;
        Reused = reused;
    }

    public string Namespace { get; }
    public string Pod { get; }

    /// <summary>The debug container's name.</summary>
    public string Container { get; }

    public DiagnosticRecipe Recipe { get; }

    /// <summary>The app's process id as the debug container sees it ({pid} in the recipe).</summary>
    public string ProcessId { get; }

    /// <summary>The container was already in the pod (from an earlier session), so nothing new was added.</summary>
    public bool Reused { get; }

    // ---------- the container ----------

    /// <summary>"kubekeel-dotnet-app": one per recipe and target, so a later session finds and reuses it.</summary>
    public static string ContainerName(DiagnosticRecipe recipe, string target)
    {
        var name = $"kubekeel-{recipe.Id}-{target}".ToLowerInvariant();
        name = new string(name.Select(c => char.IsAsciiLetterOrDigit(c) || c == '-' ? c : '-').ToArray());
        return name.Length <= 63 ? name.TrimEnd('-') : name[..63].TrimEnd('-');
    }

    /// <summary>
    /// The user the debug container runs as: a number from the recipe, or with "target" the app container's runAsUser,
    /// else the pod's, else the recipe's default (the image's USER isn't in the spec), else none (the image's own).
    /// </summary>
    public static long? ResolveUser(DiagnosticRecipe recipe, JsonElement pod, string target)
    {
        if (recipe.Container.RunAsUser != "target")
        {
            return long.TryParse(recipe.Container.RunAsUser, NumberStyles.Integer, CultureInfo.InvariantCulture, out var fixedUser)
                ? fixedUser
                : throw new FormatException($"runAsUser must be \"target\" or a number, not \"{recipe.Container.RunAsUser}\"");
        }

        if (pod.TryGetProperty("spec", out var spec))
        {
            if (spec.TryGetProperty("containers", out var containers))
            {
                foreach (var container in containers.EnumerateArray())
                {
                    if (container.TryGetProperty("name", out var name) && name.GetString() == target
                        && container.TryGetProperty("securityContext", out var context) && context.TryGetProperty("runAsUser", out var user))
                    {
                        return user.GetInt64();
                    }
                }
            }

            if (spec.TryGetProperty("securityContext", out var podContext) && podContext.TryGetProperty("runAsUser", out var podUser))
            {
                return podUser.GetInt64();
            }
        }

        return recipe.Container.DefaultUser;
    }

    public static string EphemeralPatch(DiagnosticRecipe recipe, string name, string target, long? user)
    {
        var container = new JsonObject
        {
            ["name"] = name,
            ["image"] = recipe.Container.Image,
            ["imagePullPolicy"] = "IfNotPresent",
            ["targetContainerName"] = target,
            // if it dies, its last log lines become its status message: the reason is shown, not just "Error"
            ["terminationMessagePolicy"] = "FallbackToLogsOnError"
        };

        if (recipe.Container.Command is { } command)
        {
            container["command"] = new JsonArray(command.Select(c => (JsonNode)c).ToArray());
        }
        else if (recipe.Container.Args is null)
        {
            container["command"] = new JsonArray("sh", "-c", "trap 'exit 0' TERM INT; while true; do sleep 3600 & wait $!; done");
        }

        if (recipe.Container.Args is { } args)
        {
            container["args"] = new JsonArray(args.Select(a => (JsonNode)a).ToArray());
        }

        if (recipe.Container.Env.Count > 0)
        {
            container["env"] = new JsonArray(recipe.Container.Env.Select(e => (JsonNode)new JsonObject { ["name"] = e.Key, ["value"] = e.Value }).ToArray());
        }

        var security = new JsonObject();
        if (user is { } uid)
        {
            security["runAsUser"] = uid;
            security["runAsGroup"] = uid;
        }

        if (recipe.Container.Capabilities.Count > 0)
        {
            security["capabilities"] = new JsonObject { ["add"] = new JsonArray(recipe.Container.Capabilities.Select(c => (JsonNode)c).ToArray()) };
        }

        if (security.Count > 0)
        {
            container["securityContext"] = security;
        }

        return new JsonObject { ["spec"] = new JsonObject { ["ephemeralContainers"] = new JsonArray(container) } }.ToJsonString();
    }

    /// <summary>Adds (or finds) the recipe's debug container beside <paramref name="target"/>, sets it up and checks it sees the app.</summary>
    public static async Task<DiagnosticSession> StartAsync(IKubeApi api, IPodStreams streams, string ns, string pod, string target,
        DiagnosticRecipe recipe, IProgress<string>? progress = null, Func<TimeSpan, CancellationToken, Task>? delay = null,
        CancellationToken cancellationToken = default)
    {
        var name = ContainerName(recipe, target);
        var podJson = await api.GetAsync(PodPath(ns, pod), cancellationToken);

        bool reused;
        var (state, detail) = DebugPods.EphemeralState(podJson, name);
        if (HasEphemeral(podJson, name))
        {
            if (state == DebugPods.StartState.Failed)
            {
                throw new InvalidOperationException(
                    $"This pod already has a {recipe.Name} debug container ({name}) and it has stopped: {Explain(detail)}\n\nKubernetes can't restart " +
                    "or remove ephemeral containers, so a new one needs a new pod: restart the workload (its pods are replaced), then try again.");
            }

            progress?.Report($"Using the {name} container already in the pod…");
            await DebugPods.WaitForEphemeralAsync(api, ns, pod, name, progress, delay, cancellationToken);
            reused = true;
        }
        else
        {
            var user = ResolveUser(recipe, podJson, target);
            progress?.Report($"Adding {name} ({recipe.Container.Image}{(user is { } u ? $", as user {u}" : "")})…");
            await api.PatchAsync($"{PodPath(ns, pod)}/ephemeralcontainers", "application/strategic-merge-patch+json",
                EphemeralPatch(recipe, name, target, user), cancellationToken);
            try
            {
                await DebugPods.WaitForEphemeralAsync(api, ns, pod, name, progress, delay, cancellationToken);
            }
            catch (InvalidOperationException e)
            {
                throw new InvalidOperationException($"The {recipe.Name} container didn't start: {Explain(e.Message)}", e);
            }

            reused = false;
        }

        // a tool that died straight after starting (e.g. its port was taken) has its exit status by now
        await (delay ?? Task.Delay)(TimeSpan.FromSeconds(1), cancellationToken);
        if (DebugPods.EphemeralState(await api.GetAsync(PodPath(ns, pod), cancellationToken), name) is (DebugPods.StartState.Failed, var stopped))
        {
            throw new InvalidOperationException($"The {recipe.Name} container stopped straight after starting: {Explain(stopped)}");
        }

        if (recipe.Setup is { } setup)
        {
            progress?.Report("Setting up…");
            await RunShellAsync(streams, ns, pod, name, setup, "setup", cancellationToken);
        }

        var pid = "1";
        if (recipe.Pid is { } findPid)
        {
            var found = (await RunShellAsync(streams, ns, pod, name, findPid, "finding the app's process", cancellationToken)).Trim();
            pid = found.Split('\n', StringSplitOptions.RemoveEmptyEntries).LastOrDefault()?.Trim() is { Length: > 0 } p ? p : "1";
        }

        var session = new DiagnosticSession(streams, ns, pod, name, recipe, pid, reused);
        if (recipe.Check is { } check)
        {
            progress?.Report("Checking it can see the app…");
            await session.CheckAsync(check, delay, cancellationToken);
        }

        return session;
    }

    // the commonest reasons, said plainly (the container's own last log lines follow)
    private static string Explain(string? detail) =>
        detail is null ? "no reason given"
        : detail.Contains("address already in use", StringComparison.OrdinalIgnoreCase)
            ? $"a port it listens on is already in use in this pod (another copy of the tool, or the app itself).\n{detail}"
        : detail;

    private static bool HasEphemeral(JsonElement pod, string name) =>
        pod.TryGetProperty("spec", out var spec) && spec.TryGetProperty("ephemeralContainers", out var containers)
        && containers.EnumerateArray().Any(c => c.TryGetProperty("name", out var n) && n.GetString() == name);

    // the app's tool can take a moment to find the process after its container starts (dotnet-monitor's first scan)
    private async Task CheckAsync(RecipeStep check, Func<TimeSpan, CancellationToken, Task>? delay, CancellationToken cancellationToken)
    {
        delay ??= Task.Delay;
        Exception? last = null;
        for (var attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                var text = await RunToTextAsync(check, cancellationToken);
                if (check.Http is not null && text.Trim() is "[]" or "")
                {
                    throw new InvalidOperationException("it doesn't see any process");
                }

                return;
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                last = e;
                await delay(TimeSpan.FromSeconds(2), cancellationToken);
            }
        }

        throw new InvalidOperationException(
            $"The {Recipe.Name} container started but can't see the app ({last?.Message}). The app may run as a different user than the " +
            "container (set runAsUser in the recipe), not be this runtime, or have diagnostics turned off.", last);
    }

    // ---------- actions ----------

    /// <summary>Runs an action whose output is text (shown in the app).</summary>
    public Task<string> RunTextAsync(RecipeAction action, CancellationToken cancellationToken = default) =>
        RunToTextAsync(action.Run, cancellationToken);

    /// <summary>Runs an action and streams its result (a dump, a trace) into <paramref name="destination"/>.</summary>
    public async Task RunToStreamAsync(RecipeAction action, Stream destination, CancellationToken cancellationToken = default)
    {
        var step = action.Run;
        if (step.Http is { } http)
        {
            await HttpGetAsync(http, destination, cancellationToken);
            return;
        }

        if (step.File is { } file)
        {
            // the command writes a file; then it's read back out of the container
            await RunShellAsync(_streams, Namespace, Pod, Container, Expand(step.Exec!), action.Name, cancellationToken);
            await ExecAsync(_streams, Namespace, Pod, Container, ["cat", Expand(file)], destination, cancellationToken, what: $"reading {file}");
            return;
        }

        await ExecAsync(_streams, Namespace, Pod, Container, ["sh", "-c", Expand(step.Exec!)], destination, cancellationToken, what: action.Name);
    }

    private async Task<string> RunToTextAsync(RecipeStep step, CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        if (step.Http is { } http)
        {
            await HttpGetAsync(http, buffer, cancellationToken);
        }
        else
        {
            return await RunShellAsync(_streams, Namespace, Pod, Container, Expand(step.Exec!), "the command", cancellationToken);
        }

        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    /// <summary>{pid}, {pod}, {namespace}, {time} in a recipe's command, path or file name.</summary>
    public string Expand(string template) => Expand(template, ProcessId, Pod, Namespace, DateTimeOffset.Now);

    public static string Expand(string template, string pid, string pod, string ns, DateTimeOffset now) => template
        .Replace("{pid}", pid, StringComparison.Ordinal)
        .Replace("{pod}", pod, StringComparison.Ordinal)
        .Replace("{namespace}", ns, StringComparison.Ordinal)
        .Replace("{time}", now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture), StringComparison.Ordinal);

    // a GET on a port in the pod, through a port-forward tunnel (so the tool can listen on localhost only)
    private async Task HttpGetAsync(RecipeHttp http, Stream destination, CancellationToken cancellationToken)
    {
        using var handler = new SocketsHttpHandler
        {
            ConnectCallback = (_, token) => new ValueTask<Stream>(_streams.OpenPortForwardAsync(Namespace, Pod, http.Port, token)),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        };
        using var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan }; // long traces: the caller cancels
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri($"http://localhost:{http.Port}{Expand(http.Path)}"));
        if (http.Accept is { } accept)
        {
            request.Headers.TryAddWithoutValidation("Accept", accept);
        }

        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            throw new InvalidOperationException($"{(int)response.StatusCode} {response.ReasonPhrase}: {ProblemDetail(body)}");
        }

        await using var content = await response.Content.ReadAsStreamAsync(cancellationToken);
        await content.CopyToAsync(destination, cancellationToken);
    }

    // dotnet-monitor answers errors with RFC 7807 problem details: show its "detail"
    private static string ProblemDetail(string body)
    {
        try
        {
            using var json = JsonDocument.Parse(body);
            if (json.RootElement.TryGetProperty("detail", out var detail))
            {
                return detail.GetString() ?? body;
            }
        }
        catch (JsonException)
        {
            // not JSON
        }

        return body.Length > 500 ? body[..500] + "…" : body;
    }

    // a shell command's output (stderr included), failing with it when the command fails
    private static async Task<string> RunShellAsync(IPodStreams streams, string ns, string pod, string container, string command, string what,
        CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        await ExecAsync(streams, ns, pod, container, ["sh", "-c", $"{{ {command}\n}} 2>&1"], buffer, cancellationToken, what, includeOutputInError: true);
        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    private static async Task ExecAsync(IPodStreams streams, string ns, string pod, string container, IReadOnlyList<string> command,
        Stream destination, CancellationToken cancellationToken, string what, bool includeOutputInError = false)
    {
        var channels = await streams.OpenExecAsync(ns, pod, container, command, tty: false, cancellationToken);
        await using (channels)
        {
            // nothing is sent: recipe commands don't read their input (closing stdin could close the whole connection)
            await channels.Output.CopyToAsync(destination, cancellationToken);
            var status = await channels.Status.WaitAsync(cancellationToken);
            if (!status.Success)
            {
                var output = includeOutputInError && destination is MemoryStream m ? Encoding.UTF8.GetString(m.ToArray()).Trim() : null;
                throw new InvalidOperationException(
                    $"{what} failed{(status.ExitCode is { } code ? $" (exit code {code})" : "")}: {(string.IsNullOrEmpty(output) ? status.Message ?? "no output" : Last(output, 800))}");
            }
        }
    }

    private static string Last(string text, int length) => text.Length <= length ? text : "…" + text[^length..];

    private static string PodPath(string ns, string pod) => $"/api/v1/namespaces/{Uri.EscapeDataString(ns)}/pods/{Uri.EscapeDataString(pod)}";
}
