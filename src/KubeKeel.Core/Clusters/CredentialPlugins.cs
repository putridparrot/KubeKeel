using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Text.Json;
using k8s.KubeConfigModels;
using KubeKeel.Api;

namespace KubeKeel.Clusters;

/// <summary>
/// Cloud clusters (AKS with Entra ID, EKS, GKE) sign in through a credential plugin the kubeconfig names
/// (kubelogin, aws eks get-token, gke-gcloud-auth-plugin). When one fails, the Kubernetes client reports only
/// that it couldn't read the plugin's output; what the plugin said (often "run az login") is lost. This runs the
/// plugin again to find out, and says it plainly, with what to do.
/// </summary>
public static class CredentialPlugins
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    /// <summary>The credential plugin a context's user signs in with, if any.</summary>
    public static ExternalExecution? For(K8SConfiguration configuration, string? userName) =>
        configuration.Users?.FirstOrDefault(u => u.Name == userName)?.UserCredentials?.ExternalExecution;

    /// <summary>Whether an exception is the Kubernetes client failing to get credentials from a plugin.</summary>
    public static bool IsPluginFailure(Exception e) =>
        e is k8s.Exceptions.KubeConfigException || e.InnerException is k8s.Exceptions.KubeConfigException;

    /// <summary>A sign-in error (401) saying why the plugin failed, and what to do.</summary>
    public static async Task<KubeApiException> ExplainAsync(string context, ExternalExecution exec, Exception original, CancellationToken cancellationToken = default)
    {
        var command = exec.Command ?? "";
        var run = await RunAsync(exec, cancellationToken);
        var message = run switch
        {
            { NotFound: true } =>
                $"Signing in to {context} needs \"{command}\", which isn't installed (or isn't on the PATH KubeKeel sees). {InstallHint(command)}",
            { TimedOut: true } =>
                $"Signing in to {context}: \"{command}\" didn't finish within {Timeout.TotalSeconds:0}s. It may be waiting for an interactive login, which KubeKeel can't show: sign in from a terminal (e.g. run kubectl once), then retry.",
            { ExitCode: not 0 } when ProfileVariable(exec) is { } profile =>
                $"Signing in to {context} failed: \"{command}\" said: {LastLines(run.Error)} It signs in with its own CLI configuration ({profile}): sign in to that one, from Clusters (its Sign-in button, then Save and sign in), not a plain terminal.",
            { ExitCode: not 0 } =>
                $"Signing in to {context} failed: \"{command}\" said: {LastLines(run.Error)} {SignInHint(command, run.Error)}".TrimEnd(),
            _ when !LooksLikeCredential(run.Output) =>
                $"Signing in to {context}: \"{command}\" didn't return a credential KubeKeel could read. It printed: {LastLines(run.Output.Length > 0 ? run.Output : run.Error)}",
            _ => $"Signing in to {context} failed: {original.Message}"
        };

        return new KubeApiException(HttpStatusCode.Unauthorized, message.Trim(), "CredentialPlugin");
    }

    // a sign-in profile's variable on the plugin (KubeKeel's, or set in the kubeconfig by hand): "az login" in an
    // ordinary terminal wouldn't sign in to it
    private static string? ProfileVariable(ExternalExecution exec) =>
        (exec.EnvironmentVariables ?? [])
        .Where(v => v.TryGetValue("name", out var name) && name is "AZURE_CONFIG_DIR" or "AWS_PROFILE" or "CLOUDSDK_CONFIG")
        .Select(v => $"{v["name"]}={v.GetValueOrDefault("value")}")
        .FirstOrDefault();

    private sealed record Run(bool NotFound, bool TimedOut, int ExitCode, string Output, string Error);

    private static async Task<Run> RunAsync(ExternalExecution exec, CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo(exec.Command ?? "")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true, // nothing to answer a prompt with: it fails rather than waits
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var arg in exec.Arguments ?? [])
        {
            start.ArgumentList.Add(arg);
        }

        foreach (var variable in exec.EnvironmentVariables ?? [])
        {
            if (variable.TryGetValue("name", out var name) && variable.TryGetValue("value", out var value))
            {
                start.Environment[name] = value;
            }
        }

        // as kubectl does, so plugins that check for it behave the same
        start.Environment["KUBERNETES_EXEC_INFO"] = JsonSerializer.Serialize(new
        {
            apiVersion = exec.ApiVersion ?? "client.authentication.k8s.io/v1",
            kind = "ExecCredential",
            spec = new { interactive = false }
        });

        Process process;
        try
        {
            process = Process.Start(start) ?? throw new Win32Exception();
        }
        catch (Win32Exception)
        {
            return new Run(true, false, -1, "", "");
        }

        using (process)
        {
            process.StandardInput.Close();
            var output = process.StandardOutput.ReadToEndAsync(cancellationToken);
            var error = process.StandardError.ReadToEndAsync(cancellationToken);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(Timeout);
            try
            {
                await process.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (InvalidOperationException)
                {
                }

                return new Run(false, true, -1, "", "");
            }

            return new Run(false, false, process.ExitCode, (await output).Trim(), (await error).Trim());
        }
    }

    private static bool LooksLikeCredential(string output)
    {
        try
        {
            using var doc = JsonDocument.Parse(output);
            return doc.RootElement.TryGetProperty("status", out var status)
                   && (status.TryGetProperty("token", out _) || status.TryGetProperty("clientCertificateData", out _));
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string LastLines(string text)
    {
        var lines = text.ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var tail = string.Join(" ", lines.TakeLast(4));
        return tail.Length == 0 ? "(nothing)" : tail.Length > 600 ? "…" + tail[^600..] : tail;
    }

    /// <summary>
    /// The plugin's program name, lower case, from its command as the kubeconfig gives it: "kubelogin" from
    /// <c>C:\tools\kubelogin.exe</c> or <c>/usr/local/bin/kubelogin</c>. Both kinds of separator count whatever the OS
    /// (a kubeconfig written on Windows is read on Linux and macOS too, where Path doesn't treat \ as one).
    /// </summary>
    public static string ToolName(string? command)
    {
        var text = (command ?? "").Trim().Trim('"');
        var name = text[(text.LastIndexOfAny(['/', '\\']) + 1)..];
        return Path.GetFileNameWithoutExtension(name).ToLowerInvariant();
    }

    /// <summary>What to install for the usual plugins.</summary>
    public static string InstallHint(string command) => ToolName(command) switch
    {
        "kubelogin" => "For AKS: install kubelogin (az aks install-cli, or winget install Microsoft.Azure.Kubelogin).",
        "aws" => "For EKS: install the AWS CLI (version 2).",
        "aws-iam-authenticator" => "For EKS: install aws-iam-authenticator, or switch the kubeconfig to aws eks get-token (aws eks update-kubeconfig).",
        "gke-gcloud-auth-plugin" => "For GKE: gcloud components install gke-gcloud-auth-plugin.",
        "doctl" => "For DigitalOcean: install doctl.",
        "oci" => "For OKE: install the OCI CLI.",
        _ => "Install it, or check the kubeconfig's exec command (KubeKeel starts it the same way kubectl does)."
    };

    /// <summary>What to do for the usual sign-in failures, from what the plugin said.</summary>
    public static string SignInHint(string command, string error)
    {
        bool Says(params string[] phrases) => phrases.Any(p => error.Contains(p, StringComparison.OrdinalIgnoreCase));

        if (Says("AADSTS", "az login", "azure cli", "AzureCLICredential"))
        {
            return "Sign in to Azure again (az login), then retry.";
        }

        if (Says("ExpiredToken", "aws sso login", "The SSO session", "Unable to locate credentials", "security token included in the request is expired"))
        {
            return "Sign in to AWS again (aws sso login, or refresh your credentials), then retry.";
        }

        if (Says("gcloud auth login", "Reauthentication required", "gcloud auth application-default"))
        {
            return "Sign in to Google Cloud again (gcloud auth login), then retry.";
        }

        return ToolName(command) == "kubelogin"
            ? "If it needs an interactive login, run kubectl once in a terminal to sign in, then retry."
            : "";
    }
}
