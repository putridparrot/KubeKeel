using k8s;
using k8s.KubeConfigModels;

namespace KubeKeel.Clusters;

/// <summary>The cloud CLI a context's credential plugin signs in through.</summary>
public enum CloudSignIn
{
    None,

    /// <summary>kubelogin or az: the Azure CLI's sign-in (AZURE_CONFIG_DIR picks which).</summary>
    Azure,

    /// <summary>aws eks get-token / aws-iam-authenticator: an AWS CLI profile (AWS_PROFILE).</summary>
    Aws,

    /// <summary>gke-gcloud-auth-plugin: a gcloud configuration folder (CLOUDSDK_CONFIG).</summary>
    Google
}

/// <summary>
/// Sign-in profiles let contexts that sign in as different cloud accounts stay signed in at the same time. A cloud
/// CLI keeps one sign-in per configuration folder (or named profile); giving a context its own (DEV/TST on one Azure
/// account, STG/PROD on another) means no more <c>az login</c> to switch.
/// <para>
/// A profile is a name. KubeKeel turns it into the CLI's variable (<see cref="Environment"/>) and adds that to the
/// context's credential plugin when it runs it, to helm, and to the terminal it opens. The kubeconfig isn't changed.
/// </para>
/// </summary>
public static class SignInProfiles
{
    /// <summary>Which cloud CLI a credential plugin signs in through, from its command.</summary>
    public static CloudSignIn Kind(ExternalExecution? exec) =>
        Path.GetFileNameWithoutExtension(exec?.Command ?? "").ToLowerInvariant() switch
        {
            "kubelogin" or "az" => CloudSignIn.Azure,
            "aws" or "aws-iam-authenticator" => CloudSignIn.Aws,
            "gke-gcloud-auth-plugin" or "gcloud" => CloudSignIn.Google,
            _ => CloudSignIn.None
        };

    /// <summary>
    /// kubelogin's login mode ("azurecli", "devicecode", "interactive"...), or null when it isn't kubelogin or doesn't
    /// say. Only "azurecli" signs in through the Azure CLI; the other modes keep their own token cache.
    /// </summary>
    public static string? KubeloginMode(ExternalExecution? exec)
    {
        if (!Path.GetFileNameWithoutExtension(exec?.Command ?? "").Equals("kubelogin", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var args = exec!.Arguments ?? [];
        for (var i = 0; i < args.Count; i++)
        {
            if (args[i] is "-l" or "--login" && i + 1 < args.Count)
            {
                return args[i + 1];
            }

            if (args[i].StartsWith("--login=", StringComparison.Ordinal))
            {
                return args[i]["--login=".Length..];
            }
        }

        return "devicecode"; // kubelogin's default
    }

    /// <summary>Why a profile name can't be used, or null when it can (it names a folder, so letters, digits, - _ .).</summary>
    public static string? Problem(string profile) =>
        profile.Length == 0 ? "Give it a name."
        : profile.Length > 64 ? "Keep it to 64 characters."
        : profile.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.') && profile.Trim('.').Length > 0 ? null
        : "Use letters, digits, - _ and . only.";

    /// <summary>
    /// The variables that point the cloud CLI at <paramref name="profile"/>. Azure and Google get a configuration
    /// folder of their own under <paramref name="folder"/> (~/.kubekeel/sign-in); AWS uses the named profile from the
    /// AWS CLI's own config (aws configure sso --profile ...).
    /// </summary>
    public static IReadOnlyDictionary<string, string> Environment(CloudSignIn kind, string profile, string folder) => kind switch
    {
        CloudSignIn.Azure => new Dictionary<string, string> { ["AZURE_CONFIG_DIR"] = Path.Combine(folder, profile, "azure") },
        CloudSignIn.Aws => new Dictionary<string, string> { ["AWS_PROFILE"] = profile },
        CloudSignIn.Google => new Dictionary<string, string> { ["CLOUDSDK_CONFIG"] = Path.Combine(folder, profile, "gcloud") },
        _ => new Dictionary<string, string>()
    };

    /// <summary>The command that signs in to a profile (run in a terminal with <see cref="Environment"/> set).</summary>
    public static string? SignInCommand(CloudSignIn kind, string profile) => kind switch
    {
        CloudSignIn.Azure => "az login",
        CloudSignIn.Aws => $"aws sso login --profile {profile}",
        CloudSignIn.Google => "gcloud auth login",
        _ => null
    };

    /// <summary>The CLI's name, for messages.</summary>
    public static string CliName(CloudSignIn kind) => kind switch
    {
        CloudSignIn.Azure => "Azure CLI",
        CloudSignIn.Aws => "AWS CLI",
        CloudSignIn.Google => "gcloud",
        _ => "cloud CLI"
    };

    /// <summary>
    /// A copy of <paramref name="configuration"/> whose user <paramref name="userName"/> runs its credential plugin
    /// with <paramref name="environment"/> added (overriding the kubeconfig's own values for the same names). The
    /// original, shared by every context, is left as it was.
    /// </summary>
    public static K8SConfiguration WithEnvironment(K8SConfiguration configuration, string userName, IReadOnlyDictionary<string, string> environment)
    {
        var users = (configuration.Users ?? []).Select(user =>
        {
            if (user.Name != userName || user.UserCredentials?.ExternalExecution is not { } exec)
            {
                return user;
            }

            // a deep copy through YAML: the client's model types have no copy constructors
            var copy = KubernetesYaml.Deserialize<User>(KubernetesYaml.Serialize(user));
            var variables = (exec.EnvironmentVariables ?? [])
                .Where(v => !(v.TryGetValue("name", out var name) && environment.ContainsKey(name)))
                .Select(v => new Dictionary<string, string>(v))
                .Concat(environment.Select(p => new Dictionary<string, string> { ["name"] = p.Key, ["value"] = p.Value }))
                .ToList();
            copy.UserCredentials.ExternalExecution.EnvironmentVariables = variables;
            return copy;
        }).ToList();

        return new K8SConfiguration
        {
            ApiVersion = configuration.ApiVersion,
            Kind = configuration.Kind,
            CurrentContext = configuration.CurrentContext,
            Contexts = configuration.Contexts,
            Clusters = configuration.Clusters,
            Users = users,
            Preferences = configuration.Preferences,
            Extensions = configuration.Extensions,
            FileName = configuration.FileName
        };
    }
}
