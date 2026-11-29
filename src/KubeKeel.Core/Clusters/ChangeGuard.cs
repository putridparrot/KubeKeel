using System.Net;
using KubeKeel.Api;

namespace KubeKeel.Clusters;

/// <summary>
/// Protected contexts (production, say): KubeKeel makes no changes to them (no patch, create or delete, from any
/// page) until changes are allowed for a while, from the header. Dry runs and everything read-only still work.
/// Shells and port-forwards aren't changes to the cluster's objects, so they aren't blocked.
/// </summary>
public sealed class ChangeGuard(Func<IReadOnlyCollection<string>> protectedContexts, Func<DateTimeOffset>? clock = null)
{
    /// <summary>How long "allow changes" lasts before the context locks itself again.</summary>
    public static readonly TimeSpan UnlockFor = TimeSpan.FromMinutes(15);

    private readonly Func<DateTimeOffset> _clock = clock ?? (() => DateTimeOffset.UtcNow);
    private readonly Dictionary<string, DateTimeOffset> _unlocked = new(StringComparer.Ordinal);
    private readonly Lock _lock = new();

    /// <summary>A context was unlocked or locked (protection itself changes with the settings).</summary>
    public event EventHandler<string>? Changed;

    public bool IsProtected(string context) => protectedContexts().Contains(context);

    /// <summary>Until when changes are allowed to a protected context; null when they aren't.</summary>
    public DateTimeOffset? UnlockedUntil(string context)
    {
        lock (_lock)
        {
            return _unlocked.TryGetValue(context, out var until) && until > _clock() ? until : null;
        }
    }

    /// <summary>Whether KubeKeel may change objects in this context now.</summary>
    public bool IsAllowed(string context) => !IsProtected(context) || UnlockedUntil(context) is not null;

    public void Unlock(string context, TimeSpan? duration = null)
    {
        lock (_lock)
        {
            _unlocked[context] = _clock() + (duration ?? UnlockFor);
        }

        Changed?.Invoke(this, context);
    }

    public void Lock(string context)
    {
        lock (_lock)
        {
            _unlocked.Remove(context);
        }

        Changed?.Invoke(this, context);
    }

    /// <exception cref="ProtectedContextException">The context is protected and changes aren't allowed now.</exception>
    public void EnsureAllowed(string context, string what)
    {
        if (!IsAllowed(context))
        {
            throw new ProtectedContextException(context, what);
        }
    }
}

/// <summary>A change refused because its context is protected. A <see cref="KubeApiException"/>, so every page reports it as it would the server refusing.</summary>
public sealed class ProtectedContextException(string context, string what)
    : KubeApiException(HttpStatusCode.Locked,
        $"\"{context}\" is protected, so KubeKeel won't {what} there. Allow changes for a while from the lock in the header (dry runs work anyway).",
        "Protected")
{
    public string Context { get; } = context;
}
