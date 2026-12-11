namespace KubeKeel.Insights;

/// <summary>How sure a diagnosis is of a cause: what the evidence points at, or one of the things it could be.</summary>
public enum DiagnosisLikelihood { Likely, Possible }

/// <summary>What the app can do about a cause, besides explaining it.</summary>
[Flags]
public enum DiagnosisAction
{
    None = 0,

    /// <summary>The oom-killed rule's fix: a new memory limit on the workload's pod template.</summary>
    RaiseLimit = 1,

    /// <summary>The pod's Diagnostics tab (a heap dump), for a runtime it has a recipe for.</summary>
    HeapDump = 2,

    /// <summary>The pod's Logs tab (its previous run's, where it ended).</summary>
    Logs = 4,

    /// <summary>Roll its Deployment back to the previous revision (kubectl rollout undo).</summary>
    Rollback = 8,

    /// <summary>The memory diagnosis (it was killed for memory, which that one goes into).</summary>
    OomDiagnosis = 16,

    /// <summary>The crash diagnosis, for <see cref="DiagnosisCause.Container"/> (an init container that keeps failing).</summary>
    CrashDiagnosis = 32
}

/// <summary>
/// A likely (or possible) reason for what's wrong with a container (killed for memory, crashing), with what it's
/// based on and what to do. Shared by <see cref="OomDiagnoser"/> and <see cref="CrashDiagnoser"/>.
/// </summary>
public sealed record DiagnosisCause(string Id, string Title, DiagnosisLikelihood Likelihood, IReadOnlyList<string> Evidence, string Fix)
{
    public DiagnosisAction Actions { get; init; }

    /// <summary>The container it's about, when that isn't the one being diagnosed (a pod's init container, say).</summary>
    public string? Container { get; init; }
}
